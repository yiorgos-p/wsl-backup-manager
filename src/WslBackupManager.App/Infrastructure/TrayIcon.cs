using System.Windows;
using WslBackupManager.App.ViewModels;
using Forms = System.Windows.Forms;

namespace WslBackupManager.App.Infrastructure;

/// <summary>The notification-area icon: Open, Back up all now, Exit, plus balloons for finished operations.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Forms.ToolStripMenuItem _backUpAll;
    private readonly System.Drawing.Icon? _iconImage;

    public TrayIcon(string tooltip, Action open, Action backUpAll, Action exit)
    {
        _menu = new Forms.ContextMenuStrip();
        var openItem = new Forms.ToolStripMenuItem("Open", null, (_, _) => open());
        openItem.Font = new System.Drawing.Font(openItem.Font, System.Drawing.FontStyle.Bold);
        _backUpAll = new Forms.ToolStripMenuItem("Back up all now", null, (_, _) => backUpAll());
        _menu.Items.AddRange([openItem, _backUpAll, new Forms.ToolStripSeparator(), new Forms.ToolStripMenuItem("Exit", null, (_, _) => exit())]);

        _iconImage = LoadIcon();
        _icon = new Forms.NotifyIcon
        {
            Icon = _iconImage ?? System.Drawing.SystemIcons.Application,
            Text = tooltip.Length > 63 ? tooltip[..63] : tooltip,
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                open();
        };
        _icon.BalloonTipClicked += (_, _) => open();
    }

    public bool BackUpAllEnabled
    {
        get => _backUpAll.Enabled;
        set => _backUpAll.Enabled = value;
    }

    public void ShowBalloon(string title, string text, MessageSeverity severity)
    {
        var icon = severity switch
        {
            MessageSeverity.Error => Forms.ToolTipIcon.Error,
            MessageSeverity.Warning => Forms.ToolTipIcon.Warning,
            _ => Forms.ToolTipIcon.Info,
        };
        _icon.ShowBalloonTip(5000, title, string.IsNullOrWhiteSpace(text) ? title : text, icon);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _iconImage?.Dispose();
    }

    private static System.Drawing.Icon? LoadIcon()
    {
        try
        {
            var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/AppIcon.ico"));
            if (resource is null)
                return null;
            using var stream = resource.Stream;
            return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return null;
        }
    }
}
