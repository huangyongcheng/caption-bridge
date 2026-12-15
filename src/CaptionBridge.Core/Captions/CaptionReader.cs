using CaptionBridge.Core.Config;
using CaptionBridge.Core.Uia;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using Microsoft.Extensions.Logging;

namespace CaptionBridge.Core.Captions;

/// <summary>
/// Reads Teams live captions through UI Automation on a dedicated background thread.
/// Not connected: every ReconnectIntervalMs, snapshot each Teams window and look for the caption container.
/// Connected: every PollIntervalMs, snapshot only the container (one cached UIA call), extract items and
/// run them through <see cref="LineStabilizer"/>. If the container disappears, open lines are flushed and
/// the reader goes back to searching, so closing/reopening the meeting or popping captions out just works.
/// Events are raised on the reader thread.
/// </summary>
public sealed class CaptionReader : IDisposable
{
    private readonly ReaderOptions _options;
    private readonly CaptionSelectors _selectors;
    private readonly ILogger _log;
    private readonly object _gate = new();
    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private ReaderStatus _status = new(ReaderState.Stopped, "Stopped");

    public event Action<CaptionEvent>? CaptionPartial;
    public event Action<CaptionEvent>? CaptionFinal;
    public event Action<CaptionEvent>? CaptionDiscarded;
    public event Action<ReaderStatus>? StatusChanged;

    public CaptionReader(ReaderOptions options, CaptionSelectors selectors, ILogger<CaptionReader> log)
    {
        _options = options;
        _selectors = selectors;
        _log = log;
    }

    public ReaderStatus Status => _status;
    public bool IsRunning => _thread != null;

