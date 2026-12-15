using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace CaptionBridge.App;

/// <summary>
/// Light and dark colours for the app's normal windows (Meetings, Add word, Settings). The brushes live in
/// Application.Resources under the keys below; XAML uses them with DynamicResource and code with
/// SetResourceReference, so everything on screen follows <see cref="Apply"/> at once. The caption overlay
/// and the AI assistant panel are always dark and do not use this.
/// </summary>
public static class Theme
{
    public const string FollowSystem = "System", Light = "Light", Dark = "Dark";

    // Resource keys.
    public const string Bg = "Bg", Surface = "Surface", SurfaceAlt = "SurfaceAlt", Field = "Field", Soft = "Soft",
        Hover = "Hover", Selected = "Selected", Ink = "Ink", Muted = "Muted", Line = "Line", Accent = "Accent",
        AccentText = "AccentText", OnAccent = "OnAccent", Danger = "Danger", Good = "Good", Ipa = "Ipa",
        ChipText = "ChipText", Scroll = "Scroll";

    private static readonly (string Key, uint Light, uint Dark)[] Palette =
    {
        (Bg,         0xF4F6F9, 0x14181D),   // window background
        (Surface,    0xFFFFFF, 0x1C2128),   // panels, cards, buttons
        (SurfaceAlt, 0xF7F9FC, 0x181D23),   // tab pages behind cards
        (Field,      0xFFFFFF, 0x12161B),   // text boxes
        (Soft,       0xF0F4F9, 0x252C35),   // quiet highlight blocks
        (Hover,      0xF0F4F9, 0x232A33),
        (Selected,   0xE4EFFB, 0x1E3550),
        (Ink,        0x1F2933, 0xE6EAF0),   // main text
        (Muted,      0x6B7785, 0x94A0AE),   // secondary text
        (Line,       0xDDE3EA, 0x2E3640),   // borders
        (Accent,     0x2F80D0, 0x2F80D0),   // filled accents
        (AccentText, 0x2F80D0, 0x6CB2F5),   // accent-coloured text and links
        (OnAccent,   0xFFFFFF, 0xFFFFFF),
        (Danger,     0xB42318, 0xF97066),
        (Good,       0x2E9E5B, 0x4CC38A),
        (Ipa,        0xC2185B, 0xF06292),
        (ChipText,   0x1D5FA3, 0x8CC4FA),
        (Scroll,     0xC3CBD5, 0x3A444F),   // scroll bar thumb
    };

    private static readonly List<WeakReference<Window>> Windows = new();

    public static bool IsDark { get; private set; }

    /// <summary>Normalises a config value to System, Light or Dark.</summary>
    public static string Normalize(string? mode) =>
        string.Equals(mode, Dark, StringComparison.OrdinalIgnoreCase) ? Dark
        : string.Equals(mode, Light, StringComparison.OrdinalIgnoreCase) ? Light
        : FollowSystem;

    /// <summary>Puts the colours of the given mode into Application.Resources and restyles the title bars.</summary>
    public static void Apply(string? mode)
    {
        mode = Normalize(mode);
        IsDark = mode == Dark || (mode == FollowSystem && WindowsPrefersDark());

        var resources = Application.Current.Resources;
        foreach (var (key, light, dark) in Palette)
        {
            var rgb = IsDark ? dark : light;
            var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            brush.Freeze();
            resources[key] = brush;
        }

        for (var i = Windows.Count - 1; i >= 0; i--)
        {
            if (Windows[i].TryGetTarget(out var window)) ApplyTitleBar(window);
            else Windows.RemoveAt(i);
        }
    }

    /// <summary>Call from a themed window's constructor: its title bar follows the theme too.</summary>
    public static void Track(Window window)
    {
        Windows.Add(new WeakReference<Window>(window));
        window.SourceInitialized += (_, _) => ApplyTitleBar(window);
    }

    private static void ApplyTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero) NativeMethods.SetDarkTitleBar(handle, IsDark);
    }

    /// <summary>Windows Settings → Personalisation → Colours → app mode.</summary>
    private static bool WindowsPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
