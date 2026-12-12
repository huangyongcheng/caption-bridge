using System.Diagnostics;
using System.Drawing;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Identifiers;
using FlaUI.UIA3;

namespace CaptionBridge.Core.Uia;

/// <summary>
/// Copies a UIA subtree (Raw view) into <see cref="UiaNode"/>s.
/// Default: one CacheRequest (TreeScope.Subtree) so the whole tree comes back in a single
/// cross-process call (~15x faster than walking it live). If that fails, falls back to a
/// live Raw-view TreeWalker and keeps using it.
/// </summary>
public sealed class UiaSnapshotter
{
    private readonly UIA3Automation _automation;
    private readonly PropertyId _valueProperty;
    private bool _cacheDisabled;
    private int _cacheFailures;

    /// <summary>Raised once if cached capture fails and the snapshotter switches to live mode.</summary>
    public event Action<string>? Warning;

    public UiaSnapshotter(UIA3Automation automation, bool forceLive = false)
    {
        _automation = automation;
        _valueProperty = automation.PropertyLibrary.Value.Value;
        _cacheDisabled = forceLive;
    }

    public UiaSnapshot Capture(AutomationElement root, SnapshotLimits limits)
    {
        var sw = Stopwatch.StartNew();
        Exception? cacheError = null;

        if (!_cacheDisabled && !limits.ForceLive)
        {
            try
            {
                var ctx = new BuildContext(cached: true, limits);
                var node = CaptureCached(root, ctx);
                _cacheFailures = 0;
                return new UiaSnapshot(node, ctx.Count, ctx.Truncated, true, sw.Elapsed);
            }
            catch (ElementGoneException)
            {
                throw;
            }
            catch (Exception ex)
            {
                cacheError = ex;
            }
        }

        // Live fallback. Reading a property without Safe() throws if the element is gone,
        // instead of quietly returning an empty tree.
        try
        {
            _ = root.Properties.ProcessId.Value;
        }
        catch (Exception ex)
        {
            throw new ElementGoneException(ex);
        }
        var liveCtx = new BuildContext(cached: false, limits);
        var liveRoot = Build(root, null, 0, ".", liveCtx, _automation.TreeWalkerFactory.GetRawViewWalker());
        if (cacheError != null)
        {
            // Only give up on caching when it keeps failing while live reads work.
            if (++_cacheFailures >= 3)
            {
                _cacheDisabled = true;
                Warning?.Invoke($"Cached UIA capture keeps failing ({cacheError.GetType().Name}: {cacheError.Message}); using live mode from now on.");
            }
        }
        return new UiaSnapshot(liveRoot, liveCtx.Count, liveCtx.Truncated, false, sw.Elapsed);
    }

    private UiaNode CaptureCached(AutomationElement root, BuildContext ctx)
    {
        var lib = _automation.PropertyLibrary.Element;
        var cr = new CacheRequest
        {
            TreeScope = TreeScope.Subtree,
            TreeFilter = TrueCondition.Default, // Raw view
            // Full references, so elements from a snapshot (e.g. the caption container) can be polled later.
            AutomationElementMode = AutomationElementMode.Full,
        };
        cr.Add(lib.Name);
        cr.Add(lib.ControlType);
        cr.Add(lib.AutomationId);
        cr.Add(lib.ClassName);
        cr.Add(lib.FrameworkId);
        cr.Add(lib.LocalizedControlType);
        cr.Add(lib.IsOffscreen);
        cr.Add(lib.BoundingRectangle);
        cr.Add(lib.RuntimeId);
        cr.Add(_valueProperty);

        using (cr.Activate())
        {
            // No element back for the element itself means it no longer exists.
            var cachedRoot = root.FindFirst(TreeScope.Element, TrueCondition.Default)
                ?? throw new ElementGoneException(null);
            return Build(cachedRoot, null, 0, ".", ctx, walker: null);
        }
    }

    private sealed class BuildContext(bool cached, SnapshotLimits limits)
    {
        public bool Cached { get; } = cached;
        public SnapshotLimits Limits { get; } = limits;
        public int Count { get; set; }
        public bool Truncated { get; set; }
    }

