using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DiscordPresence;

/// <summary>Compact tabbed window matching pc-presence: Now, Services, Settings.</summary>
public partial class MainWindow : Window
{
    private readonly App app;
    private readonly Config config;
    private readonly DispatcherTimer timer;
    private readonly DispatcherTimer savedTimer;
    private object? musicCoverShown;
    private object? videoThumbShown;
    private string gamesSignature = "";
    private int lastLogVersion = -1;
    private bool updateFound;
    private bool downloadingUpdate;
    private bool rendering;

    public MainWindow(App app)
    {
        this.app = app;
        config = app.Config;
        InitializeComponent();

        UrlBox.Text = config.Site.Url;
        SiteTokenBox.Password = config.Site.Token;
        MusicClientIdBox.Text = config.Discord.ClientId;
        WatchingClientIdBox.Text = config.Discord.WatchingClientId;
        BotTokenBox.Password = config.Discord.BotToken;
        UserIdBox.Text = config.Discord.UserId;

        HeaderVersion.Text = "v" + Updates.Installed;
        VersionText.Text = "Version " + Updates.Installed;
        ShowUpdate();
        ShowLog();

        savedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        savedTimer.Tick += (_, _) =>
        {
            savedTimer.Stop();
            SavedPill.Visibility = Visibility.Collapsed;
        };

        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Render();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                timer.Start();
                Render();
                _ = CheckForUpdateAsync(false);
            }
            else timer.Stop();
        };
    }

    // ---------- Navigation ----------

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (PanelNow == null || PanelServices == null || PanelSettings == null) return;
        PanelNow.Visibility = TabNow.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelServices.Visibility = TabServices.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelSettings.Visibility = TabSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (TabSettings.IsChecked == true) ShowLog();
    }

    public void ShowSaved()
    {
        savedTimer.Stop();
        SavedPill.Visibility = Visibility.Visible;
        savedTimer.Start();
    }

    // ---------- Render ----------

    public void Render()
    {
        if (!IsVisible) return;
        var e = app.Engine;
        bool sharing = config.Sharing;
        bool snoozed = config.IsSnoozed;
        bool active = sharing && !snoozed;

        rendering = true;
        SharingSwitch.IsChecked = active;
        MusicEnabledSwitch.IsChecked = config.Enabled.Music;
        WatchingEnabledSwitch.IsChecked = config.Enabled.Watching;
        GamesEnabledSwitch.IsChecked = config.Enabled.Games;
        SpotifySwitch.IsChecked = config.SpotifyStepAside;
        AutostartSwitch.IsChecked = Autostart.Enabled;
        rendering = false;

        // Sharing & Snooze hint
        if (!sharing)
        {
            SharingHint.Text = "Off: Discord activities and website sync paused";
            SnoozeButton.Content = "Snooze ▾";
            SnoozeButton.IsEnabled = false;
        }
        else if (snoozed && config.SharingUntil is DateTimeOffset u)
        {
            SharingHint.Text = $"Snoozed until {FormatSnoozeUntil(u)}";
            SnoozeButton.Content = $"Until {u.LocalDateTime:HH:mm} ▾";
            SnoozeButton.IsEnabled = true;
        }
        else
        {
            SharingHint.Text = "On: syncing Discord and mikubeam.de";
            SnoozeButton.Content = "Snooze ▾";
            SnoozeButton.IsEnabled = true;
        }

        AutostartHint.Text = Autostart.Enabled ? "Starts in the tray when you sign in"
            : Autostart.Elsewhere ? "Set up for another copy of discord-presence" : "Off: start it yourself";

        // Status Pills
        UpdatePill(PillMusic, PillMusicDot,
            !active || !config.Enabled.Music || !config.MusicConfigured ? PillState.Off
            : e.MusicIpcConnected ? PillState.Connected
            : PillState.Warning,
            !config.MusicConfigured ? "Set Music client ID & site token in Settings"
            : !config.Enabled.Music ? "Music → Discord is turned off"
            : !active ? "Paused"
            : e.MusicIpcConnected ? "Connected to Discord RPC"
            : e.MusicIpcError ?? "Connecting to Discord…");

        UpdatePill(PillVideo, PillVideoDot,
            !active || !config.Enabled.Watching || !config.WatchingConfigured ? PillState.Off
            : e.WatchIpcConnected ? PillState.Connected
            : PillState.Warning,
            !config.WatchingConfigured ? "Set Watching client ID & site token in Settings"
            : !config.Enabled.Watching ? "Video → Discord is turned off"
            : !active ? "Paused"
            : e.WatchIpcConnected ? "Connected to Discord RPC"
            : e.WatchIpcError ?? "Connecting to Discord…");

        bool botWanted = active && config.BotToken.Length > 0 && config.UserId.Length > 0
            && (config.Enabled.Games || (config.Enabled.Music && config.SpotifyStepAside));
        UpdatePill(PillBot, PillBotDot,
            !botWanted ? PillState.Off
            : e.GatewayReady && e.GatewayGuildCount > 0 ? PillState.Connected
            : e.GatewayError != null ? PillState.Error
            : PillState.Warning,
            config.BotToken.Length == 0 || config.UserId.Length == 0 ? "Set Bot token & User ID in Settings"
            : !botWanted ? "Off"
            : e.GatewayReady ? $"Connected as {e.GatewayBotName} ({e.GatewayGuildCount} server{(e.GatewayGuildCount == 1 ? "" : "s")})"
            : e.GatewayError ?? "Connecting to Discord Gateway…");

        string? siteAnyErr = e.SiteError ?? e.MusicError ?? e.WatchingError;
        string host = Uri.TryCreate(config.SiteUrl, UriKind.Absolute, out var uHost) ? uHost.Host : config.SiteUrl;
        UpdatePill(PillSite, PillSiteDot,
            config.SiteToken.Length == 0 ? PillState.Error
            : !active ? PillState.Off
            : siteAnyErr != null ? PillState.Error
            : e.LastSiteOk != null ? PillState.Connected
            : PillState.Warning,
            config.SiteToken.Length == 0 ? "Enter site token in Settings"
            : siteAnyErr != null ? $"{host}: {siteAnyErr}"
            : e.LastSiteOk is DateTimeOffset ok ? $"Last contact with {host} {Ago(ok)}"
            : $"Connecting to {host}…");

        RenderMusicCard(e, active);
        RenderVideoCard(e, active);
        RenderGamesCard(e, active);
        RenderServiceHints(e);

        if (TabSettings.IsChecked == true && Log.Version != lastLogVersion)
            ShowLog();
    }

    private void UpdatePill(Border pill, Ellipse dot, PillState state, string tooltip)
    {
        string brush = state switch
        {
            PillState.Connected => "StatusOkBrush",
            PillState.Warning or PillState.Connecting => "StatusWarnBrush",
            PillState.Error => "StatusErrorBrush",
            _ => "TextMutedBrush",
        };
        dot.SetResourceReference(Shape.FillProperty, brush);
        pill.ToolTip = tooltip;
    }

    private void RenderMusicCard(PresenceEngine e, bool active)
    {
        var track = e.CurrentTrack;
        bool showSpotify = active && config.Enabled.Music && config.SpotifyStepAside && e.SpotifyActive;
        SpotifyBadge.Visibility = showSpotify ? Visibility.Visible : Visibility.Collapsed;

        if (!active || !config.Enabled.Music || !config.MusicConfigured || track == null)
        {
            MusicBody.Visibility = MusicProgress.Visibility = MusicTimes.Visibility = Visibility.Collapsed;
            MusicEmpty.Visibility = Visibility.Visible;
            musicCoverShown = null;
            MusicEmpty.Text = !config.MusicConfigured ? "Add Music client ID & site token in Settings."
                : !config.Enabled.Music ? "Turned off in Services."
                : !active ? "Paused."
                : e.MusicError != null ? $"Error: {e.MusicError}"
                : "Nothing playing";
            return;
        }

        MusicEmpty.Visibility = Visibility.Collapsed;
        MusicBody.Visibility = Visibility.Visible;
        MusicTitle.Text = track.Name;
        MusicArtist.Text = track.Artist;
        bool showAlbum = !string.IsNullOrWhiteSpace(track.Album) && !string.Equals(track.Album, track.Name, StringComparison.OrdinalIgnoreCase);
        MusicAlbum.Text = showAlbum ? track.Album! : "";
        MusicAlbum.Visibility = showAlbum ? Visibility.Visible : Visibility.Collapsed;

        object cov = (object?)track.CoverImage ?? track.Name;
        if (!ReferenceEquals(cov, musicCoverShown))
        {
            musicCoverShown = cov;
            if (track.CoverImage != null)
            {
                MusicCover.Background = new ImageBrush(track.CoverImage) { Stretch = Stretch.UniformToFill };
                MusicCoverIcon.Visibility = Visibility.Collapsed;
            }
            else
            {
                MusicCover.SetResourceReference(Border.BackgroundProperty, "SubtleBgBrush");
                MusicCoverIcon.Visibility = Visibility.Visible;
            }
        }

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long elapsed = Math.Max(0, nowMs - track.EffectiveStartMs);
        if (track.DurationMs > 0)
        {
            MusicProgress.Visibility = MusicTimes.Visibility = Visibility.Visible;
            long clamped = Math.Min(elapsed, track.DurationMs);
            MusicProgress.Value = clamped * 1000.0 / track.DurationMs;
            MusicPosition.Text = Clock(clamped);
            MusicDuration.Text = Clock(track.DurationMs);
        }
        else
        {
            MusicProgress.Visibility = Visibility.Collapsed;
            MusicTimes.Visibility = Visibility.Visible;
            MusicPosition.Text = $"{Clock(elapsed)} elapsed";
            MusicDuration.Text = "";
        }
    }

    private void RenderVideoCard(PresenceEngine e, bool active)
    {
        var video = e.CurrentVideo;
        if (!active || !config.Enabled.Watching || !config.WatchingConfigured || video == null)
        {
            VideoBody.Visibility = VideoProgress.Visibility = VideoTimes.Visibility = Visibility.Collapsed;
            VideoDeviceBadge.Visibility = VideoStateBadge.Visibility = Visibility.Collapsed;
            VideoEmpty.Visibility = Visibility.Visible;
            videoThumbShown = null;
            VideoEmpty.Text = !config.WatchingConfigured ? "Add Watching client ID & site token in Settings."
                : !config.Enabled.Watching ? "Turned off in Services."
                : !active ? "Paused."
                : e.WatchingError != null ? $"Error: {e.WatchingError}"
                : "Nothing being watched";
            return;
        }

        VideoEmpty.Visibility = Visibility.Collapsed;
        VideoBody.Visibility = Visibility.Visible;
        VideoTitle.Text = video.Title;
        VideoChannel.Text = video.Channel ?? "";
        VideoChannel.Visibility = string.IsNullOrWhiteSpace(video.Channel) ? Visibility.Collapsed : Visibility.Visible;

        if (video.Device is "pc" or "phone")
        {
            VideoDeviceBadge.Visibility = Visibility.Visible;
            VideoDeviceIcon.Text = video.Device == "phone" ? "\uE8EA" : "\uE7F8";
            VideoDeviceText.Text = video.Device == "phone" ? "PHONE" : "PC";
        }
        else
        {
            VideoDeviceBadge.Visibility = Visibility.Collapsed;
        }

        if (video.Paused)
        {
            VideoStateBadge.Visibility = Visibility.Visible;
            VideoStateBadge.SetResourceReference(Border.BackgroundProperty, "StatusWarnBrush");
            VideoStateText.Text = "PAUSED";
        }
        else if (video.DurationMs is null or <= 0)
        {
            VideoStateBadge.Visibility = Visibility.Visible;
            VideoStateBadge.SetResourceReference(Border.BackgroundProperty, "LiveBadgeBgBrush");
            VideoStateText.Text = "LIVE";
        }
        else
        {
            VideoStateBadge.Visibility = Visibility.Collapsed;
        }

        object th = (object?)video.ThumbImage ?? video.Title;
        if (!ReferenceEquals(th, videoThumbShown))
        {
            videoThumbShown = th;
            if (video.ThumbImage != null)
            {
                VideoThumb.Background = new ImageBrush(video.ThumbImage) { Stretch = Stretch.UniformToFill };
                VideoThumbIcon.Visibility = Visibility.Collapsed;
            }
            else
            {
                VideoThumb.SetResourceReference(Border.BackgroundProperty, "SubtleBgBrush");
                VideoThumbIcon.Visibility = Visibility.Visible;
            }
        }

        if (video.PositionMs is long pos && video.DurationMs is long dur && dur > 0)
        {
            VideoProgress.Visibility = VideoTimes.Visibility = Visibility.Visible;
            VideoProgress.Value = Math.Clamp(pos * 1000.0 / dur, 0, 1000);
            VideoPosition.Text = Clock(pos);
            VideoDuration.Text = Clock(dur);
        }
        else
        {
            VideoProgress.Visibility = VideoTimes.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderGamesCard(PresenceEngine e, bool active)
    {
        string status = e.DiscordStatus;
        string statusBrush = status switch
        {
            "online" => "StatusOkBrush",
            "idle" => "StatusWarnBrush",
            "dnd" => "StatusErrorBrush",
            _ => "TextMutedBrush",
        };
        DiscordStatusDot.SetResourceReference(Shape.FillProperty, statusBrush);
        DiscordStatusText.Text = status.ToUpperInvariant();

        if (!active || !config.Enabled.Games || !config.GamesConfigured || e.CurrentGames.Count == 0)
        {
            GamesList.Children.Clear();
            gamesSignature = "";
            GamesEmpty.Visibility = Visibility.Visible;
            GamesEmpty.Text = !config.GamesConfigured ? "Add Bot token, User ID & site token in Settings."
                : !config.Enabled.Games ? "Turned off in Services."
                : !active ? "Paused."
                : e.SiteError != null ? $"Website error: {e.SiteError}"
                : status == "offline" ? "You appear offline or invisible on Discord."
                : "No game detected";
            return;
        }

        GamesEmpty.Visibility = Visibility.Collapsed;
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string sig = string.Join("|", e.CurrentGames.Select(g => $"{g.Name}:{g.Details}:{g.IconImage != null}"));
        if (sig != gamesSignature)
        {
            gamesSignature = sig;
            GamesList.Children.Clear();
            for (int i = 0; i < e.CurrentGames.Count; i++)
            {
                var g = e.CurrentGames[i];
                if (i > 0)
                    GamesList.Children.Add(new Border { Style = (Style)FindResource("CardDivider"), Margin = new Thickness(0, 6, 0, 6) });

                var row = new DockPanel();
                var timeBlock = new TextBlock
                {
                    Name = $"GameTime{i}",
                    Tag = g.StartMs,
                    Text = ElapsedShort(nowMs - g.StartMs),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0),
                };
                timeBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                DockPanel.SetDock(timeBlock, Dock.Right);
                row.Children.Add(timeBlock);

                var iconBox = new Border
                {
                    Width = 32,
                    Height = 32,
                    CornerRadius = new CornerRadius(6),
                    Margin = new Thickness(0, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                if (g.IconImage != null)
                {
                    iconBox.Background = new ImageBrush(g.IconImage) { Stretch = Stretch.UniformToFill };
                }
                else
                {
                    iconBox.SetResourceReference(Border.BackgroundProperty, "SubtleBgBrush");
                    var glyph = new TextBlock
                    {
                        Text = "\uE7FC",
                        FontFamily = (FontFamily)FindResource("IconFont"),
                        FontSize = 15,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    glyph.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                    iconBox.Child = glyph;
                }
                DockPanel.SetDock(iconBox, Dock.Left);
                row.Children.Add(iconBox);

                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var title = new TextBlock
                {
                    Text = g.Name,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                text.Children.Add(title);

                string sub = string.Join(" · ", new[] { g.Details, g.State }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (sub.Length > 0)
                {
                    var subBlock = new TextBlock
                    {
                        Text = sub,
                        FontSize = 11,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                    subBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                    text.Children.Add(subBlock);
                }

                row.Children.Add(text);
                GamesList.Children.Add(row);
            }
        }
        else
        {
            // Just tick elapsed times in-place
            foreach (var child in GamesList.Children.OfType<DockPanel>())
            {
                if (child.Children.Count > 0 && child.Children[0] is TextBlock tb && tb.Tag is long startMs)
                    tb.Text = ElapsedShort(nowMs - startMs);
            }
        }
    }

    private void RenderServiceHints(PresenceEngine e)
    {
        MusicServiceHint.Text = !config.MusicConfigured
            ? "Missing Music client ID or website token."
            : !config.Enabled.Music ? "Off."
            : e.MusicIpcConnected ? "Connected to Discord RPC."
            : e.MusicIpcError ?? "Waiting for Discord…";

        WatchingServiceHint.Text = !config.WatchingConfigured
            ? "Missing Watching client ID or website token."
            : !config.Enabled.Watching ? "Off."
            : e.WatchIpcConnected ? "Connected to Discord RPC."
            : e.WatchIpcError ?? "Waiting for Discord…";

        GamesServiceHint.Text = !config.GamesConfigured
            ? "Missing Bot token, User ID or website token."
            : !config.Enabled.Games ? "Off."
            : e.GatewayReady ? $"Bot {e.GatewayBotName} connected ({e.GatewayGuildCount} server{(e.GatewayGuildCount == 1 ? "" : "s")})."
            : e.GatewayError ?? "Connecting to Discord Gateway…";
    }

    private static string FormatSnoozeUntil(DateTimeOffset until)
    {
        var local = until.LocalDateTime;
        return local.Date == DateTime.Today ? $"{local:HH:mm}" : $"{local:HH:mm} (tomorrow)";
    }

    private static string Clock(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    private static string ElapsedShort(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} h {t.Minutes} min";
        return $"{Math.Max(0, (int)t.TotalMinutes)} min";
    }

    private static string Ago(DateTimeOffset when)
    {
        double s = (DateTimeOffset.Now - when).TotalSeconds;
        if (s < 10) return "just now";
        if (s < 60) return $"{(int)s} s ago";
        if (s < 3600) return $"{(int)(s / 60)} min ago";
        return $"at {when.LocalDateTime:t}";
    }

    // ---------- Sharing, Snooze, Services, Autostart ----------

    private void OnSharing(object sender, RoutedEventArgs e)
    {
        if (!rendering) app.SetSharing(SharingSwitch.IsChecked == true);
    }

    private void OnSnoozeClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SnoozeButton, Placement = PlacementMode.Bottom };
        menu.Items.Add(MakeSnoozeMenuItem("30 minutes", () => DateTimeOffset.Now.AddMinutes(30)));
        menu.Items.Add(MakeSnoozeMenuItem("1 hour", () => DateTimeOffset.Now.AddHours(1)));
        menu.Items.Add(MakeSnoozeMenuItem("2 hours", () => DateTimeOffset.Now.AddHours(2)));
        menu.Items.Add(MakeSnoozeMenuItem("Until tomorrow", () => new DateTimeOffset(DateTime.Today.AddDays(1))));
        if (config.IsSnoozed)
        {
            menu.Items.Add(new Separator());
            var resume = new MenuItem { Header = "Resume now", FontWeight = FontWeights.SemiBold };
            resume.Click += (_, _) => app.ResumeNow();
            menu.Items.Add(resume);
        }
        menu.IsOpen = true;
    }

    private MenuItem MakeSnoozeMenuItem(string label, Func<DateTimeOffset> untilFactory)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => app.Snooze(untilFactory());
        return item;
    }

    private void OnServiceToggle(object sender, RoutedEventArgs e)
    {
        if (rendering) return;
        bool music = MusicEnabledSwitch.IsChecked == true;
        bool watching = WatchingEnabledSwitch.IsChecked == true;
        bool games = GamesEnabledSwitch.IsChecked == true;
        if (config.Enabled.Music == music && config.Enabled.Watching == watching && config.Enabled.Games == games) return;
        config.Enabled.Music = music;
        config.Enabled.Watching = watching;
        config.Enabled.Games = games;
        config.Save();
        Log.Write($"Services: music={(music ? "on" : "off")}, video={(watching ? "on" : "off")}, games={(games ? "on" : "off")}");
        app.Engine.Poke();
        ShowSaved();
        Render();
    }

    private void OnSpotifyToggle(object sender, RoutedEventArgs e)
    {
        if (rendering) return;
        bool on = SpotifySwitch.IsChecked == true;
        if (config.SpotifyStepAside == on) return;
        config.SpotifyStepAside = on;
        config.Save();
        Log.Write(on ? "Step aside for Spotify: on" : "Step aside for Spotify: off");
        app.Engine.Poke();
        ShowSaved();
        Render();
    }

    private void OnAutostart(object sender, RoutedEventArgs e)
    {
        if (rendering) return;
        try
        {
            Autostart.Enabled = AutostartSwitch.IsChecked == true;
            Log.Write(Autostart.Enabled ? "Autostart on" : "Autostart off");
            ShowSaved();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't change the autostart: " + ex.Message, "discord-presence");
        }
        Render();
    }

    // ---------- Settings & Tests ----------

    private void SaveFields()
    {
        string url = UrlBox.Text.Trim();
        string normalizedUrl = url.Length == 0 ? "https://mikubeam.de" : url;
        string siteToken = SiteTokenBox.Password.Trim();
        string musicId = MusicClientIdBox.Text.Trim();
        string watchId = WatchingClientIdBox.Text.Trim();
        string botToken = BotTokenBox.Password.Trim();
        string userId = UserIdBox.Text.Trim();

        bool changed = normalizedUrl != config.Site.Url
            || siteToken != config.Site.Token
            || musicId != config.Discord.ClientId
            || watchId != config.Discord.WatchingClientId
            || botToken != config.Discord.BotToken
            || userId != config.Discord.UserId;

        if (!changed) return;

        config.Site.Url = normalizedUrl;
        config.Site.Token = siteToken;
        config.Discord.ClientId = musicId;
        config.Discord.WatchingClientId = watchId;
        config.Discord.BotToken = botToken;
        config.Discord.UserId = userId;
        config.Save();
        app.Engine.Poke();
        ShowSaved();
    }

    private void OnConfigFieldBlur(object sender, RoutedEventArgs e) => SaveFields();

    private async void OnTestSite(object sender, RoutedEventArgs e)
    {
        SaveFields();
        TestSiteButton.IsEnabled = false;
        Result(TestSiteIcon, TestSiteResult, "", "Testing…", null);
        try
        {
            await SiteClient.TestWebsiteAsync(config.SiteUrl, config.SiteToken);
            Result(TestSiteIcon, TestSiteResult, "\uE73E", "Website and token work", "StatusOkBrush");
        }
        catch (Exception ex)
        {
            Result(TestSiteIcon, TestSiteResult, "\uE783", SiteClient.Reason(ex), "StatusErrorBrush");
        }
        TestSiteButton.IsEnabled = true;
    }

    private async void OnTestDiscord(object sender, RoutedEventArgs e)
    {
        SaveFields();
        TestDiscordButton.IsEnabled = false;
        Result(TestDiscordIcon, TestDiscordResult, "", "Testing…", null);
        try
        {
            var res = await SiteClient.TestDiscordAsync(config.ClientId, config.WatchingClientId, config.BotToken);
            string summary = $"Bot: {res.BotUsername} · Music: {res.MusicAppName}";
            if (res.WatchingAppName != null) summary += $" · Video: {res.WatchingAppName}";
            Result(TestDiscordIcon, TestDiscordResult, "\uE73E", summary, "StatusOkBrush");
        }
        catch (Exception ex)
        {
            Result(TestDiscordIcon, TestDiscordResult, "\uE783", SiteClient.Reason(ex), "StatusErrorBrush");
        }
        TestDiscordButton.IsEnabled = true;
    }

    private static void Result(TextBlock icon, TextBlock text, string glyph, string message, string? brush)
    {
        icon.Text = glyph;
        icon.Visibility = glyph.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (brush != null) icon.SetResourceReference(TextBlock.ForegroundProperty, brush);
        text.Text = message;
        text.Visibility = Visibility.Visible;
    }

    // ---------- Recent activity log ----------

    private void ShowLog()
    {
        lastLogVersion = Log.Version;
        LogList.Children.Clear();
        var entries = Log.Recent();
        if (entries.Length == 0)
        {
            LogList.Children.Add(new TextBlock
            {
                Text = "No activity yet.",
                Style = (Style)FindResource("Hint"),
            });
            return;
        }
        foreach (var entry in entries)
        {
            var row = new DockPanel { Margin = new Thickness(0, 1.5, 0, 1.5) };
            var time = new TextBlock
            {
                Text = entry.Time.ToString("HH:mm:ss"),
                FontSize = 10.5,
                FontFamily = new FontFamily("Consolas, Cascadia Mono, Segoe UI"),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            time.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            DockPanel.SetDock(time, Dock.Left);
            row.Children.Add(time);

            var msg = new TextBlock
            {
                Text = entry.Message,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            };
            msg.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            row.Children.Add(msg);
            LogList.Children.Add(row);
        }
    }

    // ---------- Updates & About ----------

    public void ShowUpdate()
    {
        string? latest = app.LatestRelease?.Version ?? config.LatestVersion;
        bool newer = latest != null && Updates.Newer(latest, Updates.Installed);
        updateFound = newer;
        UpdateCard.Visibility = newer ? Visibility.Visible : Visibility.Collapsed;
        if (newer)
        {
            UpdateText.Text = $"Version {latest} is available (you have {Updates.Installed})";
            if (!downloadingUpdate)
            {
                UpdateButton.Content = app.LatestRelease?.AssetUrl != null ? "Update" : "Download";
                CheckButton.Content = app.LatestRelease?.AssetUrl != null ? "Update" : "Download";
            }
        }
        else if (!downloadingUpdate)
        {
            CheckButton.Content = "Check for update";
        }
    }

    private async System.Threading.Tasks.Task CheckForUpdateAsync(bool manual)
    {
        ShowUpdate();
        if (!manual && config.LatestCheckedAt is DateTimeOffset at && DateTimeOffset.Now - at < Updates.CheckEvery) return;
        if (manual)
        {
            CheckButton.IsEnabled = false;
            CheckResult.Visibility = Visibility.Visible;
            CheckResult.Text = "Looking on GitHub…";
        }
        try
        {
            var release = await app.CheckForUpdateAsync(manual);
            ShowUpdate();
            if (manual && release != null)
            {
                bool newer = Updates.Newer(release.Version, Updates.Installed);
                CheckResult.Text = newer ? $"Version {release.Version} is available" : "You have the newest version";
            }
        }
        catch (Exception)
        {
            if (manual) CheckResult.Text = "GitHub not reachable";
        }
        if (!downloadingUpdate) CheckButton.IsEnabled = true;
    }

    private async System.Threading.Tasks.Task StartUpdateAsync()
    {
        if (downloadingUpdate) return;
        string? assetUrl = app.LatestRelease?.AssetUrl;
        if (string.IsNullOrEmpty(assetUrl))
        {
            try
            {
                var info = await Updates.LatestReleaseAsync();
                assetUrl = info.AssetUrl;
            }
            catch (Exception) { }
        }

        if (string.IsNullOrEmpty(assetUrl))
        {
            Open(Updates.Releases);
            return;
        }

        downloadingUpdate = true;
        UpdateButton.IsEnabled = false;
        CheckButton.IsEnabled = false;
        UpdateButton.Content = "Downloading…";
        CheckResult.Visibility = Visibility.Visible;
        CheckResult.Text = "Downloading update…";

        bool launched = await Updates.DownloadAndInstallAsync(
            assetUrl,
            reopenTray: false,
            onProgress: pct => Dispatcher.BeginInvoke(() =>
            {
                UpdateButton.Content = $"{pct}%";
                CheckResult.Text = $"Downloading update… {pct}%";
            }));

        if (launched)
        {
            app.Quit();
            return;
        }

        downloadingUpdate = false;
        UpdateButton.IsEnabled = true;
        CheckButton.IsEnabled = true;
        UpdateButton.Content = "Update";
        CheckResult.Text = "Update failed — opening GitHub releases";
        Open(Updates.Releases);
    }

    private void OnUpdateClick(object sender, RoutedEventArgs e) => _ = StartUpdateAsync();

    private void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        if (updateFound) _ = StartUpdateAsync();
        else _ = CheckForUpdateAsync(true);
    }

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        if (File.Exists(Log.FilePath)) Open(Log.FilePath);
        else MessageBox.Show(this, "No log yet.", "discord-presence");
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e) => Open(Config.Folder);
    private void OnSource(object sender, RoutedEventArgs e) => Open(Updates.Source);
    private void OnQuit(object sender, RoutedEventArgs e) => app.Quit();

    private static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception) { }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        SaveFields();
        if (!app.Quitting)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }
}
