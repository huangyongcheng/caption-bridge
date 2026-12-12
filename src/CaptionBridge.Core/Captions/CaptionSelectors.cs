using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CaptionBridge.Core.Uia;

namespace CaptionBridge.Core.Captions;

public enum SearchScope { Children, Descendants }

/// <summary>
/// Matches one UIA node. Every condition that is set must match; unset conditions are ignored.
/// Regexes are case-insensitive.
/// </summary>
public sealed class NodeSelector
{
    public SearchScope Scope { get; set; } = SearchScope.Descendants;
    public string? ControlType { get; set; }
    public string? AutomationId { get; set; }
    public string? AutomationIdRegex { get; set; }
    public string? ClassNameRegex { get; set; }
    public string? NameRegex { get; set; }
    /// <summary>Only match nodes that have at least one non-empty text descendant.</summary>
    public bool RequireText { get; set; }

    [JsonIgnore] private Regex? _aid, _cls, _name;

    public bool Matches(UiaNode n)
    {
        if (ControlType != null && !n.ControlType.Equals(ControlType, StringComparison.OrdinalIgnoreCase)) return false;
        if (AutomationId != null && n.AutomationId != AutomationId) return false;
        if (AutomationIdRegex != null && !(_aid ??= Rx(AutomationIdRegex)).IsMatch(n.AutomationId)) return false;
        if (ClassNameRegex != null && !(_cls ??= Rx(ClassNameRegex)).IsMatch(n.ClassName)) return false;
        if (NameRegex != null && !(_name ??= Rx(NameRegex)).IsMatch(n.Name)) return false;
        if (RequireText && !n.Descendants().Any(d => d.Text.Length > 0)) return false;
        return true;
    }

    public IEnumerable<UiaNode> FindIn(UiaNode root) =>
        (Scope == SearchScope.Children ? root.Children : root.Descendants()).Where(Matches);

    private static Regex Rx(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
}

/// <summary>
/// How to find captions in the Teams UI. Lives in selectors.json so it can be fixed without a rebuild
/// when Teams changes its UI. Build it from TeamsUiaDump --find output.
/// </summary>
public sealed class CaptionSelectors
{
    /// <summary>Teams process names to search.</summary>
    public List<string> ProcessNames { get; set; } = [.. TeamsWindowFinder.DefaultProcessNames];

    /// <summary>Path from the window to the caption container: each step searches inside the previous match.</summary>
    public List<NodeSelector> Container { get; set; } =
    [
        new() { Scope = SearchScope.Descendants, NameRegex = @"^\s*(live )?captions\s*$" },
    ];

    /// <summary>Caption items inside the container.</summary>
    public NodeSelector Item { get; set; } = new() { Scope = SearchScope.Children, RequireText = true };

    /// <summary>Speaker element inside an item. Null: the first text node when the item has two or more.</summary>
    public NodeSelector? Speaker { get; set; }

    /// <summary>Caption text element inside an item. Null: the last text node.</summary>
    public NodeSelector? Text { get; set; }

    /// <summary>Items without a speaker inherit the previous item's speaker (Teams groups consecutive lines).</summary>
    public bool InheritSpeaker { get; set; } = true;
}
