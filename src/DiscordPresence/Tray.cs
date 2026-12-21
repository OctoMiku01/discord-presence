using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace DiscordPresence;

/// <summary>
/// The tray icon: Miku-teal circle with white headphones and 6 status-dot states
/// (Active/Green, Paused/Spotify/Amber, Error/Red, Idle/None, Off/Grey, Snoozed/Grey+Teal).
/// </summary>
public sealed class Tray : IDisposable
{
    private enum TrayState
    {
        Active,
        Paused,
        Error,
        Idle,
        Off,
        Snoozed,
    }

    private readonly App app;
    private readonly Forms.NotifyIcon icon;
    private readonly ContextMenu menu;
    private readonly MenuItem header;
    private readonly MenuItem sharing;
    private readonly MenuItem snoozeMenu;
    private readonly MenuItem resumeItem;
    private readonly Window anchor;
    private readonly Dictionary<TrayState, Icon> icons = new();
    private TrayState? shownState;
    private bool disposed;

    public Tray(App app)
    {
        this.app = app;
        int size = Math.Max(16, Forms.SystemInformation.SmallIconSize.Width);
        var mikuTeal = Color.FromArgb(0x39, 0xC5, 0xBB);
        var grey = Color.FromArgb(0x8A, 0x8A, 0x8A);

        icons[TrayState.Active]  = Draw(size, mikuTeal, Color.FromArgb(0x22, 0xC5, 0x5E));
        icons[TrayState.Paused]  = Draw(size, mikuTeal, Color.FromArgb(0xF5, 0x9E, 0x0B));
        icons[TrayState.Error]   = Draw(size, mikuTeal, Color.FromArgb(0xEF, 0x44, 0x44));
        icons[TrayState.Idle]    = Draw(size, mikuTeal, null);
        icons[TrayState.Off]     = Draw(size, grey, null);
        icons[TrayState.Snoozed] = Draw(size, grey, mikuTeal);

        header = new MenuItem { IsEnabled = false };
        sharing = new MenuItem { Header = "Sharing", IsCheckable = true };
        sharing.Click += (_, _) => app.SetSharing(sharing.IsChecked);

        snoozeMenu = new MenuItem { Header = "Snooze" };
        snoozeMenu.Items.Add(MakeSnoozeItem("30 minutes", () => DateTimeOffset.Now.AddMinutes(30)));
        snoozeMenu.Items.Add(MakeSnoozeItem("1 hour", () => DateTimeOffset.Now.AddHours(1)));
        snoozeMenu.Items.Add(MakeSnoozeItem("2 hours", () => DateTimeOffset.Now.AddHours(2)));
        snoozeMenu.Items.Add(MakeSnoozeItem("Until tomorrow", () => new DateTimeOffset(DateTime.Today.AddDays(1))));
        var snoozeSep = new Separator();
        resumeItem = new MenuItem { Header = "Resume now" };
        resumeItem.Click += (_, _) => app.ResumeNow();
        snoozeMenu.Items.Add(snoozeSep);
        snoozeMenu.Items.Add(resumeItem);

        var open = new MenuItem { Header = "Open discord-presence", FontWeight = FontWeights.SemiBold };
        open.Click += (_, _) => app.ShowWindow();
        var quit = new MenuItem { Header = "Quit" };
        quit.Click += (_, _) => app.Quit();

        menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        menu.Items.Add(header);
        menu.Items.Add(new Separator());
        menu.Items.Add(sharing);
        menu.Items.Add(snoozeMenu);
        menu.Items.Add(new Separator());
        menu.Items.Add(open);
        menu.Items.Add(new Separator());
        menu.Items.Add(quit);

        // Hidden owner window so the WPF context menu closes cleanly on click-outside.
        anchor = new Window
        {
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, ResizeMode = ResizeMode.NoResize,
            Width = 1, Height = 1, Left = -32000, Top = -32000, Title = "discord-presence menu",
        };
        menu.PlacementTarget = anchor;

        icon = new Forms.NotifyIcon { Icon = icons[TrayState.Idle], Text = "discord-presence", Visible = true };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) app.ShowWindow();
            else if (e.Button == Forms.MouseButtons.Right) OpenMenu();
        };
        icon.BalloonTipClicked += (_, _) => app.ShowWindow();
    }

    private MenuItem MakeSnoozeItem(string label, Func<DateTimeOffset> untilFactory)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => app.Snooze(untilFactory());
        return item;
    }

    private void OpenMenu()
    {
        anchor.Show();
        SetForegroundWindow(new WindowInteropHelper(anchor).Handle);
        menu.IsOpen = true;
    }

    public void ShowUpdateNotification(string version)
    {
        if (disposed) return;
        icon.ShowBalloonTip(
            5000,
            "discord-presence update available",
            $"Version {version} is available. Click to open discord-presence.",
            Forms.ToolTipIcon.Info);
    }

    public void Show(PresenceEngine engine, Config config)
    {
        bool sharingOn = config.Sharing;
        bool isSnoozed = config.IsSnoozed;
        string? anyError = engine.MusicError ?? engine.WatchingError ?? engine.SiteError
            ?? (config.Enabled.Games && config.GamesConfigured && !engine.GatewayReady && engine.GatewayError != null ? engine.GatewayError : null);

        string line;
        if (!sharingOn) line = "Sharing is off";
        else if (isSnoozed && config.SharingUntil is DateTimeOffset u)
            line = u.LocalDateTime.Date == DateTime.Today
                ? $"Snoozed until {u.LocalDateTime:HH:mm}"
                : $"Snoozed until {u.LocalDateTime:HH:mm} (tomorrow)";
        else if (engine.CurrentTrack is { } track)
            line = engine.SpotifyActive && config.SpotifyStepAside
                ? $"Spotify active (paused: {track.Name})"
                : $"Listening: {track.Artist} – {track.Name}";
        else if (engine.CurrentVideo is { } video)
            line = $"{(video.Paused ? "Paused" : "Watching")}: {video.Title}";
        else if (engine.CurrentGames.Count > 0)
            line = $"Playing: {engine.CurrentGames[0].Name}";
        else
            line = "Idle";

        if (sharingOn && !isSnoozed && anyError != null)
            line += $" ({anyError})";

        header.Header = line.Length > 60 ? line[..59] + "…" : line;
        sharing.IsChecked = sharingOn && !isSnoozed;

        snoozeMenu.IsEnabled = sharingOn;
        resumeItem.Visibility = isSnoozed ? Visibility.Visible : Visibility.Collapsed;
        if (snoozeMenu.Items[4] is Separator sep)
            sep.Visibility = isSnoozed ? Visibility.Visible : Visibility.Collapsed;

        string tip = "discord-presence – " + line;
        icon.Text = tip.Length > 127 ? tip[..126] + "…" : tip;

        bool hasPaused = (engine.SpotifyActive && config.SpotifyStepAside && engine.CurrentTrack != null)
            || (engine.CurrentVideo is { Paused: true });
        bool hasActive = (engine.CurrentTrack != null && !(engine.SpotifyActive && config.SpotifyStepAside))
            || (engine.CurrentVideo is { Paused: false })
            || engine.CurrentGames.Count > 0;

        TrayState nextState = !sharingOn ? TrayState.Off
            : isSnoozed ? TrayState.Snoozed
            : anyError != null ? TrayState.Error
            : hasActive ? TrayState.Active
            : hasPaused ? TrayState.Paused
            : TrayState.Idle;

        if (shownState != nextState)
        {
            shownState = nextState;
            icon.Icon = icons[nextState];
        }
    }

    private static Icon Draw(int size, Color color, Color? dotColor)
    {
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float k = size / 48f;
            using var fill = new SolidBrush(color);
            g.FillEllipse(fill, 2 * k, 2 * k, 44 * k, 44 * k);

            using var pen = new Pen(Color.White, 3.8f * k)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            g.DrawArc(pen, 12 * k, 11.5f * k, 24 * k, 24 * k, 180, 180);

            foreach (var rect in new[]
            {
                new RectangleF(10 * k, 22.5f * k, 6.8f * k, 12.2f * k),
                new RectangleF(31.2f * k, 22.5f * k, 6.8f * k, 12.2f * k),
            })
            {
                using var path = new GraphicsPath();
                float r = 2.8f * k;
                float d = r * 2;
                path.AddArc(rect.X, rect.Y, d, d, 180, 90);
                path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
                path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
                path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                g.FillPath(Brushes.White, path);
            }

            if (dotColor is Color dc)
            {
                float d = 16 * k;
                float x = 46 * k - d;
                float y = 46 * k - d;
                using var ring = new SolidBrush(Color.White);
                g.FillEllipse(ring, x - 2.5f * k, y - 2.5f * k, d + 5f * k, d + 5f * k);
                using var dot = new SolidBrush(dc);
                g.FillEllipse(dot, x, y, d, d);
            }
        }
        IntPtr handle = bitmap.GetHicon();
        using var temp = Icon.FromHandle(handle);
        var copy = (Icon)temp.Clone();
        DestroyIcon(handle);
        return copy;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        icon.Visible = false;
        icon.Dispose();
        foreach (var cached in icons.Values) cached.Dispose();
        icons.Clear();
        anchor.Close();
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
}
