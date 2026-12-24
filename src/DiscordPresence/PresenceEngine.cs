using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordPresence;

/// <summary>
/// Orchestrates all three discord-presence pipelines:
/// 1. Music (GET /api/now-playing → Discord RPC "Listening to")
/// 2. Video (GET /api/watching-now → Discord RPC "Watching")
/// 3. Games (Discord Bot Gateway → POST /api/presence)
/// </summary>
public sealed partial class PresenceEngine : IAsyncDisposable
{
    private const int MusicPollSeconds = 10;
    private const int WatchingPollSeconds = 15;
    private const int SiteHeartbeatSeconds = 60;
    private const int LeaderHeartbeatSeconds = 45;
    private static readonly TimeSpan SessionGrace = TimeSpan.FromMinutes(3);

    private sealed class GameSession
    {
        public long StartMs { get; set; }
        public DateTimeOffset? GoneSince { get; set; }
    }

    private readonly Config config;
    private readonly SemaphoreSlim pokeSignal = new(0, 1);
    private readonly SemaphoreSlim musicGate = new(1, 1);
    private readonly SemaphoreSlim watchingGate = new(1, 1);
    private readonly SemaphoreSlim configGate = new(1, 1);
    private readonly Dictionary<string, GameSession> sessions = new(StringComparer.Ordinal);
    private readonly object sessionGate = new();

    private DiscordIpc? musicIpc;
    private DiscordIpc? watchIpc;
    private Gateway? gateway;

    private string? activeMusicClientId;
    private string? activeWatchClientId;
    private string? activeBotToken;
    private string? activeUserId;

    private string? currentTrackKey;
    private string sentMusicJson = "null";
    private string? currentVideoKey;
    private string sentWatchJson = "null";
    private long? lastWatchStartMs;
    private long? lastWatchEndMs;

    private int presenceSeq;
    private CancellationTokenSource? pushDebounceCts;
    private string? pushedPresenceJson;
    private string? pushError;
    private int pushFailCount;
    private DateTimeOffset? nextPushRetryAt;

    private DateTimeOffset nextMusicPoll = DateTimeOffset.MinValue;
    private DateTimeOffset nextWatchPoll = DateTimeOffset.MinValue;
    private DateTimeOffset nextHeartbeat = DateTimeOffset.MinValue;
    private DateTimeOffset nextLeaderHeartbeat = DateTimeOffset.MinValue;
    private bool leaderClaimed;
    private bool stopped;

    public TrackInfo? CurrentTrack { get; private set; }
    public VideoInfo? CurrentVideo { get; private set; }
    public string DiscordStatus { get; private set; } = "offline";
    public IReadOnlyList<GameInfo> CurrentGames { get; private set; } = Array.Empty<GameInfo>();
    public bool SpotifyActive { get; private set; }

    public string? MusicError { get; private set; }
    public string? WatchingError { get; private set; }
    public string? SiteError { get; private set; }
    public DateTimeOffset? LastSiteOk { get; private set; }
    public DateTimeOffset? NextSiteRetryAt => nextPushRetryAt;

    public bool MusicIpcConnected => musicIpc?.Connected == true;
    public string? MusicIpcError => musicIpc?.LastError;
    public bool WatchIpcConnected => watchIpc?.Connected == true;
    public string? WatchIpcError => watchIpc?.LastError;
    public bool GatewayReady => gateway?.Ready == true;
    public string? GatewayBotName => gateway?.BotUsername;
    public int GatewayGuildCount => gateway?.GuildCount ?? 0;
    public string? GatewayError => gateway?.LastError;

    public event Action? Changed;

    public PresenceEngine(Config config)
    {
        this.config = config;
    }

