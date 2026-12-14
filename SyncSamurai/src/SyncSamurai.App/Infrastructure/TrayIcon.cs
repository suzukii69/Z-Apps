using System.Windows;
using Forms = System.Windows.Forms;

namespace SyncSamurai.App.Infrastructure;

/// <summary>Notification-area icon: open the window, run automatic jobs, pause automation, exit; plus balloon messages.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _pauseItem;

    public event Action? OpenRequested;
    public event Action? RunAllRequested;
    public event Action? ExitRequested;
    public event Action<bool>? PauseToggled;

    public TrayIcon()
    {
        _icon = new Forms.NotifyIcon { Icon = LoadIcon(), Text = "SyncSamurai Pro", Visible = true };

        var menu = new Forms.ContextMenuStrip();
        var open = new Forms.ToolStripMenuItem("Open SyncSamurai Pro", null, (_, _) => OpenRequested?.Invoke())
        {
            Font = new System.Drawing.Font(Forms.Control.DefaultFont, System.Drawing.FontStyle.Bold),
        };
        menu.Items.Add(open);
        menu.Items.Add(new Forms.ToolStripMenuItem("Run automatic jobs now", null, (_, _) => RunAllRequested?.Invoke()));
        _pauseItem = new Forms.ToolStripMenuItem("Pause automation", null, (_, _) =>
        {
            _pauseItem!.Checked = !_pauseItem.Checked;
            PauseToggled?.Invoke(_pauseItem.Checked);
        });
        menu.Items.Add(_pauseItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Exit", null, (_, _) => ExitRequested?.Invoke()));
        _icon.ContextMenuStrip = menu;

        LogoManager.Changed += ShowLogo;
        _icon.DoubleClick += (_, _) => OpenRequested?.Invoke();
        _icon.BalloonTipClicked += (_, _) => OpenRequested?.Invoke();
    }

    private void ShowLogo() => _icon.Icon = LoadIcon();

    public void SetPaused(bool paused) => _pauseItem.Checked = paused;

    public void SetTooltip(string text) => _icon.Text = text.Length > 63 ? text[..63] : text;

    public void ShowBalloon(string title, string text, bool problem) =>
        _icon.ShowBalloonTip(6000, title, text.Length > 250 ? text[..250] + "…" : text,
            problem ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);

    private static System.Drawing.Icon LoadIcon()
    {
        try
        {
            var res = Application.GetResourceStream(LogoManager.IconFile(LogoManager.Current));
            if (res is not null)
            {
                using var s = res.Stream;
                return new System.Drawing.Icon(s, Forms.SystemInformation.SmallIconSize);
            }
        }
        catch { /* fall through */ }
        return System.Drawing.SystemIcons.Application;
    }

    public void Dispose()
    {
        LogoManager.Changed -= ShowLogo;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
