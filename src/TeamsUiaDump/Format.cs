using System.Text;
using CaptionBridge.Core.Uia;

namespace TeamsUiaDump;

internal static class Format
{
    public static string Clip(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("\r\n", "⏎").Replace('\n', '⏎').Replace('\r', '⏎').Replace('\t', ' ');
        return s.Length > max ? s[..max] + "…" : s;
    }

    /// <summary>One full line describing a node, indented relative to <paramref name="baseDepth"/>.</summary>
    public static string Line(UiaNode n, int maxText, int baseDepth = 0)
    {
        var sb = new StringBuilder();
        sb.Append(' ', Math.Max(0, n.Depth - baseDepth) * 2);
        sb.Append('[').Append(n.Depth).Append("] ").Append(n.ControlType);
        if (n.Name.Length > 0) sb.Append(" name=\"").Append(Clip(n.Name, maxText)).Append('"');
        if (n.AutomationId.Length > 0) sb.Append(" id=").Append(n.AutomationId);
        if (n.ClassName.Length > 0) sb.Append(" cls=").Append(Clip(n.ClassName, 80));
        if (n.FrameworkId.Length > 0) sb.Append(" fw=").Append(n.FrameworkId);
        if (n.LocalizedControlType.Length > 0 &&
            !n.LocalizedControlType.Equals(n.ControlType, StringComparison.OrdinalIgnoreCase))
            sb.Append(" lct=\"").Append(n.LocalizedControlType).Append('"');
        if (!string.IsNullOrEmpty(n.Value) && n.Value != n.Name)
            sb.Append(" value=\"").Append(Clip(n.Value, maxText)).Append('"');
        if (n.IsOffscreen) sb.Append(" offscreen");
        if (!n.Bounds.IsEmpty)
            sb.Append(" rect=").Append(n.Bounds.X).Append(',').Append(n.Bounds.Y)
              .Append(',').Append(n.Bounds.Width).Append('x').Append(n.Bounds.Height);
        sb.Append(" path=").Append(n.Path);
        return sb.ToString();
    }

    /// <summary>Compact identity: ControlType#AutomationId.Class"Name".</summary>
    public static string Short(UiaNode n)
    {
        var sb = new StringBuilder(n.ControlType);
        if (n.AutomationId.Length > 0) sb.Append('#').Append(Clip(n.AutomationId, 40));
        if (n.ClassName.Length > 0) sb.Append('.').Append(Clip(n.ClassName, 40));
        if (n.Name.Length > 0) sb.Append("\"").Append(Clip(n.Name, 24)).Append('"');
        return sb.ToString();
    }

    /// <summary>The nearest <paramref name="levels"/> ancestors, outermost first.</summary>
    public static string Chain(UiaNode n, int levels) =>
        string.Join(" > ", n.Ancestors().Take(levels).Reverse().Select(Short));

    public static string SafeFileName(string s)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var cleaned = new string(s.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray());
        return cleaned.Length > 40 ? cleaned[..40] : cleaned.Length == 0 ? "untitled" : cleaned;
    }
}
