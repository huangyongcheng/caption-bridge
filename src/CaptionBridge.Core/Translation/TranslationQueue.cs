using System.Diagnostics;
using System.Threading.Channels;
using CaptionBridge.Core.Captions;
using Microsoft.Extensions.Logging;

namespace CaptionBridge.Core.Translation;

public sealed class TranslationQueueOptions
{
    public int MaxBatchLines { get; set; } = 3;
    public int ContextLines { get; set; } = 4;
    /// <summary>Translate finished sentences of a line while it is still being spoken (see <see cref="LiveSegmenter"/>).</summary>
    public bool TranslateWhileSpeaking { get; set; } = true;
    /// <summary>Smallest piece sent on its own while the line is still being spoken.</summary>
    public int MinPieceWords { get; set; } = 3;
}

/// <summary>The part of a line still being spoken that is already translated.</summary>
/// <param name="English">The first <paramref name="Words"/> words of the line, as translated.</param>
/// <param name="Pieces">The translated pieces, in order.</param>
public sealed record InterimTranslation(string LineId, string Speaker, string English, int Words, IReadOnlyList<TranslatedPiece> Pieces)
{
    public string Vietnamese => string.Join(' ', Pieces.Select(p => p.Vietnamese));
}

/// <summary>
/// Async queue in front of an <see cref="ITranslator"/>. A single worker keeps lines in order:
/// it takes the next final line plus whatever else is already waiting (up to MaxBatchLines) and sends
/// them in one request together with the previous ContextLines lines. No artificial batching delay,
/// so a lone line goes out immediately; under load lines batch up naturally.
/// While a line is still being spoken (<see cref="OnPartial"/>), its settled sentences are translated
/// piece by piece (<see cref="InterimTranslated"/>), and the final line then only needs its last piece.
/// On any error the line is emitted with the original text (IsFallback = true).
/// </summary>
public sealed class TranslationQueue : IAsyncDisposable
{
    /// <summary>Progress of one line that is still being spoken. Guarded by <see cref="_gate"/>, except Done*, which only the worker touches.</summary>
    private sealed class Live(string lineId)
    {
        public readonly string LineId = lineId;
        public int QueuedWords;            // words handed to the worker so far
        public string QueuedEnglish = "";
        public bool Closed;                // final seen, discarded, or a piece failed: no more pieces
        public readonly List<string> DoneEnglish = new();
        public readonly List<string> DoneVi = new();
        public int DoneWords;
    }

    /// <summary>A final line, or a piece of a line that is still being spoken.</summary>
    private sealed record Work(CaptionEvent Event, Live? Piece = null, string PieceText = "", int PieceWords = 0);

    private readonly Channel<Work> _channel = Channel.CreateUnbounded<Work>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Func<ITranslator?> _translator;
    private readonly TranslationQueueOptions _options;
    private readonly ILogger _log;
    private readonly LinkedList<TranslationLine> _context = new();
    private readonly Dictionary<string, Live> _live = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;

