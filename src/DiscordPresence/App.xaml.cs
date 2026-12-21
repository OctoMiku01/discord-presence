using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace DiscordPresence;

/// <summary>
/// Starts the presence engine and the tray icon; the window opens on start (not with --tray, as in
/// autostart) and from the tray. Only one copy runs: a second start brings the first one's window up.
/// </summary>
public partial class App : Application
{
    private Mutex? single;
    private EventWaitHandle? showSignal;
    private readonly CancellationTokenSource stop = new();
    private Task? running;
    private Task? updating;
    private Tray? tray;
    private MainWindow? window;
    private bool quitting;
    private string? notifiedUpdateVersion;

    public Config Config { get; private set; } = null!;
    public PresenceEngine Engine { get; private set; } = null!;
    public ReleaseInfo? LatestRelease { get; private set; }
    public bool IsWindowVisible => window is { IsVisible: true };
    public bool Quitting => quitting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool trayOnly = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase);

        single = new Mutex(true, @"Local\discord-presence", out bool first);
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\discord-presence-show");
        if (!first)
        {
            if (!trayOnly) showSignal.Set();
            Shutdown();
            return;
        }
        var listener = new Thread(() =>
        {
            while (showSignal.WaitOne()) Dispatcher.BeginInvoke(ShowWindow);
        }) { IsBackground = true, Name = "show signal" };
        listener.Start();

        ApplyTheme();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        Config = Config.Load();
        if (!File.Exists(Config.FilePath)) Config.Save();
        StartMenu.Ensure(Config);

        Engine = new PresenceEngine(Config);
        Engine.Changed += () => Dispatcher.BeginInvoke(Refresh);
        tray = new Tray(this);
        running = Task.Run(() => Engine.RunAsync(stop.Token));
        updating = Task.Run(() => UpdateLoopAsync(stop.Token));
        SessionEnding += (_, _) => Quit();

        if (!trayOnly) ShowWindow();
        Refresh();
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
            Dispatcher.BeginInvoke(ApplyTheme);
    }

    /// <summary>Applies the unified Miku-teal Light/Dark palette matching Windows' app theme.</summary>
    public void ApplyTheme()
    {
        bool light = IsSystemLightTheme();
        if (light)
        {
            SetBrush("MikuBrandBrush", "#39C5BB");
            SetBrush("MikuAccentBrush", "#006A64");
            SetBrush("MikuAccentHoverBrush", "#005550");
            SetBrush("MikuOnAccentBrush", "#FFFFFF");
            SetBrush("MikuAccentContainerBrush", "#D6F5F2");
            SetBrush("MikuOnAccentContainerBrush", "#003D39");

            SetBrush("AppBgBrush", "#F2F6F6");
            SetBrush("CardBgBrush", "#FFFFFF");
            SetBrush("CardBorderBrush", "#DCE5E4");
            SetBrush("SubtleBgBrush", "#EBF1F0");
            SetBrush("DividerBrush", "#E3EBEB");

            SetBrush("TextPrimaryBrush", "#141D1C");
            SetBrush("TextSecondaryBrush", "#4D615F");
            SetBrush("TextMutedBrush", "#738785");

            SetBrush("NavTrackBrush", "#E2EBEA");
            SetBrush("NavActiveBgBrush", "#FFFFFF");
            SetBrush("NavActiveTextBrush", "#006A64");

            SetBrush("ChipBgBrush", "#E0F2F0");
            SetBrush("ChipBorderBrush", "#B6DDD9");
            SetBrush("ChipTextBrush", "#004D48");

            SetBrush("BadgeNeutralBgBrush", "#E5ECEB");
            SetBrush("BadgeNeutralTextBrush", "#2C403E");

            SetBrush("StatusOkBrush", "#16A34A");
            SetBrush("StatusWarnBrush", "#D97706");
            SetBrush("StatusErrorBrush", "#DC2626");
            SetBrush("LiveBadgeBgBrush", "#DC2626");

            SetBrush("AccentFillColorDefaultBrush", "#006A64");
            SetBrush("AccentFillColorSecondaryBrush", "#007A73");
            SetBrush("AccentFillColorTertiaryBrush", "#005550");
            SetBrush("AccentTextFillColorPrimaryBrush", "#006A64");
            SetBrush("TextOnAccentFillColorPrimaryBrush", "#FFFFFF");
        }
        else
        {
            SetBrush("MikuBrandBrush", "#39C5BB");
            SetBrush("MikuAccentBrush", "#4FDBCE");
            SetBrush("MikuAccentHoverBrush", "#70F7EA");
            SetBrush("MikuOnAccentBrush", "#003733");
            SetBrush("MikuAccentContainerBrush", "#00504B");
            SetBrush("MikuOnAccentContainerBrush", "#A8F5EC");

            SetBrush("AppBgBrush", "#111717");
            SetBrush("CardBgBrush", "#1A2322");
            SetBrush("CardBorderBrush", "#293534");
            SetBrush("SubtleBgBrush", "#232E2D");
            SetBrush("DividerBrush", "#263231");

            SetBrush("TextPrimaryBrush", "#E8F0EF");
            SetBrush("TextSecondaryBrush", "#A3B6B4");
            SetBrush("TextMutedBrush", "#748A87");

            SetBrush("NavTrackBrush", "#1E2928");
            SetBrush("NavActiveBgBrush", "#2D3D3B");
            SetBrush("NavActiveTextBrush", "#70F7EA");

            SetBrush("ChipBgBrush", "#004540");
            SetBrush("ChipBorderBrush", "#1A6962");
            SetBrush("ChipTextBrush", "#B4F7EF");

            SetBrush("BadgeNeutralBgBrush", "#273534");
            SetBrush("BadgeNeutralTextBrush", "#C7D8D6");

            SetBrush("StatusOkBrush", "#4ADE80");
            SetBrush("StatusWarnBrush", "#FBBF24");
            SetBrush("StatusErrorBrush", "#F87171");
            SetBrush("LiveBadgeBgBrush", "#EF4444");

            SetBrush("AccentFillColorDefaultBrush", "#4FDBCE");
            SetBrush("AccentFillColorSecondaryBrush", "#39C5BB");
            SetBrush("AccentFillColorTertiaryBrush", "#2BB0A6");
            SetBrush("AccentTextFillColorPrimaryBrush", "#4FDBCE");
            SetBrush("TextOnAccentFillColorPrimaryBrush", "#003733");
        }
    }

    private void SetBrush(string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Resources[key] = brush;
    }

    private static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value) return value != 0;
        }
        catch (Exception) { }
        return true;
    }

    private async Task UpdateLoopAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CheckForUpdateAsync(manual: false).ConfigureAwait(false);
            }
            catch (Exception) { }

            try { await Task.Delay(TimeSpan.FromHours(1), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task<ReleaseInfo?> CheckForUpdateAsync(bool manual)
    {
        if (!manual && Config.LatestCheckedAt is DateTimeOffset at && DateTimeOffset.Now - at < Updates.CheckEvery)
            return LatestRelease;

        var info = await Updates.LatestReleaseAsync().ConfigureAwait(false);
        LatestRelease = info;
        Config.LatestVersion = info.Version;
        Config.LatestCheckedAt = DateTimeOffset.Now;
        Config.Save();

        bool newer = Updates.Newer(info.Version, Updates.Installed);
        await Dispatcher.InvokeAsync(() =>
        {
            window?.ShowUpdate();
            if (newer && notifiedUpdateVersion != info.Version)
            {
                notifiedUpdateVersion = info.Version;
                if (!IsWindowVisible)
                    tray?.ShowUpdateNotification(info.Version);
            }
        });
        return info;
    }

    public void ShowWindow()
    {
        if (quitting) return;
        window ??= new MainWindow(this);
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    public void SetSharing(bool on)
    {
        if (Config.Sharing == on && Config.SharingUntil == null) return;
        bool wasSnoozed = Config.IsSnoozed;
        Config.Sharing = on;
        Config.SharingUntil = null;
        Config.Save();
        Log.Write(on ? (wasSnoozed ? "Snooze ended, sharing resumed" : "Sharing on") : "Sharing off");
        Engine.Poke();
        Refresh();
    }

    public void Snooze(DateTimeOffset until)
    {
        Config.Sharing = true;
        Config.SharingUntil = until;
        Config.Save();
        Log.Write($"Snoozed until {until.LocalDateTime:g}");
        Engine.Poke();
        Refresh();
    }

    public void ResumeNow()
    {
        if (Config.Sharing && Config.SharingUntil == null) return;
        Config.Sharing = true;
        Config.SharingUntil = null;
        Config.Save();
        Log.Write("Snooze ended, sharing resumed");
        Engine.Poke();
        Refresh();
    }

    public void Refresh()
    {
        tray?.Show(Engine, Config);
        window?.Render();
    }

    public async void Quit()
    {
        if (quitting) return;
        quitting = true;
        window?.Close();
        stop.Cancel();
        try
        {
            if (running != null) await running.WaitAsync(TimeSpan.FromSeconds(5));
            await Engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception) { }
        Log.Write("Quit");
        tray?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        tray?.Dispose();
        single?.Dispose();
        base.OnExit(e);
    }
}
