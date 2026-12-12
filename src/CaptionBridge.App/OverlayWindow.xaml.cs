using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using CaptionBridge.Core.Config;

namespace CaptionBridge.App;

/// <summary>Borderless, semi-transparent, always-on-top caption overlay with optional click-through.</summary>
public partial class OverlayWindow : Window
{
    private readonly OverlayViewModel _vm;
    private readonly Dictionary<int, Action> _hotkeys = new();
    private HwndSource? _source;
    private int _nextHotkeyId = 0xB000;

    /// <summary>Hotkey registration problems, for the tray to report.</summary>
    public event Action<string>? HotkeyError;

    public OverlayWindow(OverlayViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        SourceInitialized += (_, _) =>
        {
            _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _source?.AddHook(WndProc);
            // Tool window: no Alt+Tab entry.
            NativeMethods.SetExStyle(Handle, NativeMethods.WS_EX_TOOLWINDOW, true);
            ApplyClickThrough();
        };
    }

    private IntPtr Handle => new WindowInteropHelper(this).Handle;

    public void ApplyPlacement(OverlayOptions o)
    {
        Width = Math.Max(MinWidth, o.Width);
        Height = Math.Max(MinHeight, o.Height);
        var area = SystemParameters.WorkArea;
        if (double.IsNaN(o.Left) || double.IsNaN(o.Top) || !IsOnScreen(o.Left, o.Top))
        {
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Bottom - Height - 40;
        }
        else
        {
            Left = o.Left;
            Top = o.Top;
        }
    }

    public void SavePlacement(OverlayOptions o)
    {
        if (WindowState != WindowState.Normal) return;
        o.Left = Left;
        o.Top = Top;
        o.Width = Width;
        o.Height = Height;
    }

    private static bool IsOnScreen(double left, double top) =>
        left >= SystemParameters.VirtualScreenLeft - 50 &&
        top >= SystemParameters.VirtualScreenTop - 50 &&
        left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 50 &&
        top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 50;

    public bool ClickThrough
    {
        get => _vm.ClickThrough;
        set
        {
            _vm.ClickThrough = value;
            ApplyClickThrough();
        }
    }

    private void ApplyClickThrough()
    {
        if (Handle == IntPtr.Zero) return;
        NativeMethods.SetExStyle(Handle, NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_LAYERED, _vm.ClickThrough);
        ResizeMode = _vm.ClickThrough ? ResizeMode.NoResize : ResizeMode.CanResizeWithGrip;
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && !_vm.ClickThrough)
        {
            try { DragMove(); } catch (InvalidOperationException) { }
        }
    }

    /// <summary>Unregister all hotkeys, then register the given ones (global, work even in click-through mode).</summary>
    public void SetHotkeys(IEnumerable<(string Hotkey, Action Action)> hotkeys)
    {
        foreach (var id in _hotkeys.Keys) NativeMethods.UnregisterHotKey(Handle, id);
        _hotkeys.Clear();

        foreach (var (text, action) in hotkeys)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (!NativeMethods.TryParseHotkey(text, out var mods, out var vk))
            {
                HotkeyError?.Invoke($"Invalid hotkey \"{text}\" (use e.g. Ctrl+Alt+T).");
                continue;
            }
            var id = _nextHotkeyId++;
            if (NativeMethods.RegisterHotKey(Handle, id, mods | NativeMethods.MOD_NOREPEAT, vk)) _hotkeys[id] = action;
            else HotkeyError?.Invoke($"Hotkey {text} is already used by another app.");
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && _hotkeys.TryGetValue(wParam.ToInt32(), out var action))
        {
            action();
            handled = true;
        }
        return IntPtr.Zero;
    }

    protected override void OnClosed(EventArgs e)
    {
        foreach (var id in _hotkeys.Keys) NativeMethods.UnregisterHotKey(Handle, id);
        _source?.RemoveHook(WndProc);
        base.OnClosed(e);
    }
}