    private UiaNode Build(AutomationElement el, UiaNode? parent, int depth, string path,
                          BuildContext ctx, ITreeWalker? walker)
    {
        var node = MakeNode(el, parent, depth, path);
        ctx.Count++;
        if (depth >= ctx.Limits.MaxDepth) return node;

        var index = 0;
        foreach (var child in Children(el, ctx.Cached, walker))
        {
            if (ctx.Count >= ctx.Limits.MaxNodes) { ctx.Truncated = true; break; }
            var childPath = path == "." ? index.ToString() : $"{path}/{index}";
            node.Children.Add(Build(child, node, depth + 1, childPath, ctx, walker));
            index++;
        }
        return node;
    }

    private static IEnumerable<AutomationElement> Children(AutomationElement el, bool cached, ITreeWalker? walker)
    {
        if (cached)
        {
            return Safe(() => el.CachedChildren, Array.Empty<AutomationElement>()) ?? Array.Empty<AutomationElement>();
        }
        return LiveChildren(el, walker!);
    }

    private static IEnumerable<AutomationElement> LiveChildren(AutomationElement el, ITreeWalker walker)
    {
        var child = Safe(() => walker.GetFirstChild(el), null);
        while (child != null)
        {
            yield return child;
            var current = child;
            child = Safe(() => walker.GetNextSibling(current), null);
        }
    }

    private UiaNode MakeNode(AutomationElement el, UiaNode? parent, int depth, string path)
    {
        var p = el.Properties;
        string? value = null;
        try
        {
            if (el.FrameworkAutomationElement.TryGetPropertyValue<string>(_valueProperty, out var v))
                value = v;
        }
        catch { /* not supported / not cached */ }

        var runtimeId = Safe(() => p.RuntimeId.ValueOrDefault, null);
        return new UiaNode
        {
            Depth = depth,
            Path = path,
            Parent = parent,
            Element = el,
            ControlType = Safe(() => p.ControlType.ValueOrDefault.ToString(), "?"),
            Name = Safe(() => p.Name.ValueOrDefault, "") ?? "",
            AutomationId = Safe(() => p.AutomationId.ValueOrDefault, "") ?? "",
            ClassName = Safe(() => p.ClassName.ValueOrDefault, "") ?? "",
            FrameworkId = Safe(() => p.FrameworkId.ValueOrDefault, "") ?? "",
            LocalizedControlType = Safe(() => p.LocalizedControlType.ValueOrDefault, "") ?? "",
            IsOffscreen = Safe(() => p.IsOffscreen.ValueOrDefault, false),
            Bounds = Safe(() => p.BoundingRectangle.ValueOrDefault, Rectangle.Empty),
            Value = value,
            RuntimeKey = runtimeId is { Length: > 0 } ? string.Join(".", runtimeId) : "path:" + path,
        };
    }

    /// <summary>Read TextPattern for Document/Edit nodes (live calls, slow).</summary>
    public static void FillTextPattern(UiaSnapshot snap, int maxLength)
    {
        foreach (var n in snap.Root.DescendantsAndSelf())
        {
            if (n.Element == null || n.ControlType is not ("Document" or "Edit")) continue;
            var element = n.Element;
            var text = Safe(() => element.Patterns.Text.PatternOrDefault?.DocumentRange.GetText(maxLength), null);
            if (!string.IsNullOrEmpty(text) && string.IsNullOrEmpty(n.Value)) n.Value = text;
        }
    }

    /// <summary>Resolve a child-index path like "0/3/1" from <paramref name="root"/> (Raw view, live).</summary>
    public AutomationElement? Resolve(AutomationElement root, string path)
    {
        var walker = _automation.TreeWalkerFactory.GetRawViewWalker();
        var current = root;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out var idx)) return null;
            var child = LiveChildren(current, walker).Skip(idx).FirstOrDefault();
            if (child == null) return null;
            current = child;
        }
        return current;
    }

    /// <summary>
    /// Shorten UIA's default timeouts so a call into a hung or dying process (meeting window closing)
    /// fails in a few seconds instead of blocking the reader for 20+ s.
    /// </summary>
    public static bool TrySetTimeouts(UIA3Automation automation, TimeSpan connection, TimeSpan transaction)
    {
        try
        {
            if (automation.NativeAutomation is Interop.UIAutomationClient.IUIAutomation2 a2)
            {
                a2.ConnectionTimeout = (uint)connection.TotalMilliseconds;
                a2.TransactionTimeout = (uint)transaction.TotalMilliseconds;
                return true;
            }
        }
        catch { /* older UIA: keep defaults */ }
        return false;
    }

    internal static T Safe<T>(Func<T> f, T fallback)
    {
        try { return f(); }
        catch { return fallback; }
    }
}