    public void Start()
    {
        lock (_gate)
        {
            if (_thread != null) return;
            // The thread owns its CancellationTokenSource and disposes it when it exits. Stop() only cancels:
            // if the thread outlives Stop()'s Join timeout (a slow UIA call), its token must stay usable.
            var cts = new CancellationTokenSource();
            _cts = cts;
            _thread = new Thread(() =>
            {
                try { Run(cts.Token); }
                finally { cts.Dispose(); }
            }) { IsBackground = true, Name = "CaptionReader" };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    /// <summary>
    /// Stops reading. With <paramref name="wait"/> the caller blocks (up to 5 s) until the reader thread has
    /// flushed its open lines and exited: use that only at shutdown. From the UI thread pass false: the
    /// thread's UI Automation calls can need the UI thread (the desktop's children include this app's own
    /// windows), so blocking it there stalls both until the UIA timeout. The thread then finishes its
    /// current call, flushes and exits on its own; it raises no more status changes.
    /// </summary>
    public void Stop(bool wait = true)
    {
        Thread? thread;
        lock (_gate)
        {
            thread = _thread;
            if (thread == null) return;
            try { _cts?.Cancel(); }
            catch (ObjectDisposedException) { /* the thread already exited and disposed it */ }
            _cts = null;
            _thread = null;
        }
        if (wait && !thread.Join(TimeSpan.FromSeconds(5)))
            _log.LogWarning("Caption reader thread did not stop within 5 s; it will exit on its own");
        SetStatus(ReaderState.Stopped, "Stopped");
    }

    private void Run(CancellationToken ct)
    {
        try
        {
            using var automation = new UIA3Automation();
            if (!UiaSnapshotter.TrySetTimeouts(automation, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)))
                _log.LogDebug("Could not shorten UIA timeouts");
            var snapper = new UiaSnapshotter(automation);
            snapper.Warning += msg => _log.LogWarning("{Message}", msg);
            var stabilizer = new LineStabilizer(_options.ToStabilizerOptions());
            var searchLimits = new SnapshotLimits(MaxDepth: 80, MaxNodes: _options.SearchMaxNodes);
            var containerLimits = new SnapshotLimits(MaxDepth: 30, MaxNodes: _options.ContainerMaxNodes);

            AutomationElement? container = null;
            string containerWhere = "";
            var nextSearch = DateTime.MinValue;
            var emptyPolls = 0;

            SetStatus(ReaderState.WaitingForTeams, "Looking for Teams…", ct);

            while (!ct.IsCancellationRequested)
            {
                var now = DateTimeOffset.Now;

                if (container == null)
                {
                    if (DateTime.UtcNow >= nextSearch)
                    {
                        nextSearch = DateTime.UtcNow.AddMilliseconds(_options.ReconnectIntervalMs);
                        (container, containerWhere) = FindContainer(automation, snapper, searchLimits, ct);
                        if (container != null)
                        {
                            _log.LogInformation("Caption pane found in {Window}", containerWhere);
                            SetStatus(ReaderState.Reading, $"Reading captions ({containerWhere})", ct);
                            emptyPolls = 0;
                        }
                    }
                }

                if (container != null)
                {
                    try
                    {
                        var snap = snapper.Capture(container, containerLimits);
                        var items = CaptionExtractor.ExtractItems(snap.Root, _selectors);
                        Raise(stabilizer.Update(items, now));

                        // An empty container that stays empty may be a stale element (captions turned off):
                        // re-validate by searching again after a while.
                        emptyPolls = items.Count == 0 ? emptyPolls + 1 : 0;
                        if (emptyPolls * _options.PollIntervalMs > 15_000)
                        {
                            _log.LogDebug("Caption pane empty for 15 s; re-searching");
                            container = null;
                            nextSearch = DateTime.MinValue;
                            emptyPolls = 0;
                        }
                    }
                    catch (Exception ex)
                    {
                        // Stopping (e.g. app exit, which also closes the simulator window): not an error,
                        // and the final Flush below still runs so the last line reaches the transcript.
                        if (ct.IsCancellationRequested) break;
                        _log.LogInformation("Caption pane lost ({Error}); searching again", ex.GetType().Name);
                        container = null;
                        nextSearch = DateTime.MinValue;
                        Raise(stabilizer.Flush(now));
                    }
                }
                else
                {
                    Raise(stabilizer.Flush(now));
                }

                ct.WaitHandle.WaitOne(container != null ? _options.PollIntervalMs : 250);
            }

            Raise(stabilizer.Flush(DateTimeOffset.Now));
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Caption reader crashed");
            SetStatus(ReaderState.Stopped, $"Error: {ex.Message}", ct);
        }
    }

    private (AutomationElement? Element, string Where) FindContainer(
        UIA3Automation automation, UiaSnapshotter snapper, SnapshotLimits limits, CancellationToken ct)
    {
        List<TeamsWindow> windows;
        try
        {
            windows = TeamsWindowFinder.FindAll(automation, _selectors.ProcessNames);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Window enumeration failed");
            windows = [];
        }

        if (windows.Count == 0)
        {
            SetStatus(ReaderState.WaitingForTeams, "Waiting for Teams…", ct);
            return (null, "");
        }

        // Prefer visible, larger windows (a popped-out caption window is visible too).
        _log.LogDebug("Searching {Count} Teams window(s) for the caption pane", windows.Count);
        foreach (var w in windows.OrderBy(w => w.IsOffscreen).ThenByDescending(w => w.Bounds.Width * w.Bounds.Height))
        {
            try
            {
                var snap = snapper.Capture(w.Element, limits);
                _log.LogDebug("  {Title}: {Nodes} nodes in {Ms} ms", w.Title, snap.Count, (int)snap.Elapsed.TotalMilliseconds);
                var node = CaptionExtractor.FindContainer(snap.Root, _selectors);
                if (node?.Element != null) return (node.Element, $"\"{w.Title}\"");
            }
            catch (Exception ex)
            {
                _log.LogDebug("Searching window {Title} failed: {Error}", w.Title, ex.Message);
            }
        }

        SetStatus(ReaderState.WaitingForCaptions, "Teams found. Turn on Live captions in the meeting.", ct);
        return (null, "");
    }

    private void Raise(List<CaptionEvent> events)
    {
        foreach (var e in events)
        {
            try
            {
                switch (e.Kind)
                {
                    case CaptionEventKind.Partial: CaptionPartial?.Invoke(e); break;
                    case CaptionEventKind.Final:
                        _log.LogDebug("Final {LineId} {Speaker}: {Text}", e.LineId, e.Speaker, e.Text);
                        CaptionFinal?.Invoke(e);
                        break;
                    case CaptionEventKind.Discarded: CaptionDiscarded?.Invoke(e); break;
                }
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Caption event handler failed");
            }
        }
    }

    /// <param name="ct">The reader thread passes its token: once stopped, its status is stale and is dropped.</param>
    private void SetStatus(ReaderState state, string message, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return;
        if (_status.State == state && _status.Message == message) return;
        _status = new ReaderStatus(state, message);
        try { StatusChanged?.Invoke(_status); }
        catch (Exception ex) { _log.LogError(ex, "Status handler failed"); }
    }

    public void Dispose() => Stop();
}
