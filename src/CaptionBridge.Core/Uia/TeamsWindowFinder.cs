using System.Diagnostics;
using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;

namespace CaptionBridge.Core.Uia;

public sealed record TeamsWindow(
    int Index, AutomationElement Element, string Title, string ClassName, int ProcessId,
    string ProcessName, Rectangle Bounds, bool IsOffscreen, string Key);

public static class TeamsWindowFinder
{
    public static readonly string[] DefaultProcessNames = ["ms-teams", "Teams"];

    /// <summary>All top-level desktop windows owned by a Teams process (new Teams: ms-teams.exe).</summary>
    public static List<TeamsWindow> FindAll(UIA3Automation automation, IReadOnlyList<string> processNames)
    {
        var pids = new Dictionary<int, string>();
        foreach (var name in processNames)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p) pids[p.Id] = p.ProcessName;
            }
        }

        var result = new List<TeamsWindow>();
        if (pids.Count == 0) return result;

        foreach (var w in automation.GetDesktop().FindAllChildren())
        {
            var pid = UiaSnapshotter.Safe(() => w.Properties.ProcessId.ValueOrDefault, -1);
            if (!pids.TryGetValue(pid, out var pname)) continue;

            var runtimeId = UiaSnapshotter.Safe(() => w.Properties.RuntimeId.ValueOrDefault, null);
            result.Add(new TeamsWindow(
                Index: result.Count,
                Element: w,
                Title: UiaSnapshotter.Safe(() => w.Properties.Name.ValueOrDefault, "") ?? "",
                ClassName: UiaSnapshotter.Safe(() => w.Properties.ClassName.ValueOrDefault, "") ?? "",
                ProcessId: pid,
                ProcessName: pname,
                Bounds: UiaSnapshotter.Safe(() => w.Properties.BoundingRectangle.ValueOrDefault, Rectangle.Empty),
                IsOffscreen: UiaSnapshotter.Safe(() => w.Properties.IsOffscreen.ValueOrDefault, false),
                Key: runtimeId is { Length: > 0 } ? string.Join(".", runtimeId) : $"pid{pid}:{result.Count}"));
        }
        return result;
    }

    /// <summary>Filter by a --list index, or a case-insensitive title substring.</summary>
    public static List<TeamsWindow> Select(List<TeamsWindow> all, string? selector)
    {
        if (string.IsNullOrWhiteSpace(selector)) return all;
        if (int.TryParse(selector, out var idx)) return all.Where(w => w.Index == idx).ToList();
        return all.Where(w => w.Title.Contains(selector, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static string Describe(TeamsWindow w) =>
        $"[{w.Index}] \"{w.Title}\" cls={w.ClassName} {w.ProcessName}.exe pid={w.ProcessId} " +
        $"rect={w.Bounds.X},{w.Bounds.Y},{w.Bounds.Width}x{w.Bounds.Height}{(w.IsOffscreen ? " offscreen" : "")}";
}
