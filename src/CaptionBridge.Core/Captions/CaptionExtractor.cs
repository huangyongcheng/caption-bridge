using CaptionBridge.Core.Uia;

namespace CaptionBridge.Core.Captions;

/// <summary>Pure functions that apply <see cref="CaptionSelectors"/> to a UIA snapshot.</summary>
public static class CaptionExtractor
{
    private static readonly HashSet<string> NonTextControls =
        new(StringComparer.OrdinalIgnoreCase) { "Image", "Button", "MenuItem", "ToolTip" };

    /// <summary>Follow the container steps from the window root. Returns the first match, or null.</summary>
    public static UiaNode? FindContainer(UiaNode windowRoot, CaptionSelectors s)
    {
        IEnumerable<UiaNode> current = [windowRoot];
        foreach (var step in s.Container)
        {
            current = current.SelectMany(step.FindIn).ToList();
            if (!current.Any()) return null;
        }
        return current.FirstOrDefault();
    }

    /// <summary>Caption items in on-screen order.</summary>
    public static List<CaptionItem> ExtractItems(UiaNode container, CaptionSelectors s)
    {
        var result = new List<CaptionItem>();
        var lastSpeaker = "";
        foreach (var item in s.Item.FindIn(container))
        {
            var (speaker, text) = ExtractOne(item, s);
            if (text.Length == 0) continue;
            if (speaker.Length == 0 && s.InheritSpeaker) speaker = lastSpeaker;
            if (speaker.Length > 0) lastSpeaker = speaker;
            result.Add(new CaptionItem(item.RuntimeKey, speaker, text));
        }
        return result;
    }

    private static (string Speaker, string Text) ExtractOne(UiaNode item, CaptionSelectors s)
    {
        // Leaf-most text nodes, so a parent whose Name repeats its children is not counted twice.
        // Images (avatars, whose name is often the speaker again) and buttons are not caption text.
        var texts = item.Descendants()
            .Where(d => !NonTextControls.Contains(d.ControlType))
            .Where(d => d.Text.Trim().Length > 0 && !d.Children.Any(c => c.Text.Trim().Length > 0))
            .Select(d => d.Text.Trim())
            .ToList();
        if (texts.Count == 0 && item.Text.Trim().Length > 0) texts.Add(item.Text.Trim());

        string speaker;
        if (s.Speaker != null) speaker = FirstText(item, s.Speaker);
        else speaker = texts.Count >= 2 ? texts[0] : "";

        string text;
        if (s.Text != null) text = FirstText(item, s.Text);
        else text = texts.Count > 0 ? texts[^1] : "";

        if (text == speaker && texts.Count < 2) speaker = "";
        return (speaker, text);
    }

    private static string FirstText(UiaNode item, NodeSelector sel)
    {
        var node = sel.FindIn(item).FirstOrDefault();
        if (node == null) return "";
        var own = node.Text.Trim();
        if (own.Length > 0) return own;
        return string.Join(" ", node.Descendants().Select(d => d.Text.Trim()).Where(t => t.Length > 0));
    }
}