    /// <summary>Raised on a worker thread for every finished line (translated or fallback).</summary>
    public event Action<CaptionTranslation>? Translated;
    /// <summary>Raised on a worker thread when more of a line that is still being spoken has been translated.</summary>
    public event Action<InterimTranslation>? InterimTranslated;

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
        _channel.Writer.TryWrite(new Work(final));
    }

    /// <summary>A line changed while being spoken: queue the sentences of it that have settled.</summary>
    public void OnPartial(CaptionEvent partial)
    {
        if (!_options.TranslateWhileSpeaking || _translator() == null) return;
        var words = LiveSegmenter.Words(partial.Text);
        var settled = LiveSegmenter.SettledWords(words);
        lock (_gate)
        {
            if (!_live.TryGetValue(partial.LineId, out var live))
            {
                if (settled == 0) return;
                _live[partial.LineId] = live = new Live(partial.LineId);
            }
            if (live.Closed) return;
            if (LiveSegmenter.Remainder(partial.Text, live.QueuedEnglish, live.QueuedWords) == null)
            {
                live.Closed = true; // Teams rewrote what was already sent: the final line is translated whole
                return;
            }
            var count = settled - live.QueuedWords;
            if (count < Math.Max(1, _options.MinPieceWords)) return;
            var piece = string.Join(' ', words.Skip(live.QueuedWords).Take(count));
            live.QueuedWords = settled;
            live.QueuedEnglish = string.Join(' ', words.Take(settled));
            _channel.Writer.TryWrite(new Work(partial, live, piece, count));
        }
    }

    /// <summary>A line was dropped (duplicate or empty): forget its pieces.</summary>
    public void OnDiscarded(CaptionEvent discarded)
    {
        lock (_gate)
        {
            if (_live.Remove(discarded.LineId, out var live)) live.Closed = true;
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var batch = new List<CaptionEvent>();
        try
        {
            while (await _channel.Reader.WaitToReadAsync(ct))
            {
                if (!_channel.Reader.TryRead(out var first)) continue;
                if (first.Piece != null)
                {
                    await TranslatePieceAsync(first, ct);
                    continue;
                }
                if (TakeLive(first.Event.LineId) is { DoneWords: > 0 } live)
                {
                    await TranslateRestAsync(first.Event, live, ct);
                    continue;
                }

                // Plain final lines: batch whatever else plain is already waiting.
                batch.Clear();
                batch.Add(first.Event);
                var max = Math.Clamp(_options.MaxBatchLines, 1, 10);
                while (batch.Count < max && _channel.Reader.TryPeek(out var next) && next.Piece == null && !HasPieces(next.Event.LineId)
                       && _channel.Reader.TryRead(out next))
                {
                    TakeLive(next.Event.LineId);
                    batch.Add(next.Event);
                }
                await TranslateBatchAsync(batch, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _log.LogError(ex, "Translation worker stopped unexpectedly");
        }
    }

    private bool HasPieces(string lineId)
    {
        lock (_gate) return _live.TryGetValue(lineId, out var live) && live.DoneWords > 0;
    }

    /// <summary>The line is final: stop taking pieces for it and hand over what was translated.</summary>
    private Live? TakeLive(string lineId)
    {
        lock (_gate)
        {
            if (!_live.Remove(lineId, out var live)) return null;
            live.Closed = true;
            return live;
        }
    }

    private async Task TranslatePieceAsync(Work work, CancellationToken ct)
    {
        var live = work.Piece!;
        // Pieces run before their line's final (channel order), so Closed here means rewritten, discarded or an
        // earlier piece failed: skip, and the final line translates everything after what was done.
        lock (_gate) if (live.Closed) return;
        var translator = _translator();
        if (translator == null) return;

        var context = _context.ToList();
        if (live.DoneEnglish.Count > 0) context.Add(new TranslationLine(work.Event.Speaker, string.Join(' ', live.DoneEnglish)));
        try
        {
            var result = await translator.TranslateAsync(
                new TranslationRequest(context, [new TranslationLine(work.Event.Speaker, work.PieceText)]), ct);
            if (result.Count != 1 || string.IsNullOrWhiteSpace(result[0])) throw new TranslationException("Empty piece.");
            live.DoneEnglish.Add(work.PieceText);
            live.DoneVi.Add(result[0].Trim());
            live.DoneWords += work.PieceWords;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.LogDebug("Piece translation failed ({Message}); the line will be translated when it ends", ex.Message);
            lock (_gate) live.Closed = true;
            return;
        }

        try
        {
            InterimTranslated?.Invoke(new InterimTranslation(live.LineId, work.Event.Speaker,
                string.Join(' ', live.DoneEnglish), live.DoneWords, Pieces(live)));
        }
        catch (Exception ex) { _log.LogError(ex, "InterimTranslated handler failed"); }
    }

    /// <summary>A final line whose beginning was translated while it was spoken: translate only the rest.</summary>
    private async Task TranslateRestAsync(CaptionEvent e, Live live, CancellationToken ct)
    {
        var done = string.Join(' ', live.DoneEnglish);
        var rest = LiveSegmenter.Remainder(e.Text, done, live.DoneWords);
        if (rest == null)
        {
            await TranslateBatchAsync([e], ct); // Teams rewrote the beginning in the end
            return;
        }

        var vi = string.Join(' ', live.DoneVi);
        var pieces = Pieces(live).ToList();
        var ok = true;
        if (rest.Length > 0)
        {
            var translator = _translator();
            var context = _context.ToList();
            context.Add(new TranslationLine(e.Speaker, done));
            try
            {
                var result = translator == null ? null
                    : await translator.TranslateAsync(new TranslationRequest(context, [new TranslationLine(e.Speaker, rest)]), ct);
                if (result is not [var last] || string.IsNullOrWhiteSpace(last)) throw new TranslationException("No translation for the end of the line.");
                vi = $"{vi} {last.Trim()}";
                pieces.Add(new TranslatedPiece(rest, last.Trim()));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _log.LogWarning("Translation failed ({Error}: {Message}); showing original text", ex.GetType().Name, ex.Message);
                ok = false;
            }
        }

        Publish(new CaptionTranslation(e.LineId, e.Speaker, e.Text, ok ? vi : e.Text, !ok,
            e.StartedAt, e.Timestamp, DateTimeOffset.Now - e.Timestamp) { Pieces = ok ? pieces : null });
        AddContext(new TranslationLine(e.Speaker, e.Text));
    }

    private static IReadOnlyList<TranslatedPiece> Pieces(Live live) =>
        live.DoneEnglish.Zip(live.DoneVi, (en, vi) => new TranslatedPiece(en, vi)).ToList();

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
