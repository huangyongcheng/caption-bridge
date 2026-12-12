using System.Globalization;
using CaptionBridge.Core.Uia;

namespace TeamsUiaDump;

internal enum Mode { Dump, List, Find, Watch }

internal sealed class Options
{
    public Mode Mode { get; private set; } = Mode.Dump;
    public bool Help { get; private set; }
    public string? FindPhrase { get; private set; }
    public string? Window { get; private set; }
    public string? Filter { get; private set; }
    public string? RootPath { get; private set; }
    public int IntervalMs { get; private set; } = 300;
    public int MaxDepth { get; private set; } = 60;
    public int MaxNodes { get; private set; } = 20_000;
    public int MaxText { get; private set; } = 200;
    public int Context { get; private set; } = 3;
    public int WarmupMs { get; private set; } = 1500;
    public bool ReadTextPattern { get; private set; }
    public bool ForceLive { get; private set; }
    public string OutDir { get; private set; } = Path.Combine(Environment.CurrentDirectory, "dumps");
    public string[] ProcessNames { get; private set; } = TeamsWindowFinder.DefaultProcessNames;
    public SnapshotLimits Limits => new(MaxDepth, MaxNodes, ForceLive);

    public const string Usage = """
        TeamsUiaDump - dump the UI Automation tree of Microsoft Teams windows.

        Modes (default: dump):
          --list                 List Teams top-level windows and exit.
          --find "<phrase>"      Find nodes whose text contains <phrase>; print ancestor chain + context.
          --watch                Print text changes every --interval ms until Ctrl+C.
          (none)                 Dump the full tree of each selected window to dumps\*.txt.

        Options:
          --window <idx|title>   Only use the window with this --list index, or whose title contains this text.
          --filter <text>        Watch: only report nodes whose text/ancestor chain contains <text>.
          --root <path>          Watch: start from this node path (e.g. 0/3/1) instead of the whole window.
          --interval <ms>        Watch: polling interval (default 300).
          --context <n>          Find: show the subtree of the ancestor <n> levels above each hit (default 3).
          --max-depth <n>        Max tree depth (default 60).
          --max-nodes <n>        Max nodes per window (default 20000).
          --max-text <n>         Truncate text fields to <n> chars (default 200).
          --warmup <ms>          Dump/find: wait between first and second pass (default 1500).
          --text                 Dump: also read TextPattern of Document/Edit nodes (slower).
          --live                 Do not use a UIA cache request (slower; use if cached mode fails).
          --process <a,b>        Process names to look for (default ms-teams,Teams).
          --out <dir>            Output folder (default .\dumps).
          -h, --help             Show this help.
        """;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
            int NextInt() => int.TryParse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0
                ? n
                : throw new ArgumentException($"{a} needs a non-negative integer");

            switch (a.ToLowerInvariant())
            {
                case "-h" or "--help" or "/?": o.Help = true; break;
                case "--list": o.Mode = Mode.List; break;
                case "--find": o.Mode = Mode.Find; o.FindPhrase = Next(); break;
                case "--watch": o.Mode = Mode.Watch; break;
                case "--window": o.Window = Next(); break;
                case "--filter": o.Filter = Next(); break;
                case "--root": o.RootPath = Next().Trim('/'); break;
                case "--interval": o.IntervalMs = Math.Max(50, NextInt()); break;
                case "--context": o.Context = NextInt(); break;
                case "--max-depth": o.MaxDepth = NextInt(); break;
                case "--max-nodes": o.MaxNodes = Math.Max(1, NextInt()); break;
                case "--max-text": o.MaxText = Math.Max(10, NextInt()); break;
                case "--warmup": o.WarmupMs = NextInt(); break;
                case "--text": o.ReadTextPattern = true; break;
                case "--live": o.ForceLive = true; break;
                case "--process":
                    o.ProcessNames = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p[..^4] : p)
                        .ToArray();
                    break;
                case "--out": o.OutDir = Path.GetFullPath(Next()); break;
                default: throw new ArgumentException($"Unknown argument: {a}");
            }
        }

        if (o.Mode == Mode.Find && string.IsNullOrWhiteSpace(o.FindPhrase))
            throw new ArgumentException("--find needs a non-empty phrase");
        return o;
    }
}
