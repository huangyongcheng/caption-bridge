using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using CaptionBridge.Core.Uia;
using FlaUI.UIA3;

namespace TeamsUiaDump;

/// <summary>
/// --watch: re-snapshots the selected Teams window(s) every interval and prints text that
/// appeared (+), changed (~) or disappeared (-), keyed by UIA RuntimeId.
/// Keeps looking for windows that close or reopen.
/// </summary>
internal sealed class Watcher(UIA3Automation automation, Options o)
{
    private static readonly TimeSpan WindowRescan = TimeSpan.FromSeconds(2);
    private readonly UiaSnapshotter _snapper = Commands.NewSnapshotter(automation, o);
    private readonly Dictionary<string, Dictionary<string, (string Text, UiaNode Node)>> _previous = new();
    private readonly HashSet<string> _warnedRoot = new();
    private bool _warnedSlow;
    private Output _out = null!;

    public int Run(CancellationToken ct)
    {
        using var output = new Output(Path.Combine(o.OutDir, $"teams-uia-watch-{DateTime.Now:yyyyMMdd-HHmmss}.txt"));
        _out = output;
        _out.Line($"Watching every {o.IntervalMs} ms, filter={(o.Filter is null ? "(none)" : $"\"{o.Filter}\"")}, " +
                  $"root={o.RootPath ?? "(window)"}, window={o.Window ?? "(all Teams windows)"}. Ctrl+C to stop.");
        _out.Line($"Log: {_out.FilePath}");
        _out.Line("Legend: + new text node   ~ text changed   - text node removed   = present at start (only with --filter)");

        var windows = new List<TeamsWindow>();
        var lastScan = DateTime.MinValue;
        var waitingReported = false;

        while (!ct.IsCancellationRequested)
        {
            var tick = Stopwatch.StartNew();

            if (DateTime.UtcNow - lastScan > WindowRescan)
            {
                lastScan = DateTime.UtcNow;
                var found = Safe(
                    () => TeamsWindowFinder.Select(TeamsWindowFinder.FindAll(automation, o.ProcessNames), o.Window),
                    new List<TeamsWindow>());

                foreach (var w in found.Where(f => windows.All(x => x.Key != f.Key)))
                    _out.Line($"{Now()} [window+] {TeamsWindowFinder.Describe(w)}");
                foreach (var w in windows.Where(x => found.All(f => f.Key != x.Key)))
                {
                    _out.Line($"{Now()} [window-] [{w.Index}] \"{w.Title}\"");
                    _previous.Remove(w.Key);
                }
                windows = found;

                if (windows.Count == 0 && !waitingReported)
                {
                    _out.Line($"{Now()} No Teams window found; waiting for one to appear…");
                    waitingReported = true;
                }
                else if (windows.Count > 0) waitingReported = false;
            }

            foreach (var w in windows.ToList())
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    var snap = _snapper.Capture(RootFor(w), o.Limits);
                    Diff(w, snap);
                    if (!_warnedSlow && snap.Elapsed.TotalMilliseconds > o.IntervalMs)
                    {
                        _warnedSlow = true;
                        _out.Line($"{Now()} (note: one snapshot of [{w.Index}] took {snap.Elapsed.TotalMilliseconds:F0} ms, " +
                                  $"{snap.Count} nodes — longer than --interval. Use --window / --root to narrow it.)");
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _out.Line($"{Now()} [window lost] [{w.Index}] \"{w.Title}\": {ex.GetType().Name}: {ex.Message}");
                    windows.Remove(w);
                    _previous.Remove(w.Key);
                    lastScan = DateTime.MinValue; // rescan on the next tick
                }
            }

            var remaining = o.IntervalMs - (int)tick.ElapsedMilliseconds;
            if (remaining > 0 && ct.WaitHandle.WaitOne(remaining)) break;
        }

        _out.Line($"{Now()} Stopped.");
        return 0;
    }

    private AutomationElement RootFor(TeamsWindow w)
    {
        if (o.RootPath is null) return w.Element;
        var root = _snapper.Resolve(w.Element, o.RootPath);
        if (root != null) return root;
        if (_warnedRoot.Add(w.Key))
            _out.Line($"{Now()} (--root {o.RootPath} not found in [{w.Index}]; watching the whole window)");
        return w.Element;
    }

    private void Diff(TeamsWindow w, UiaSnapshot snap)
    {
        var current = new Dictionary<string, (string Text, UiaNode Node)>();
        foreach (var n in snap.Root.DescendantsAndSelf())
        {
            var text = n.Text;
            if (text.Length > 0) current.TryAdd(n.RuntimeKey, (text, n));
        }

        if (!_previous.TryGetValue(w.Key, out var old))
        {
            _out.Line($"{Now()} [baseline] [{w.Index}] {current.Count} text nodes of {snap.Count} " +
                      $"({snap.Elapsed.TotalMilliseconds:F0} ms, {(snap.UsedCache ? "cached" : "live")})");
            if (o.Filter != null)
                foreach (var (_, (text, node)) in current) Report('=', w, node, text, null);
        }
        else
        {
            foreach (var (key, (text, node)) in current)
            {
                if (!old.TryGetValue(key, out var before)) Report('+', w, node, text, null);
                else if (before.Text != text) Report('~', w, node, text, before.Text);
            }
            foreach (var (key, (text, node)) in old)
                if (!current.ContainsKey(key)) Report('-', w, node, text, null);
        }
        _previous[w.Key] = current;
    }

    private void Report(char sym, TeamsWindow w, UiaNode n, string text, string? was)
    {
        var chain = Format.Chain(n, 4);
        var self = Format.Short(n);
        if (o.Filter != null &&
            !$"{chain} {self} {text}".Contains(o.Filter, StringComparison.OrdinalIgnoreCase))
            return;

        var line = $"{Now()} {sym} [{w.Index}] {self} \"{Format.Clip(text, o.MaxText)}\"";
        if (was != null) line += $" (was \"{Format.Clip(was, 60)}\")";
        line += $"  @ {chain}  path={n.Path}";
        _out.Line(line);
    }

    private static string Now() => DateTime.Now.ToString("HH:mm:ss.fff");

    private static T Safe<T>(Func<T> f, T fallback)
    {
        try { return f(); }
        catch { return fallback; }
    }
}
