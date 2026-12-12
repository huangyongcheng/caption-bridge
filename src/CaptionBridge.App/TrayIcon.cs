using System;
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

    public event Action? StartStopClicked;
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

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[]
        {
            _startStop,
            _overlay,
            _clickThrough,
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
        _icon.DoubleClick += (_, _) => ToggleOverlayClicked?.Invoke();
    }

    public void Update(bool reading, bool overlayVisible, bool clickThrough, string status)
    {
        _startStop.Text = reading ? "Stop reading" : "Start reading";
        _overlay.Text = overlayVisible ? "Hide overlay" : "Show overlay";
        _clickThrough.Checked = clickThrough;
        var text = $"Caption Bridge — {status}";
        _icon.Text = text.Length > 127 ? text[..127] : text; // NotifyIcon limit
    }

    public void ShowBalloon(string title, string text, ToolTipIcon icon = ToolTipIcon.Info) =>
        _icon.ShowBalloonTip(5000, title, text, icon);

    /// <summary>Draws a small "VI" speech-bubble icon at runtime.</summary>
    private static Icon CreateIcon()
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