    public void Poke()
    {
        nextMusicPoll = DateTimeOffset.MinValue;
        nextWatchPoll = DateTimeOffset.MinValue;
        nextLeaderHeartbeat = DateTimeOffset.MinValue;
        if (pokeSignal.CurrentCount == 0)
            pokeSignal.Release();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !stopped)
        {
            // Auto-expire snooze cleanly.
            if (config.SharingUntil is DateTimeOffset u && u <= DateTimeOffset.Now)
            {
                config.SharingUntil = null;
                config.Save();
                Log.Write("Snooze ended, sharing resumed");
                NotifyChanged();
            }

            await ReconcileConnectionsAsync().ConfigureAwait(false);

            var now = DateTimeOffset.Now;
            bool active = config.ActiveSharing;

            // Leader lease heartbeat (lets pc-presence / phone-presence know discord-presence is alive).
            bool wantLeader = active && config.SiteToken.Length > 0
                && (config.MusicConfigured || config.WatchingConfigured || config.GamesConfigured);
            if (wantLeader)
            {
                if (now >= nextLeaderHeartbeat)
                {
                    nextLeaderHeartbeat = now.AddSeconds(LeaderHeartbeatSeconds);
                    try
                    {
                        await SiteClient.ReportLeaderAsync(config.SiteUrl, config.SiteToken, "primary", true, ct).ConfigureAwait(false);
                        leaderClaimed = true;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (Exception) { }
                }
            }
            else if (leaderClaimed && config.SiteToken.Length > 0)
            {
                leaderClaimed = false;
                try { await SiteClient.ReportLeaderAsync(config.SiteUrl, config.SiteToken, "primary", false, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception) { }
            }

            // Music polling
            if (active && config.Enabled.Music && config.MusicConfigured)
            {
                if (now >= nextMusicPoll)
                {
                    nextMusicPoll = now.AddSeconds(MusicPollSeconds);
                    await UpdateMusicAsync(ct).ConfigureAwait(false);
                }
            }
            else if (sentMusicJson != "null" || CurrentTrack != null)
            {
                await ClearMusicAsync().ConfigureAwait(false);
            }

            // Watching polling
            if (active && config.Enabled.Watching && config.WatchingConfigured)
            {
                if (now >= nextWatchPoll)
                {
                    nextWatchPoll = now.AddSeconds(WatchingPollSeconds);
                    await UpdateWatchingAsync(ct).ConfigureAwait(false);
                }
            }
            else if (sentWatchJson != "null" || CurrentVideo != null)
            {
                await ClearWatchingAsync().ConfigureAwait(false);
            }

            // Games heartbeat
            if (active && config.Enabled.Games && config.GamesConfigured)
            {
                if (gateway?.Ready == true && now >= nextHeartbeat)
                {
                    if (nextPushRetryAt == null || now >= nextPushRetryAt.Value)
                    {
                        nextHeartbeat = now.AddSeconds(SiteHeartbeatSeconds);
                        await PushGamesAsync(DiscordStatus, CurrentGames, ct).ConfigureAwait(false);
                    }
                }
            }
            else if (pushedPresenceJson != null && config.SiteToken.Length > 0)
            {
                // Clear games on the site when paused/disabled.
                pushedPresenceJson = null;
                await PushGamesAsync("offline", Array.Empty<GameInfo>(), ct, isClear: true).ConfigureAwait(false);
            }

            try
            {
                await pokeSignal.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async Task StopAsync()
    {
        stopped = true;
        pushDebounceCts?.Cancel();

        var tasks = new List<Task>();
        if (musicIpc != null) tasks.Add(musicIpc.StopAsync());
        if (watchIpc != null) tasks.Add(watchIpc.StopAsync());
        if (gateway != null) tasks.Add(gateway.StopAsync());
        if (config.SiteToken.Length > 0 && leaderClaimed)
        {
            leaderClaimed = false;
            tasks.Add(SiteClient.ReportLeaderAsync(config.SiteUrl, config.SiteToken, "primary", false));
        }
        if (config.GamesConfigured && config.SiteToken.Length > 0)
            tasks.Add(SiteClient.PushPresenceAsync(config.SiteUrl, config.SiteToken, "offline", Array.Empty<GameInfo>()));

        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception) { }
    }

    private async Task ReconcileConnectionsAsync()
    {
        await configGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool active = config.ActiveSharing;

            // Music RPC
            bool wantMusic = active && config.Enabled.Music && config.MusicConfigured;
            string desiredMusicId = wantMusic ? config.ClientId : "";
            if (desiredMusicId != (activeMusicClientId ?? ""))
            {
                if (musicIpc != null)
                {
                    await musicIpc.DisposeAsync().ConfigureAwait(false);
                    musicIpc = null;
                }
                activeMusicClientId = desiredMusicId;
                sentMusicJson = "null";
                if (wantMusic)
                {
                    musicIpc = new DiscordIpc("Music", desiredMusicId);
                    musicIpc.StateChanged += NotifyChanged;
                    musicIpc.Start();
                    nextMusicPoll = DateTimeOffset.MinValue;
                }
                else
                {
                    CurrentTrack = null;
                    currentTrackKey = null;
                    MusicError = null;
                }
                NotifyChanged();
            }

            // Watching RPC
            bool wantWatch = active && config.Enabled.Watching && config.WatchingConfigured;
            string desiredWatchId = wantWatch ? config.WatchingClientId : "";
            if (desiredWatchId != (activeWatchClientId ?? ""))
            {
                if (watchIpc != null)
                {
                    await watchIpc.DisposeAsync().ConfigureAwait(false);
                    watchIpc = null;
                }
                activeWatchClientId = desiredWatchId;
                sentWatchJson = "null";
                lastWatchStartMs = null;
                lastWatchEndMs = null;
                if (wantWatch)
                {
                    watchIpc = new DiscordIpc("Watching", desiredWatchId);
                    watchIpc.StateChanged += NotifyChanged;
                    watchIpc.Start();
                    nextWatchPoll = DateTimeOffset.MinValue;
                }
                else
                {
                    CurrentVideo = null;
                    currentVideoKey = null;
                    WatchingError = null;
                }
                NotifyChanged();
            }

            // Bot Gateway (needed for Games, and also for Spotify step-aside detection!)
            bool wantBot = active && config.BotToken.Length > 0 && config.UserId.Length > 0
                && (config.Enabled.Games || (config.Enabled.Music && config.SpotifyStepAside));
            string desiredBot = wantBot ? config.BotToken : "";
            string desiredUser = wantBot ? config.UserId : "";
            if (desiredBot != (activeBotToken ?? "") || desiredUser != (activeUserId ?? ""))
            {
                if (gateway != null)
                {
                    await gateway.DisposeAsync().ConfigureAwait(false);
                    gateway = null;
                }
                activeBotToken = desiredBot;
                activeUserId = desiredUser;
                SpotifyActive = false;
                if (wantBot)
                {
                    gateway = new Gateway(desiredBot, desiredUser, OnPresenceAsync);
                    gateway.StateChanged += NotifyChanged;
                    gateway.Start();
                    nextHeartbeat = DateTimeOffset.Now.AddSeconds(SiteHeartbeatSeconds);
                }
                else
                {
                    DiscordStatus = "offline";
                    CurrentGames = Array.Empty<GameInfo>();
                    SiteError = null;
                }
                NotifyChanged();
            }
        }
        finally
        {
            configGate.Release();
        }
    }

    // ---------- Music → Discord RPC ----------

    private async Task UpdateMusicAsync(CancellationToken ct)
    {
        if (!await musicGate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            try
            {
                var track = await SiteClient.FetchNowPlayingAsync(config.SiteUrl, config.SiteToken, ct).ConfigureAwait(false);
                string? key = track == null ? null : $"{track.Artist}|{track.Name}|{track.StartedAtMs}";
                if (key != currentTrackKey)
                {
                    currentTrackKey = key;
                    CurrentTrack = track;
                    Log.Write(track != null ? $"Now playing: {track.Artist} – {track.Name}" : "Music stopped");
                }
                else if (track != null)
                {
                    CurrentTrack = track;
                }
                MusicError = null;
                LastSiteOk = DateTimeOffset.Now;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                MusicError = SiteClient.Reason(ex);
                Log.Write($"Music: {MusicError}");
            }

            bool suppress = config.SpotifyStepAside && SpotifyActive;
            var activity = CurrentTrack != null && !suppress ? BuildMusicActivity(CurrentTrack) : null;
            string json = activity?.ToJsonString() ?? "null";
            if (json != sentMusicJson && musicIpc != null)
            {
                sentMusicJson = json;
                await musicIpc.SetActivityAsync(activity).ConfigureAwait(false);
            }
            NotifyChanged();
        }
        finally
        {
            musicGate.Release();
        }
    }

    private async Task ClearMusicAsync()
    {
        CurrentTrack = null;
        currentTrackKey = null;
        sentMusicJson = "null";
        MusicError = null;
        if (musicIpc != null)
            await musicIpc.SetActivityAsync(null).ConfigureAwait(false);
        NotifyChanged();
    }

    private static JsonObject BuildMusicActivity(TrackInfo track)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long? end = track.DurationMs > 0 ? track.EffectiveStartMs + track.DurationMs : null;

        string artistUrl = $"https://www.youtube.com/results?search_query={Uri.EscapeDataString(track.Artist)}";
        string buttonLabel = track.Url?.StartsWith("https://music.youtube.com/", StringComparison.OrdinalIgnoreCase) == true
            ? "Listen on YouTube Music"
            : "Listen on YouTube";
        string? cover = LimitUrl(track.Cover, 256);
        string? buttonUrl = LimitUrl(track.Url, 512);

        var timestamps = new JsonObject { ["start"] = track.EffectiveStartMs };
        if (end is long e && now < e)
            timestamps["end"] = e;

        var obj = new JsonObject
        {
            ["type"] = 2, // Listening to
            ["status_display_type"] = 2,
            ["details"] = Field(track.Name),
            ["state"] = Field(track.Artist),
            ["timestamps"] = timestamps,
            ["instance"] = false,
        };

        string? detailsUrl = LimitUrl(track.Url, 256);
        if (detailsUrl != null) obj["details_url"] = detailsUrl;
        string? stateUrl = LimitUrl(artistUrl, 256);
        if (stateUrl != null) obj["state_url"] = stateUrl;

        if (cover != null)
        {
            var assets = new JsonObject { ["large_image"] = cover };
            if (!SameText(track.Album, track.Name))
            {
                string? albumField = Field(track.Album);
                if (albumField != null) assets["large_text"] = albumField;
            }
            obj["assets"] = assets;
        }

        if (buttonUrl != null)
        {
            obj["buttons"] = new JsonArray
            {
                new JsonObject { ["label"] = buttonLabel, ["url"] = buttonUrl },
            };
        }

        return obj;
    }

    // ---------- Watching → Discord RPC ----------

    private async Task UpdateWatchingAsync(CancellationToken ct)
    {
        if (!await watchingGate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var video = await SiteClient.FetchNowWatchingAsync(config.SiteUrl, config.SiteToken, ct).ConfigureAwait(false);
            string? key = video == null ? null : $"{video.Title}|{video.Channel}";
            if (key != currentVideoKey)
            {
                currentVideoKey = key;
                Log.Write(video != null ? $"Watching: {video.Title}{(video.Channel != null ? $" ({video.Channel})" : "")}" : "Video stopped");
            }
            CurrentVideo = video;
            WatchingError = null;
            LastSiteOk = DateTimeOffset.Now;

            var activity = video != null ? BuildWatchingActivity(video) : null;
            string json = activity?.ToJsonString() ?? "null";
            if (json != sentWatchJson && watchIpc != null)
            {
                sentWatchJson = json;
                await watchIpc.SetActivityAsync(activity).ConfigureAwait(false);
            }
            NotifyChanged();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            WatchingError = SiteClient.Reason(ex);
            Log.Write($"Watching: {WatchingError}");
            NotifyChanged();
        }
        finally
        {
            watchingGate.Release();
        }
    }

    private async Task ClearWatchingAsync()
    {
        CurrentVideo = null;
        currentVideoKey = null;
        sentWatchJson = "null";
        lastWatchStartMs = null;
        lastWatchEndMs = null;
        WatchingError = null;
        if (watchIpc != null)
            await watchIpc.SetActivityAsync(null).ConfigureAwait(false);
        NotifyChanged();
    }

    private JsonObject BuildWatchingActivity(VideoInfo video)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long since = video.StartMs is long s && s <= now + 60_000 ? Math.Min(s, now) : now;

        JsonObject? timestamps = null;
        if (!video.Paused)
        {
            if (video.PositionMs is long pos && video.DurationMs is long dur && dur > 0)
            {
                long start = now - pos;
                if (lastWatchStartMs is long ps && lastWatchEndMs is long pe
                    && Math.Abs(ps - start) < 3_000 && (pe - ps) == dur)
                {
                    timestamps = new JsonObject { ["start"] = ps, ["end"] = pe };
                }
                else
                {
                    lastWatchStartMs = start;
                    lastWatchEndMs = start + dur;
                    timestamps = new JsonObject { ["start"] = start, ["end"] = start + dur };
                }
            }
            else
            {
                lastWatchStartMs = null;
                lastWatchEndMs = null;
                timestamps = new JsonObject { ["start"] = since };
            }
        }
        else
        {
            lastWatchStartMs = null;
            lastWatchEndMs = null;
        }

        var assets = new JsonObject();
        string? thumb = LimitUrl(video.Thumb, 256);
        if (thumb != null) assets["large_image"] = thumb;
        if (video.Device is "pc" or "phone")
        {
            assets["small_image"] = video.Device;
            assets["small_text"] = video.Device == "phone" ? "Phone" : "PC";
        }

        string? stateText = video.Paused
            ? $"Paused{(video.Channel != null ? $" · {video.Channel}" : "")}"
            : video.Channel;

        var obj = new JsonObject
        {
            ["type"] = 3, // Watching
            ["status_display_type"] = 2,
            ["details"] = Field(video.Title),
            ["state"] = Field(stateText),
            ["instance"] = false,
        };
        if (timestamps != null) obj["timestamps"] = timestamps;
        if (assets.Count > 0) obj["assets"] = assets;
        return obj;
    }

