using System.Diagnostics;
using System.Threading.Channels;
using CaptionBridge.Core.Captions;
using Microsoft.Extensions.Logging;

namespace CaptionBridge.Core.Translation;

public sealed class TranslationQueueOptions
{
    public int MaxBatchLines { get; set; } = 3;
    public int ContextLines { get; set; } = 4;
}

/// <summary>
/// Async queue in front of an <see cref="ITranslator"/>. A single worker keeps lines in order:
/// it takes the next final line plus whatever else is already waiting (up to MaxBatchLines) and sends
/// them in one request together with the previous ContextLines lines. No artificial batching delay,
/// so a lone line goes out immediately; under load lines batch up naturally.
/// On any error the line is emitted with the original text (IsFallback = true).
/// </summary>
public sealed class TranslationQueue : IAsyncDisposable
{
    private readonly Channel<CaptionEvent> _channel = Channel.CreateUnbounded<CaptionEvent>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly Func<ITranslator?> _translator;
    private readonly TranslationQueueOptions _options;
    private readonly ILogger _log;
    private readonly LinkedList<TranslationLine> _context = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;

    /// <summary>Raised on a worker thread for every finished line (translated or fallback).</summary>
    public event Action<CaptionTranslation>? Translated;

    /// <param name="translator">Returns the current translator (it can change when the API key changes);
    /// null means translation is off and lines pass through as fallbacks.</param>
    public TranslationQueue(Func<ITranslator?> translator, TranslationQueueOptions options, ILogger<TranslationQueue> log)
    {
        _translator = translator;
        _options = options;
        _log = log;
        _worker = Task.Run(() => RunAsync(_cts.Token));
    }

    public int Pending => _channel.Reader.CanCount ? _channel.Reader.Count : -1;

    public void Enqueue(CaptionEvent final)
    {
        if (final.Kind != CaptionEventKind.Final) throw new ArgumentException("Only Final events are translated.", nameof(final));
        _channel.Writer.TryWrite(final);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var batch = new List<CaptionEvent>();
        try
        {
            while (await _channel.Reader.WaitToReadAsync(ct))
            {
                batch.Clear();
                var max = Math.Clamp(_options.MaxBatchLines, 1, 10);
                while (batch.Count < max && _channel.Reader.TryRead(out var e)) batch.Add(e);
                if (batch.Count == 0) continue;
                await TranslateBatchAsync(batch, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _log.LogError(ex, "Translation worker stopped unexpectedly");
        }
    }

    private async Task TranslateBatchAsync(List<CaptionEvent> batch, CancellationToken ct)
    {
        var lines = batch.Select(e => new TranslationLine(e.Speaker, e.Text)).ToList();
        var request = new TranslationRequest(_context.ToList(), lines);
        var sw = Stopwatch.StartNew();
        IReadOnlyList<string>? result = null;

        var translator = _translator();
        if (translator != null)
        {
            try
            {
                result = await translator.TranslateAsync(request, ct);
                if (result.Count != batch.Count)
                {
                    _log.LogWarning("{Translator} returned {Got} lines for {Expected}", translator.Name, result.Count, batch.Count);
                    result = null;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _log.LogWarning("Translation failed ({Error}: {Message}); showing original text",
                    ex.GetType().Name, ex.Message);
            }
        }

        // A multi-line batch whose reply could not be split: retry line by line once.
        if (result == null && translator != null && batch.Count > 1)
        {
            foreach (var e in batch)
            {
                await TranslateBatchAsync([e], ct);
            }
            return;
        }

        var latency = sw.Elapsed;
        for (var i = 0; i < batch.Count; i++)
        {
            var e = batch[i];
            var ok = result != null && !string.IsNullOrWhiteSpace(result[i]);
            Publish(new CaptionTranslation(
                e.LineId, e.Speaker, e.Text, ok ? result![i].Trim() : e.Text, !ok,
                e.StartedAt, e.Timestamp, DateTimeOffset.Now - e.Timestamp));
            AddContext(lines[i]);
        }
        _log.LogDebug("Translated {Count} line(s) in {Ms} ms", batch.Count, (int)latency.TotalMilliseconds);
    }

    private void AddContext(TranslationLine line)
    {
        _context.AddLast(line);
        while (_context.Count > Math.Max(0, _options.ContextLines)) _context.RemoveFirst();
    }

    private void Publish(CaptionTranslation t)
    {
        try { Translated?.Invoke(t); }
        catch (Exception ex) { _log.LogError(ex, "Translated handler failed"); }
    }

    /// <summary>Finish queued lines (up to <paramref name="timeout"/>), then stop.</summary>
    public async Task CompleteAsync(TimeSpan timeout)
    {
        _channel.Writer.TryComplete();
        if (await Task.WhenAny(_worker, Task.Delay(timeout)) != _worker) _cts.Cancel();
        try { await _worker; } catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        _cts.Cancel();
        try { await _worker; } catch (OperationCanceledException) { }
        _cts.Dispose();
    }
}
