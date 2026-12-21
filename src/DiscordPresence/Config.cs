using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiscordPresence;

public sealed class DiscordSettings
{
    public string ClientId { get; set; } = "";
    public string WatchingClientId { get; set; } = "";
    public string BotToken { get; set; } = "";
    public string UserId { get; set; } = "";

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class SiteSettings
{
    public string Url { get; set; } = "https://mikubeam.de";
    public string Token { get; set; } = "";

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class EnabledSettings
{
    public bool Music { get; set; } = true;
    public bool Watching { get; set; } = true;
    public bool Games { get; set; } = true;
}

/// <summary>
/// config.json next to the exe – 100% compatible with the 0.x Node.js config schema
/// (discord.{clientId,watchingClientId,botToken,userId}, site.{url,token}).
/// Unknown sections (e.g. an old "lastfm" object) are preserved untouched.
/// </summary>
public sealed class Config
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly object SaveGate = new();

    public DiscordSettings Discord { get; set; } = new();
    public SiteSettings Site { get; set; } = new();
    public EnabledSettings Enabled { get; set; } = new();
    public bool Sharing { get; set; } = true;
    public DateTimeOffset? SharingUntil { get; set; }
    public bool SpotifyStepAside { get; set; } = true;
    public bool StartMenuShortcut { get; set; }
    public string? LatestVersion { get; set; }
    public DateTimeOffset? LatestCheckedAt { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    [JsonIgnore]
    public static string Folder => AppContext.BaseDirectory;

    [JsonIgnore]
    public static string FilePath => Path.Combine(Folder, "config.json");

    [JsonIgnore]
    public string SiteUrl => string.IsNullOrWhiteSpace(Site.Url) ? "https://mikubeam.de" : Site.Url.Trim().TrimEnd('/');

    [JsonIgnore]
    public string SiteToken => (Site.Token ?? "").Trim();

    [JsonIgnore]
    public string ClientId => (Discord.ClientId ?? "").Trim();

    [JsonIgnore]
    public string WatchingClientId => (Discord.WatchingClientId ?? "").Trim();

    [JsonIgnore]
    public string BotToken => (Discord.BotToken ?? "").Trim();

    [JsonIgnore]
    public string UserId => (Discord.UserId ?? "").Trim();

    [JsonIgnore]
    public bool IsSnoozed => Sharing && SharingUntil is DateTimeOffset u && u > DateTimeOffset.Now;

    [JsonIgnore]
    public bool ActiveSharing => Sharing && !IsSnoozed;

    [JsonIgnore]
    public bool MusicConfigured => ClientId.Length > 0 && SiteUrl.Length > 0 && SiteToken.Length > 0;

    [JsonIgnore]
    public bool WatchingConfigured => WatchingClientId.Length > 0 && SiteUrl.Length > 0 && SiteToken.Length > 0;

    [JsonIgnore]
    public bool GamesConfigured => BotToken.Length > 0 && UserId.Length > 0 && SiteUrl.Length > 0 && SiteToken.Length > 0;

    public static Config Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                string json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<Config>(json, JsonOptions);
                if (loaded != null)
                {
                    loaded.Discord ??= new DiscordSettings();
                    loaded.Site ??= new SiteSettings();
                    loaded.Enabled ??= new EnabledSettings();
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Could not read config.json: {ex.Message}");
        }
        return new Config();
    }

    public void Save()
    {
        lock (SaveGate)
        {
            try
            {
                string json = JsonSerializer.Serialize(this, JsonOptions);
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Write($"Could not save config.json: {ex.Message}");
            }
        }
    }
}
