using System.Text;
using CaptionBridge.Core.Uia;
using FlaUI.UIA3;

namespace TeamsUiaDump;

/// <summary>Writes to the console and/or a UTF-8 file.</summary>
internal sealed class Output : IDisposable
{
    private readonly StreamWriter? _file;
    public string? FilePath { get; }

    public Output(string? filePath)
    {
        if (filePath == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        FilePath = filePath;
        _file = new StreamWriter(filePath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public void Line(string s = "")
    {
        Console.WriteLine(s);
        _file?.WriteLine(s);
    }

    public void FileOnly(string s) => _file?.WriteLine(s);

    public void Dispose() => _file?.Dispose();
}

internal static class Commands
{
    public static UiaSnapshotter NewSnapshotter(UIA3Automation automation, Options o)
    {
        var snapper = new UiaSnapshotter(automation, o.ForceLive);
        snapper.Warning += msg => Console.Error.WriteLine($"({msg})");
        return snapper;
    }

    private static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss");

    private static List<TeamsWindow>? GetWindows(UIA3Automation automation, Options o)
    {
        var all = TeamsWindowFinder.FindAll(automation, o.ProcessNames);
        if (all.Count == 0)
        {
            Console.WriteLine($"No Teams windows found (processes: {string.Join(", ", o.ProcessNames)}). Is Teams running?");
            return null;
        }
        var selected = TeamsWindowFinder.Select(all, o.Window);
        if (selected.Count == 0)
        {
            Console.WriteLine($"No Teams window matches --window \"{o.Window}\". Available:");
            foreach (var w in all) Console.WriteLine("  " + TeamsWindowFinder.Describe(w));
            return null;
        }
        return selected;
    }

    public static int List(UIA3Automation automation, Options o)
    {
        var all = TeamsWindowFinder.FindAll(automation, o.ProcessNames);
        if (all.Count == 0)
        {
            Console.WriteLine($"No Teams windows found (processes: {string.Join(", ", o.ProcessNames)}). Is Teams running?");
            return 1;
        }
        Console.WriteLine($"{all.Count} Teams top-level window(s):");
        foreach (var w in all) Console.WriteLine("  " + TeamsWindowFinder.Describe(w));
        Console.WriteLine();
        Console.WriteLine("Use --window <index> or --window \"<part of title>\" to pick one.");
        return 0;
    }

    /// <summary>
    /// Chromium/WebView2 builds its accessibility tree lazily the first time a UIA client asks,
    /// so read once, wait, then read again and use the second pass.
    /// </summary>
    private static UiaSnapshot CaptureWarm(UiaSnapshotter snapper, TeamsWindow w, Options o, CancellationToken ct)
    {
        var first = snapper.Capture(w.Element, o.Limits);
        Console.WriteLine($"  [{w.Index}] pass 1: {first.Count} nodes ({first.Elapsed.TotalMilliseconds:F0} ms)" +
                          (o.WarmupMs > 0 ? $", waiting {o.WarmupMs} ms for accessibility to populate…" : ""));
        if (o.WarmupMs == 0 || ct.WaitHandle.WaitOne(o.WarmupMs)) return first;
        var second = snapper.Capture(w.Element, o.Limits);
        Console.WriteLine($"  [{w.Index}] pass 2: {second.Count} nodes ({second.Elapsed.TotalMilliseconds:F0} ms, " +
                          $"{(second.UsedCache ? "cached" : "live")}){(second.Truncated ? " TRUNCATED at --max-nodes" : "")}");
        return second;
    }

    public static int Dump(UIA3Automation automation, Options o, CancellationToken ct)
    {
        var windows = GetWindows(automation, o);
        if (windows == null) return 1;

        var snapper = NewSnapshotter(automation, o);
        var ts = Stamp();
        foreach (var w in windows)
        {
            if (ct.IsCancellationRequested) break;
            Console.WriteLine(TeamsWindowFinder.Describe(w));
            UiaSnapshot snap;
            try
            {
                snap = CaptureWarm(snapper, w, o, ct);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  failed: {ex.GetType().Name}: {ex.Message}");
                continue;
            }
            if (o.ReadTextPattern) UiaSnapshotter.FillTextPattern(snap, o.MaxText);

            var file = Path.Combine(o.OutDir, $"teams-uia-{w.Index}-{Format.SafeFileName(w.Title)}-{ts}.txt");
            using var output = new Output(file);
            output.FileOnly($"# TeamsUiaDump {DateTime.Now:O}");
            output.FileOnly($"# Window: {TeamsWindowFinder.Describe(w)}");
            output.FileOnly($"# Nodes: {snap.Count}{(snap.Truncated ? " (truncated)" : "")}, mode={(snap.UsedCache ? "cached" : "live")}, " +
                            $"elapsed={snap.Elapsed.TotalMilliseconds:F0} ms, max-depth={o.MaxDepth}");
            output.FileOnly("# Format: [depth] ControlType name=\"…\" id=AutomationId cls=ClassName fw=FrameworkId lct=\"LocalizedControlType\" value=\"…\" offscreen rect=x,y,WxH path=child-index-chain");
            output.FileOnly("");
            foreach (var n in snap.Root.DescendantsAndSelf()) output.FileOnly(Format.Line(n, o.MaxText));

            var withText = snap.Root.DescendantsAndSelf().Count(n => n.Text.Length > 0);
            Console.WriteLine($"  -> {file} ({snap.Count} nodes, {withText} with text)");
        }
        return 0;
    }

    public static int Find(UIA3Automation automation, Options o, CancellationToken ct)
    {
        var windows = GetWindows(automation, o);
        if (windows == null) return 1;

        var phrase = o.FindPhrase!;
        var snapper = NewSnapshotter(automation, o);
        using var output = new Output(Path.Combine(o.OutDir, $"teams-uia-find-{Stamp()}.txt"));
        output.FileOnly($"# TeamsUiaDump --find \"{phrase}\" {DateTime.Now:O}");
        var totalHits = 0;

        foreach (var w in windows)
        {
            if (ct.IsCancellationRequested) break;
            Console.WriteLine(TeamsWindowFinder.Describe(w));
            UiaSnapshot snap;
            try
            {
                snap = CaptureWarm(snapper, w, o, ct);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  failed: {ex.GetType().Name}: {ex.Message}");
                continue;
            }

            var hits = snap.Root.DescendantsAndSelf()
                .Where(n => n.Text.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                .ToList();
            totalHits += hits.Count;
            output.Line();
            output.Line($"=== Window {TeamsWindowFinder.Describe(w)}: {hits.Count} hit(s) for \"{phrase}\" ===");

            var shown = 0;
            foreach (var hit in hits)
            {
                if (++shown > 20) { output.Line($"(… {hits.Count - 20} more hits not shown)"); break; }
                output.Line();
                output.Line($"--- Hit {shown}: path={hit.Path}");
                output.Line("Ancestor chain (window -> hit):");
                foreach (var a in hit.Ancestors().Reverse().Append(hit))
                    output.Line("   " + Format.Line(a, o.MaxText));

                var ctxRoot = hit.Ancestors().Take(o.Context).LastOrDefault() ?? hit;
                output.Line($"Context: subtree of the ancestor {o.Context} level(s) up (path={ctxRoot.Path}); hit marked >>");
                var lines = 0;
                foreach (var n in ctxRoot.DescendantsAndSelf())
                {
                    if (n.Depth - ctxRoot.Depth > o.Context + 3) continue;
                    if (++lines > 300) { output.Line("   (context truncated at 300 lines)"); break; }
                    output.Line((ReferenceEquals(n, hit) ? ">> " : "   ") + Format.Line(n, o.MaxText, ctxRoot.Depth));
                }
            }
        }

        output.Line();
        if (totalHits == 0)
        {
            output.Line($"No node contains \"{phrase}\". Tips: the phrase must be visible in the caption pane right now; " +
                        "try a single distinctive word; check the window with --list; try --live.");
        }
        output.Line($"Saved to {output.FilePath}");
        return totalHits > 0 ? 0 : 1;
    }
}
