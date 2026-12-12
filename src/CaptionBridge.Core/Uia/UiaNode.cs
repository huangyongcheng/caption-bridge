using System.Drawing;
using FlaUI.Core.AutomationElements;

namespace CaptionBridge.Core.Uia;

/// <summary>Plain-data copy of one UIA element, so snapshots can be searched and diffed offline (and unit-tested).</summary>
public sealed class UiaNode
{
    public required int Depth { get; init; }
    /// <summary>Child-index chain from the snapshot root, e.g. "0/3/1". The root itself is ".".</summary>
    public required string Path { get; init; }
    public UiaNode? Parent { get; init; }
    public List<UiaNode> Children { get; } = new();

    public string ControlType { get; init; } = "";
    public string Name { get; init; } = "";
    public string AutomationId { get; init; } = "";
    public string ClassName { get; init; } = "";
    public string FrameworkId { get; init; } = "";
    public string LocalizedControlType { get; init; } = "";
    public string? Value { get; set; }
    public bool IsOffscreen { get; init; }
    public Rectangle Bounds { get; init; }
    public string RuntimeKey { get; init; } = "";
    /// <summary>The live element (null in tests).</summary>
    public AutomationElement? Element { get; init; }

    /// <summary>Name, plus Value when it adds something.</summary>
    public string Text =>
        string.IsNullOrEmpty(Value) || Value == Name ? Name
        : Name.Length == 0 ? Value
        : $"{Name} | {Value}";

    public IEnumerable<UiaNode> Ancestors()
    {
        for (var p = Parent; p != null; p = p.Parent) yield return p;
    }

    /// <summary>Pre-order traversal, iterative (Chromium trees can be deep).</summary>
    public IEnumerable<UiaNode> DescendantsAndSelf()
    {
        var stack = new Stack<UiaNode>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            yield return n;
            for (var i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]);
        }
    }

    public IEnumerable<UiaNode> Descendants() => DescendantsAndSelf().Skip(1);
}

public sealed record UiaSnapshot(UiaNode Root, int Count, bool Truncated, bool UsedCache, TimeSpan Elapsed);

/// <summary>The UIA element (or its window/process) no longer exists.</summary>
public sealed class ElementGoneException(Exception? inner)
    : Exception("The UI element is no longer available.", inner);

public sealed record SnapshotLimits(int MaxDepth = 60, int MaxNodes = 20_000, bool ForceLive = false);
