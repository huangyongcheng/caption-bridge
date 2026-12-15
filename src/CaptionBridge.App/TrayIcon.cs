using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace CaptionBridge.App;

/// <summary>Notification-area icon and menu (WinForms NotifyIcon; no extra dependencies).</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly Icon _image;
    private readonly ToolStripMenuItem _startStop;
    private readonly ToolStripMenuItem _overlay;
    private readonly ToolStripMenuItem _clickThrough;
    private readonly ToolStripMenuItem _simulator;
    private readonly ToolStripMenuItem _meetingType;
    private readonly ToolStripMenuItem _assistant;
    private string _meetingTypesKey = "";

    public event Action? StartStopClicked;
    public event Action? SimulatorClicked;
    public event Action<string>? MeetingTypeClicked;
    public event Action? NewTranscriptClicked;
    public event Action? MeetingsClicked;
    public event Action? AssistantClicked;
    public event Action? ToggleOverlayClicked;
    public event Action? ClickThroughClicked;
    public event Action? SettingsClicked;
    public event Action? OpenTranscriptsClicked;
    public event Action? OpenConfigClicked;
    public event Action? OpenLogsClicked;
    public event Action? ExitClicked;

    public TrayIcon()
    {
        _image = CreateIcon();
        _startStop = new ToolStripMenuItem("Stop reading", null, (_, _) => StartStopClicked?.Invoke());
        _overlay = new ToolStripMenuItem("Hide overlay", null, (_, _) => ToggleOverlayClicked?.Invoke());
        _clickThrough = new ToolStripMenuItem("Click-through", null, (_, _) => ClickThroughClicked?.Invoke());
        _simulator = new ToolStripMenuItem("Test with simulated captions", null, (_, _) => SimulatorClicked?.Invoke());
        _meetingType = new ToolStripMenuItem("Meeting type");
        _assistant = new ToolStripMenuItem("AI assistant (summary + questions)", null, (_, _) => AssistantClicked?.Invoke());

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[]
        {
            _startStop,
            _overlay,
            _clickThrough,
            new ToolStripSeparator(),
            _meetingType,
            new ToolStripMenuItem("Start new transcript", null, (_, _) => NewTranscriptClicked?.Invoke()),
            new ToolStripSeparator(),
            _assistant,
            new ToolStripMenuItem("Meetings…", null, (_, _) => MeetingsClicked?.Invoke()),
            new ToolStripSeparator(),
            _simulator,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Settings…", null, (_, _) => SettingsClicked?.Invoke()),
            new ToolStripMenuItem("Open transcripts folder", null, (_, _) => OpenTranscriptsClicked?.Invoke()),
            new ToolStripMenuItem("Open config folder", null, (_, _) => OpenConfigClicked?.Invoke()),
            new ToolStripMenuItem("Open logs folder", null, (_, _) => OpenLogsClicked?.Invoke()),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Exit", null, (_, _) => ExitClicked?.Invoke()),
        });

        _icon = new NotifyIcon
        {
            Icon = _image,
            Text = "Caption Bridge",
            ContextMenuStrip = menu,
            Visible = true,
        };
        // Left click opens the Meetings window (the app's home); the overlay is toggled from there or the menu.
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) MeetingsClicked?.Invoke(); };

        // Diagnostics: shows in the log whether the menu opened and which item (if any) was clicked.
        menu.Opened += (_, _) => Trace?.Invoke("Tray menu opened");
        menu.Closed += (_, e) => Trace?.Invoke($"Tray menu closed ({e.CloseReason})");
        menu.ItemClicked += (_, e) => Trace?.Invoke($"Tray menu item clicked: {e.ClickedItem?.Text}");
        _icon.MouseUp += (_, e) => Trace?.Invoke($"Tray icon mouse up: {e.Button}");
    }

    /// <summary>Debug-level diagnostics sink, set by the app.</summary>
    public Action<string>? Trace { get; set; }

    public void Update(bool reading, bool overlayVisible, bool clickThrough, string status, bool simulating = false,
        IReadOnlyList<string>? meetingTypes = null, string meetingType = "", bool assistant = false)
    {
        _assistant.Checked = assistant;
        if (meetingTypes != null)
        {
            var key = string.Join("|", meetingTypes);
            if (key != _meetingTypesKey)
            {
                _meetingTypesKey = key;
                _meetingType.DropDownItems.Clear();
                foreach (var type in meetingTypes)
                {
                    var name = type;
                    _meetingType.DropDownItems.Add(new ToolStripMenuItem(name, null, (_, _) => MeetingTypeClicked?.Invoke(name)));
                }
            }
            foreach (ToolStripMenuItem item in _meetingType.DropDownItems)
                item.Checked = string.Equals(item.Text, meetingType, StringComparison.OrdinalIgnoreCase);
            _meetingType.Text = $"Meeting type: {meetingType}";
        }
        _simulator.Text = simulating ? "Stop simulated captions" : "Test with simulated captions";
        _startStop.Text = reading ? "Stop reading" : "Start reading";
        _overlay.Text = overlayVisible ? "Hide overlay" : "Show overlay";
        _clickThrough.Checked = clickThrough;
        var text = $"Caption Bridge — {status}";
        _icon.Text = text.Length > 127 ? text[..127] : text; // NotifyIcon limit
    }

    public void ShowBalloon(string title, string text, ToolTipIcon icon = ToolTipIcon.Info) =>
        _icon.ShowBalloonTip(5000, title, text, icon);

    /// <summary>The app icon (app.ico resource) at tray size; if it can't be read, a drawn "VI" bubble.</summary>
    private static Icon CreateIcon()
    {
        try
        {
            var resource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/app.ico"));
            if (resource != null)
            {
                using var stream = resource.Stream;
                return new Icon(stream, SystemInformation.SmallIconSize);
            }
        }
        catch (Exception)
        {
            // fall through to the drawn icon
        }
        return DrawFallbackIcon();
    }

    private static Icon DrawFallbackIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            using var path = new GraphicsPath();
            path.AddArc(1, 1, 10, 10, 180, 90);
            path.AddArc(21, 1, 10, 10, 270, 90);
            path.AddArc(21, 17, 10, 10, 0, 90);
            path.AddLine(16, 27, 9, 31);
            path.AddLine(9, 31, 10, 27);
            path.AddArc(1, 17, 10, 10, 90, 90);
            path.CloseFigure();
            using var fill = new SolidBrush(Color.FromArgb(255, 30, 110, 200));
            g.FillPath(fill, path);
            using var font = new Font("Segoe UI", 11, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
            using var white = new SolidBrush(Color.White);
            var size = g.MeasureString("VI", font);
            g.DrawString("VI", font, white, (32 - size.Width) / 2, (28 - size.Height) / 2);
        }
        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _image.Dispose();
    }
}
