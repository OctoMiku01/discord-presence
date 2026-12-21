using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace DiscordPresence;

public sealed class SiteException(string message) : Exception(message);

/// <summary>
/// HTTP helpers for mikubeam.de, iTunes/Deezer metadata fallbacks, Discord public app info,
/// and connection tests.
/// </summary>
public static partial class SiteClient
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly ConcurrentDictionary<string, TrackMeta> TrackMetaCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string?> AppIconCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, BitmapImage?> ImageCache = new(StringComparer.Ordinal);
    private static readonly TimeSpan RetryMetaAfter = TimeSpan.FromMinutes(5);

    private sealed record TrackMeta(long DurationMs, string? Cover, DateTimeOffset? RetryAt);

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("discord-presence/2.0");
        return client;
    }

    public static async Task<JsonNode?> GetJsonAsync(string url, string? bearerToken = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(bearerToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var res = await Http.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
            throw new SiteException($"HTTP {(int)res.StatusCode}");
        string body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);
    }

    public static async Task<TrackInfo?> FetchNowPlayingAsync(string siteUrl, string token, CancellationToken ct = default)
    {
        string url = $"{siteUrl.TrimEnd('/')}/api/now-playing";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await Http.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string hint = (int)res.StatusCode == 404 ? " (site.token does not match PRESENCE_TOKEN?)" : "";
            throw new SiteException($"HTTP {(int)res.StatusCode}{hint}");
        }

        string body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var track = JsonNode.Parse(body)?["track"] as JsonObject;
        if (track == null || track["playing"]?.GetValue<bool>() != true) return null;

        string? name = track["name"]?.GetValue<string>();
        string? artist = track["artist"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(artist)) return null;

        string? album = track["album"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(album)) album = null;
        string? trackUrl = track["url"]?.GetValue<string>();
        long duration = TryGetLong(track["duration"]) ?? 0;
        long? startedAt = TryGetLong(track["startedAt"]);

        var meta = await GetTrackMetaAsync(artist, name, duration, siteUrl, token, ct).ConfigureAwait(false);
        long effStart = ComputeStartTime(startedAt);
        var coverImg = await FetchImageAsync(meta.Cover, ct).ConfigureAwait(false);

        return new TrackInfo(
            name,
            artist,
            album,
            trackUrl,
            meta.Cover,
            meta.DurationMs,
            startedAt,
            effStart,
            coverImg);
    }

    private static long ComputeStartTime(long? startedAt)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (startedAt is long t && t <= now + 60_000 && t > now - 6 * 60 * 60 * 1000L)
            return Math.Min(t, now);
        return now;
    }

    private static async Task<TrackMeta> GetTrackMetaAsync(string artist, string name, long reportedDuration, string siteUrl, string token, CancellationToken ct)
    {
        string key = $"{artist}|{name}";
        if (TrackMetaCache.TryGetValue(key, out var cached) && (cached.RetryAt == null || cached.RetryAt > DateTimeOffset.Now))
            return cached;

        var coverTask = FetchSiteCoverAsync(siteUrl, token, artist, name, ct);
        var durationTask = reportedDuration > 0
            ? Task.FromResult(reportedDuration)
            : SearchDurationAsync(artist, name, ct);

        await Task.WhenAll(coverTask, durationTask).ConfigureAwait(false);
        (bool ok, string? siteCover) = await coverTask.ConfigureAwait(false);
        long duration = await durationTask.ConfigureAwait(false);

        string? cover = siteCover;
        if (!ok)
        {
            cover = await ItunesCoverAsync(artist, name, ct).ConfigureAwait(false);
            if (cover != null)
                _ = ReportCoverAsync(siteUrl, token, artist, name, cover);
        }

        DateTimeOffset? retryAt = !ok && cover == null ? DateTimeOffset.Now + RetryMetaAfter : null;
        var meta = new TrackMeta(duration, cover, retryAt);
        if (TrackMetaCache.Count > 500) TrackMetaCache.Clear();
        TrackMetaCache[key] = meta;
        return meta;
    }

    private static async Task<(bool Ok, string? Cover)> FetchSiteCoverAsync(string siteUrl, string token, string artist, string name, CancellationToken ct)
    {
        try
        {
            string query = $"artist={Uri.EscapeDataString(artist)}&track={Uri.EscapeDataString(name)}";
            string url = $"{siteUrl.TrimEnd('/')}/api/cover?{query}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return (false, null);
            var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            string? cover = json?["url"]?.GetValue<string>();
            return (true, !string.IsNullOrEmpty(cover) && cover.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? cover : null);
        }
        catch (Exception)
        {
            return (false, null);
        }
    }

    private static async Task ReportCoverAsync(string siteUrl, string token, string artist, string name, string coverUrl)
    {
        try
        {
            var payload = new JsonObject
            {
                ["artist"] = artist,
                ["track"] = name,
                ["url"] = coverUrl,
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{siteUrl.TrimEnd('/')}/api/cover");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var _ = await Http.SendAsync(req).ConfigureAwait(false);
        }
        catch (Exception) { }
    }

    private static async Task<string?> ItunesCoverAsync(string artist, string name, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            string term = Uri.EscapeDataString($"{artist} {name}");
            var json = await GetJsonAsync($"https://itunes.apple.com/search?term={term}&entity=song&limit=10&country=JP", null, timeoutCts.Token).ConfigureAwait(false);
            if (json?["results"] is JsonArray results)
            {
                foreach (var r in results)
                {
                    if (SameSong(artist, name, r?["artistName"]?.GetValue<string>(), r?["trackName"]?.GetValue<string>()))
                    {
                        string? art = r?["artworkUrl100"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(art))
                            return art.Replace("/100x100bb.", "/512x512bb.", StringComparison.Ordinal);
                    }
                }
            }
        }
        catch (Exception) { }
        return null;
    }

    private static async Task<long> SearchDurationAsync(string artist, string name, CancellationToken ct)
    {
        string term = Uri.EscapeDataString($"{artist} {name}");
        var itunesTask = Task.Run(async () =>
        {
            try
            {
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(TimeSpan.FromSeconds(5));
                var json = await GetJsonAsync($"https://itunes.apple.com/search?term={term}&entity=song&limit=5&country=JP", null, t.Token).ConfigureAwait(false);
                if (json?["results"] is JsonArray results)
                {
                    foreach (var r in results)
                    {
                        if (SameSong(artist, name, r?["artistName"]?.GetValue<string>(), r?["trackName"]?.GetValue<string>()))
                            return TryGetLong(r?["trackTimeMillis"]) ?? 0;
                    }
                }
            }
            catch (Exception) { }
            return 0L;
        }, ct);

        var deezerTask = Task.Run(async () =>
        {
            try
            {
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(TimeSpan.FromSeconds(5));
                var json = await GetJsonAsync($"https://api.deezer.com/search?limit=5&q={term}", null, t.Token).ConfigureAwait(false);
                if (json?["data"] is JsonArray results)
                {
                    foreach (var r in results)
                    {
                        if (SameSong(artist, name, r?["artist"]?["name"]?.GetValue<string>(), r?["title"]?.GetValue<string>()))
                            return (TryGetLong(r?["duration"]) ?? 0) * 1000L;
                    }
                }
            }
            catch (Exception) { }
            return 0L;
        }, ct);

        await Task.WhenAll(itunesTask, deezerTask).ConfigureAwait(false);
        long a = await itunesTask.ConfigureAwait(false);
        return a > 0 ? a : await deezerTask.ConfigureAwait(false);
    }

    public static async Task<VideoInfo?> FetchNowWatchingAsync(string siteUrl, string token, CancellationToken ct = default)
    {
        string url = $"{siteUrl.TrimEnd('/')}/api/watching-now";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await Http.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string hint = (int)res.StatusCode == 404 ? " (site.token does not match PRESENCE_TOKEN, or the website is older)" : "";
            throw new SiteException($"HTTP {(int)res.StatusCode}{hint}");
        }

        string body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var item = JsonNode.Parse(body)?["item"] as JsonObject;
        string? title = item?["title"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(title)) return null;

        string? channel = item?["channel"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(channel)) channel = null;
        long? start = TryGetLong(item?["start"]);
        string? thumb = item?["thumb"]?.GetValue<string>();
        if (string.IsNullOrEmpty(thumb) || !thumb.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            thumb = null;
        long? position = TryGetLong(item?["position"]);
        long? duration = TryGetLong(item?["duration"]);
        if (duration is <= 0) duration = null;
        bool paused = item?["paused"]?.GetValue<bool>() == true;
        string? device = item?["device"]?.GetValue<string>();
        if (device != "pc" && device != "phone") device = null;

        var thumbImg = await FetchImageAsync(thumb, ct).ConfigureAwait(false);
        return new VideoInfo(title, channel, start, thumb, position, duration, paused, device, thumbImg);
    }

    public static async Task PushPresenceAsync(string siteUrl, string token, string status, System.Collections.Generic.IReadOnlyList<GameInfo> games, CancellationToken ct = default)
    {
        var arr = new JsonArray();
        foreach (var g in games)
        {
            arr.Add(new JsonObject
            {
                ["name"] = g.Name,
                ["details"] = g.Details,
                ["state"] = g.State,
                ["start"] = g.StartMs,
                ["icon"] = g.Icon,
            });
        }
        var payload = new JsonObject
        {
            ["status"] = status,
            ["games"] = arr,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{siteUrl.TrimEnd('/')}/api/presence");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await Http.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            string hint = (int)res.StatusCode == 401 ? " (site.token does not match PRESENCE_TOKEN)" : "";
            throw new SiteException($"HTTP {(int)res.StatusCode}{hint}");
        }
    }

    /// <summary>Reports this instance's leader lease heartbeat or release (best-effort).</summary>
    public static async Task ReportLeaderAsync(string siteUrl, string token, string role, bool active, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(siteUrl) || string.IsNullOrWhiteSpace(token)) return;
        var payload = new JsonObject
        {
            ["role"] = role,
            ["active"] = active,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{siteUrl.TrimEnd('/')}/api/discord-leader");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await Http.SendAsync(req, ct).ConfigureAwait(false);
        // Ignore 404/405 silently on older workers without /api/discord-leader.
        if (!res.IsSuccessStatusCode && (int)res.StatusCode is not (404 or 405))
            throw new SiteException($"leader HTTP {(int)res.StatusCode}");
    }

    public static async Task<string?> FetchDiscordAppIconAsync(string appId, CancellationToken ct = default)
    {
        if (AppIconCache.TryGetValue(appId, out string? cached)) return cached;
        try
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(TimeSpan.FromSeconds(5));
            using var res = await Http.GetAsync($"https://discord.com/api/v10/applications/{Uri.EscapeDataString(appId)}/rpc", t.Token).ConfigureAwait(false);
            if (res.IsSuccessStatusCode)
            {
                var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(t.Token).ConfigureAwait(false));
                string? icon = json?["icon"]?.GetValue<string>();
                string? url = !string.IsNullOrEmpty(icon)
                    ? $"https://cdn.discordapp.com/app-icons/{appId}/{icon}.png?size=128"
                    : null;
                AppIconCache[appId] = url;
                return url;
            }
            if ((int)res.StatusCode == 404)
            {
                AppIconCache[appId] = null;
                return null;
            }
        }
        catch (Exception) { }
        return null;
    }

    public static async Task<BitmapImage?> FetchImageAsync(string? url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;
        if (ImageCache.TryGetValue(url, out var cached)) return cached;

        try
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(TimeSpan.FromSeconds(8));
            byte[] bytes = await Http.GetByteArrayAsync(url, t.Token).ConfigureAwait(false);
            if (bytes.Length == 0) return null;

            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            if (ImageCache.Count > 120) ImageCache.Clear();
            ImageCache[url] = bmp;
            return bmp;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Tests the website address and PRESENCE_TOKEN without modifying anything.</summary>
    public static async Task TestWebsiteAsync(string siteUrl, string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new SiteException("Enter the token first");
        string baseUrl = siteUrl.TrimEnd('/');

        // Verify /api/now-playing
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/now-playing"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new SiteException((int)res.StatusCode is 401 or 404
                    ? $"HTTP {(int)res.StatusCode}: token does not match PRESENCE_TOKEN"
                    : $"now-playing HTTP {(int)res.StatusCode}");
            }
        }

        // Verify /api/watching-now
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/watching-now"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new SiteException((int)res.StatusCode is 401 or 404
                    ? $"HTTP {(int)res.StatusCode}: token does not match PRESENCE_TOKEN"
                    : $"watching-now HTTP {(int)res.StatusCode}");
            }
        }
    }

    /// <summary>Tests the Discord bot token (GET /users/@me) and optional RPC client IDs.</summary>
    public static async Task<DiscordTestResult> TestDiscordAsync(string clientId, string watchingClientId, string botToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(botToken))
            throw new SiteException("Enter the bot token first");

        string botName;
        using (var req = new HttpRequestMessage(HttpMethod.Get, "https://discord.com/api/v10/users/@me"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bot", botToken.Trim());
            using var res = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
                throw new SiteException((int)res.StatusCode == 401 ? "Bot token is invalid (HTTP 401)" : $"Bot check HTTP {(int)res.StatusCode}");
            var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            botName = json?["username"]?.GetValue<string>() ?? "ok";
        }

        string musicAppName = string.IsNullOrWhiteSpace(clientId)
            ? "(not set)"
            : await FetchAppNameAsync(clientId.Trim(), ct).ConfigureAwait(false);

        string? watchingAppName = string.IsNullOrWhiteSpace(watchingClientId)
            ? null
            : await FetchAppNameAsync(watchingClientId.Trim(), ct).ConfigureAwait(false);

        return new DiscordTestResult(botName, musicAppName, watchingAppName);
    }

    private static async Task<string> FetchAppNameAsync(string appId, CancellationToken ct)
    {
        try
        {
            using var res = await Http.GetAsync($"https://discord.com/api/v10/applications/{Uri.EscapeDataString(appId)}/rpc", ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return $"not found (HTTP {(int)res.StatusCode})";
            var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return json?["name"]?.GetValue<string>() ?? "ok";
        }
        catch (Exception)
        {
            return "unreachable";
        }
    }

    public static string Reason(Exception ex) => ex switch
    {
        SiteException => ex.Message,
        TaskCanceledException => "Timed out",
        HttpRequestException h => h.Message,
        _ => ex.Message,
    };

    // ---------- Song normalization (matches music.js / covers.js on mikubeam.de) ----------

    [GeneratedRegex(@"[(\[（【].*?[)\]）】]")]
    private static partial Regex BracketRegex();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonWordRegex();

    [GeneratedRegex(@"\s*(?:&|,|、|\/|×|\bx\b|\bfeat\.?|\bft\.?|\bwith\b|\bmit\b)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistSplitRegex();

    [GeneratedRegex(@"remix|\bmix\b|\blive\b|\bver\b|version|\bedit\b|instrumental|acoustic|cover|off ?vocal|karaoke|ライブ|リミックス", RegexOptions.IgnoreCase)]
    private static partial Regex VariantRegex();

    private static string Normalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        string norm = s.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        norm = BracketRegex().Replace(norm, "");
        return NonWordRegex().Replace(norm, "");
    }

    private static bool SameSong(string artist, string name, string? otherArtist, string? otherName)
    {
        string normName = Normalize(name);
        if (normName.Length == 0 || normName != Normalize(otherName)) return false;
        if (VariantRegex().IsMatch(otherName ?? "") && !VariantRegex().IsMatch(name)) return false;
        string theirs = Normalize(otherArtist);
        if (theirs.Length == 0) return false;
        foreach (string part in ArtistSplitRegex().Split(artist))
        {
            string np = Normalize(part);
            if (np.Length > 0 && (theirs.Contains(np, StringComparison.Ordinal) || np.Contains(theirs, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    private static long? TryGetLong(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<long>(out long l)) return l;
        if (v.TryGetValue<double>(out double d) && double.IsFinite(d)) return (long)d;
        return null;
    }
}
