using System;
using System.Drawing;
using System.Windows.Forms;

namespace TrackballRemap;

/// <summary>System tray icon (WinForms NotifyIcon) with a programmatically drawn glyph.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly Icon _enabledIcon;
    private readonly Icon _disabledIcon;
    private readonly ToolStripMenuItem _toggleItem;
    private bool _balloonShown;

    public TrayIcon(Action onOpen, Action onToggle, Action onExit)
    {
        _enabledIcon = DrawBallIcon(Color.FromArgb(76, 194, 255));
        _disabledIcon = DrawBallIcon(Color.FromArgb(140, 140, 150));

        var menu = new ContextMenuStrip();
        var openItem = new ToolStripMenuItem("Open Trackball Remap");
        openItem.Click += (_, _) => onOpen();
        _toggleItem = new ToolStripMenuItem("Suspend remapping");
        _toggleItem.Click += (_, _) => onToggle();
        var exitItem = new ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) => onExit();
        menu.Items.Add(openItem);
        menu.Items.Add(_toggleItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _icon = new NotifyIcon
        {
            Icon = _enabledIcon,
            Text = "Trackball Remap",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => onOpen();
    }

    public void SetEnabled(bool enabled)
    {
        _icon.Icon = enabled ? _enabledIcon : _disabledIcon;
        _icon.Text = enabled ? "Trackball Remap — active" : "Trackball Remap — suspended";
        _toggleItem.Text = enabled ? "Suspend remapping" : "Resume remapping";
    }

    public void ShowBalloonOnce(string message)
    {
        if (_balloonShown) return;
        _balloonShown = true;
        _icon.BalloonTipTitle = "Trackball Remap";
        _icon.BalloonTipText = message;
        _icon.ShowBalloonTip(2500);
    }

    private static Icon DrawBallIcon(Color accent)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var body = new SolidBrush(Color.FromArgb(58, 58, 68));
            using var ball = new SolidBrush(accent);
            g.FillEllipse(body, 2, 6, 28, 24);   // base
            g.FillEllipse(ball, 8, 2, 16, 16);   // the ball
        }
        IntPtr h = bmp.GetHicon();
        return Icon.FromHandle(h);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
