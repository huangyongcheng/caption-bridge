using System.Text;

namespace CaptionBridge.Core.Captions;

public enum NewerLineRule
{
    /// <summary>Any line appearing after it finalizes a line (the spec's default).</summary>
    AnyNewerLine,
    /// <summary>Only a newer line from the same speaker finalizes it (better when people talk over each other).</summary>
    SameSpeakerOnly,
    /// <summary>Only the quiet-time delay finalizes lines.</summary>
    Off,
}

public sealed class StabilizerOptions
{
    /// <summary>A line is final once its text has not changed for this long.</summary>
    public TimeSpan FinalizeDelay { get; set; } = TimeSpan.FromMilliseconds(800);
    public NewerLineRule NewerLineRule { get; set; } = NewerLineRule.AnyNewerLine;
    /// <summary>Identical (speaker + normalized text) finals within this window are treated as duplicates.</summary>
    public TimeSpan DedupWindow { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Turns the constantly rewritten Teams caption list into Partial / Final events.
/// Pure and clock-free: callers pass "now", so it is fully unit-testable.
/// Not thread-safe; call from one thread.
/// </summary>
public sealed class LineStabilizer(StabilizerOptions options)
{
    internal sealed class Tracked
    {
        public required string LineId;
        public required string Speaker;
        public required string Text;
        public required DateTimeOffset StartedAt;
        public required DateTimeOffset LastChanged;
        public bool Finalized;
        public bool PartialShown;
        public bool HadFinal;
        public string? FinalNorm;
    }

    private readonly Dictionary<string, Tracked> _byKey = new();
    private readonly Dictionary<string, DateTimeOffset> _recentFinals = new();
    // Shared by all instances: the reader makes a new stabilizer each time it (re)starts, and the overlay
    // and transcript keep lines by id across restarts, so ids must never repeat within one app run.
    private static long _nextId;

    public StabilizerOptions Options { get; } = options;

    /// <summary>Number of lines currently tracked (visible in Teams).</summary>
    public int TrackedCount => _byKey.Count;

    /// <summary>Feed the caption items currently on screen (in order).</summary>
    public List<CaptionEvent> Update(IReadOnlyList<CaptionItem> items, DateTimeOffset now)
    {
        var events = new List<CaptionEvent>();
        var present = new HashSet<string>();

        foreach (var item in items)
        {
            if (!present.Add(item.Key)) continue;

            if (!_byKey.TryGetValue(item.Key, out var t))
            {
                t = new Tracked
                {
                    LineId = $"L{Interlocked.Increment(ref _nextId)}",
                    Speaker = item.Speaker,
                    Text = item.Text,
                    StartedAt = now,
                    LastChanged = now,
                };
                _byKey[item.Key] = t;

                // Teams sometimes re-creates the element of a line that was already finalized
                // (re-render, pop-out). Same speaker + text recently finalized: adopt silently.
                var norm = NormKey(item.Speaker, item.Text);
                if (IsRecentFinal(norm, now))
                {
                    t.Finalized = true;
                    t.HadFinal = true;
                    t.FinalNorm = norm;
                    continue;
                }

                t.PartialShown = true;
                events.Add(Event(CaptionEventKind.Partial, t, now));
                continue;
            }

            // Teams shows the name only on the first of consecutive lines; when that line scrolls out,
            // the next one has no name any more. A known speaker is never replaced by an empty one.
            var speaker = item.Speaker.Length == 0 ? t.Speaker : item.Speaker;
            if (t.Speaker == speaker && t.Text == item.Text) continue;

            // Teams also reuses a line's element for the next thing said: that is a new line, not a revision.
            if (IsNewUtterance(t, speaker, item.Text))
            {
                if (!t.Finalized) Finalize(t, now, events);
                var next = new Tracked
                {
                    LineId = $"L{Interlocked.Increment(ref _nextId)}",
                    Speaker = speaker,
                    Text = item.Text,
                    StartedAt = now,
                    LastChanged = now,
                    PartialShown = true,
                };
                _byKey[item.Key] = next;
                events.Add(Event(CaptionEventKind.Partial, next, now));
                continue;
            }

            t.Speaker = speaker;
            t.Text = item.Text;
            t.LastChanged = now;

            if (t.Finalized)
            {
                // Punctuation/casing-only rewrites of a finished line are ignored.
                if (NormKey(t.Speaker, t.Text) == t.FinalNorm) continue;
                t.Finalized = false; // reopened: Teams revised it, a new Final (same LineId) will follow
            }

            t.PartialShown = true;
            events.Add(Event(CaptionEventKind.Partial, t, now));
        }

        // A newer line below an open line means that line is finished.
        if (Options.NewerLineRule != NewerLineRule.Off)
        {
            var ordered = items.Where(i => _byKey.ContainsKey(i.Key)).DistinctBy(i => i.Key).ToList();
            for (var i = 0; i < ordered.Count - 1; i++)
            {
                var t = _byKey[ordered[i].Key];
                if (t.Finalized) continue;
                var newerExists = Options.NewerLineRule == NewerLineRule.AnyNewerLine
                    || ordered.Skip(i + 1).Any(o => _byKey[o.Key].Speaker == t.Speaker);
                if (newerExists) Finalize(t, now, events);
            }
        }

        // Lines that scrolled out of the pane: finalize with their last text, then forget them.
        foreach (var key in _byKey.Keys.Where(k => !present.Contains(k)).ToList())
        {
            var t = _byKey[key];
            if (!t.Finalized) Finalize(t, now, events);
            _byKey.Remove(key);
        }

        events.AddRange(Tick(now));
        return events;
    }

    /// <summary>Finalize lines that have been quiet for <see cref="StabilizerOptions.FinalizeDelay"/>.</summary>
    public List<CaptionEvent> Tick(DateTimeOffset now)
    {
        var events = new List<CaptionEvent>();
        foreach (var t in _byKey.Values.OrderBy(t => t.StartedAt))
        {
            if (!t.Finalized && now - t.LastChanged >= Options.FinalizeDelay) Finalize(t, now, events);
        }
        return events;
    }

    /// <summary>The caption pane went away: finalize everything still open and forget all lines.</summary>
    public List<CaptionEvent> Flush(DateTimeOffset now)
    {
        var events = new List<CaptionEvent>();
        foreach (var t in _byKey.Values.OrderBy(t => t.StartedAt))
        {
            if (!t.Finalized) Finalize(t, now, events);
        }
        _byKey.Clear();
        return events;
    }

    private void Finalize(Tracked t, DateTimeOffset now, List<CaptionEvent> events)
    {
        t.Finalized = true;
        var norm = NormKey(t.Speaker, t.Text);

        if (norm.Length <= 1 /* "|" only: no text */ || IsRecentFinal(norm, now))
        {
            t.FinalNorm = norm;
            if (t.PartialShown) events.Add(Event(CaptionEventKind.Discarded, t, now));
            return;
        }

        _recentFinals[norm] = now;
        PruneRecent(now);
        t.FinalNorm = norm;
        t.HadFinal = true;
        events.Add(Event(CaptionEventKind.Final, t, now));
    }

    /// <summary>
    /// True when the element of <paramref name="t"/> now shows something else entirely: another speaker, or text
    /// that neither starts like the old text nor keeps most of its words (Teams' rewrites keep both).
    /// </summary>
    internal static bool IsNewUtterance(Tracked t, string speaker, string text)
    {
        if (t.Speaker.Length > 0 && speaker.Length > 0 && t.Speaker != speaker) return true;
        var before = Normalize(t.Text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var after = Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (before.Length < 3 || after.Length == 0) return false; // too little to tell
        if (after.Length >= 2 && before[0] == after[0] && before[1] == after[1]) return false;
        var words = after.ToHashSet();
        return before.Count(words.Contains) * 2 < before.Length;
    }

    private bool IsRecentFinal(string norm, DateTimeOffset now) =>
        _recentFinals.TryGetValue(norm, out var at) && now - at <= Options.DedupWindow;

    private void PruneRecent(DateTimeOffset now)
    {
        if (_recentFinals.Count < 256) return;
        foreach (var key in _recentFinals.Where(kv => now - kv.Value > Options.DedupWindow).Select(kv => kv.Key).ToList())
            _recentFinals.Remove(key);
    }

    private static CaptionEvent Event(CaptionEventKind kind, Tracked t, DateTimeOffset now) =>
        new(kind, t.LineId, t.Speaker, t.Text, t.StartedAt, now);

    /// <summary>speaker|text, lower-case, letters/digits only, single spaces.</summary>
    public static string NormKey(string speaker, string text) => $"{Normalize(speaker)}|{Normalize(text)}";

    public static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        var space = false;
        foreach (var ch in s.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch)) { sb.Append(ch); space = false; }
            else if ((char.IsWhiteSpace(ch) || ch == '-') && !space && sb.Length > 0) { sb.Append(' '); space = true; }
        }
        return sb.ToString().TrimEnd();
    }
}