    // ---------- Discord Gateway → Games → Website ----------

    private async Task OnPresenceAsync(PresenceSnapshot snapshot)
    {
        bool wasSpotify = SpotifyActive;
        SpotifyActive = snapshot.Activities.Any(a => a.Type == 2 && string.Equals(a.Name, "Spotify", StringComparison.Ordinal));
        if (wasSpotify != SpotifyActive)
        {
            Log.Write(SpotifyActive ? "Spotify detected – music status stepping aside" : "Spotify ended – resuming music status");
            if (config.MusicConfigured && config.Enabled.Music && config.SpotifyStepAside)
                Poke();
        }

        pushDebounceCts?.Cancel();
        int seq = Interlocked.Increment(ref presenceSeq);

        var rawGames = snapshot.Activities
            .Where(a => a.Type == 0 && !string.IsNullOrWhiteSpace(a.Name) && a.ApplicationId != config.ClientId)
            .ToList();

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var gameList = new List<GameInfo>(rawGames.Count);
        var playingNames = new HashSet<string>(rawGames.Select(a => a.Name), StringComparer.Ordinal);
        ForgetEndedSessions(playingNames);

        foreach (var a in rawGames)
        {
            long start = SessionStart(a.Name, a.TimestampStartMs ?? a.CreatedAtMs, nowMs);
            string? icon = null;
            if (!string.IsNullOrWhiteSpace(a.ApplicationId))
                icon = await SiteClient.FetchDiscordAppIconAsync(a.ApplicationId).ConfigureAwait(false);
            icon ??= AssetUrl(a);
            var iconImg = await SiteClient.FetchImageAsync(icon).ConfigureAwait(false);
            gameList.Add(new GameInfo(a.Name, a.Details, a.State, start, icon, iconImg));
        }

        if (seq != Volatile.Read(ref presenceSeq)) return;

        DiscordStatus = snapshot.Status;
        CurrentGames = gameList;
        NotifyChanged();

        if (!config.ActiveSharing || !config.Enabled.Games || !config.GamesConfigured) return;

        var cts = new CancellationTokenSource();
        pushDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2_000, cts.Token).ConfigureAwait(false);
                string nextJson = SerializePresence(DiscordStatus, CurrentGames);
                if (nextJson != pushedPresenceJson)
                    await PushGamesAsync(DiscordStatus, CurrentGames, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task PushGamesAsync(string status, IReadOnlyList<GameInfo> games, CancellationToken ct, bool isClear = false)
    {
        if (!config.GamesConfigured || config.SiteToken.Length == 0) return;
        try
        {
            await SiteClient.PushPresenceAsync(config.SiteUrl, config.SiteToken, status, games, ct).ConfigureAwait(false);
            if (pushError != null) Log.Write("Website: reachable again");
            pushError = null;
            SiteError = null;
            pushFailCount = 0;
            nextPushRetryAt = null;
            LastSiteOk = DateTimeOffset.Now;

            string json = SerializePresence(status, games);
            if (!isClear && json != pushedPresenceJson)
            {
                pushedPresenceJson = json;
                string summary = games.Count > 0 ? string.Join(", ", games.Select(g => g.Name)) : "no game";
                Log.Write($"Website: {summary} ({status})");
            }
            NotifyChanged();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            string msg = SiteClient.Reason(ex);
            if (msg != pushError) Log.Write($"Website: update failed – {msg}");
            pushError = msg;
            SiteError = msg;
            pushFailCount++;
            double backoffSecs = Math.Min(5 * Math.Pow(2, Math.Min(pushFailCount - 1, 6)), 300);
            nextPushRetryAt = DateTimeOffset.Now.AddSeconds(backoffSecs);
            NotifyChanged();
        }
    }

    private static string SerializePresence(string status, IReadOnlyList<GameInfo> games)
        => status + "|" + string.Join(";", games.Select(g => $"{g.Name}:{g.Details}:{g.State}:{g.StartMs}:{g.Icon}"));

    private long SessionStart(string name, long? reported, long nowMs)
    {
        lock (sessionGate)
        {
            long start = reported ?? nowMs;
            if (!sessions.TryGetValue(name, out var s))
            {
                sessions[name] = new GameSession { StartMs = start };
                return start;
            }
            s.StartMs = Math.Min(s.StartMs, start);
            s.GoneSince = null;
            return s.StartMs;
        }
    }

    private void ForgetEndedSessions(HashSet<string> playing)
    {
        lock (sessionGate)
        {
            var now = DateTimeOffset.Now;
            var toRemove = new List<string>();
            foreach (var kv in sessions)
            {
                if (kv.Value.GoneSince is DateTimeOffset gone && now - gone > SessionGrace)
                    toRemove.Add(kv.Key);
                else if (!playing.Contains(kv.Key))
                    kv.Value.GoneSince ??= now;
            }
            foreach (string key in toRemove) sessions.Remove(key);
        }
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsRegex();

    private static string? AssetUrl(RawActivity a)
    {
        string? image = a.LargeImage;
        if (string.IsNullOrEmpty(image)) return null;
        if (image.StartsWith("mp:", StringComparison.Ordinal))
            return $"https://media.discordapp.net/{image[3..]}";
        if (DigitsRegex().IsMatch(image) && !string.IsNullOrEmpty(a.ApplicationId))
            return $"https://cdn.discordapp.com/app-assets/{a.ApplicationId}/{image}.png?size=128";
        return null;
    }

    private static string? Field(string? s)
    {
        string t = (s ?? "").Trim();
        if (t.Length == 0) return null;
        if (t.Length < 2) return t + " ";
        return t.Length > 128 ? t[..127] + "…" : t;
    }

    private static string? LimitUrl(string? url, int max)
        => !string.IsNullOrEmpty(url) && url.Length <= max ? url : null;

    private static bool SameText(string? a, string? b)
        => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    private void NotifyChanged() => Changed?.Invoke();

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        pushDebounceCts?.Dispose();
        if (musicIpc != null) await musicIpc.DisposeAsync().ConfigureAwait(false);
        if (watchIpc != null) await watchIpc.DisposeAsync().ConfigureAwait(false);
        if (gateway != null) await gateway.DisposeAsync().ConfigureAwait(false);
        pokeSignal.Dispose();
        musicGate.Dispose();
        watchingGate.Dispose();
        configGate.Dispose();
    }
}
