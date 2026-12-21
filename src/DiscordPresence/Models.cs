using System;
using System.Collections.Generic;
using System.Windows.Media.Imaging;

namespace DiscordPresence;

public sealed record TrackInfo(
    string Name,
    string Artist,
    string? Album,
    string? Url,
    string? Cover,
    long DurationMs,
    long? StartedAtMs,
    long EffectiveStartMs,
    BitmapImage? CoverImage = null);

public sealed record VideoInfo(
    string Title,
    string? Channel,
    long? StartMs,
    string? Thumb,
    long? PositionMs,
    long? DurationMs,
    bool Paused,
    string? Device,
    BitmapImage? ThumbImage = null);

public sealed record GameInfo(
    string Name,
    string? Details,
    string? State,
    long StartMs,
    string? Icon,
    BitmapImage? IconImage = null);

public sealed record RawActivity(
    int Type,
    string Name,
    string? ApplicationId,
    string? Details,
    string? State,
    long? TimestampStartMs,
    long? CreatedAtMs,
    string? LargeImage);

public sealed record PresenceSnapshot(
    string Status,
    IReadOnlyList<RawActivity> Activities);

public sealed record DiscordTestResult(
    string BotUsername,
    string MusicAppName,
    string? WatchingAppName);

public enum PillState
{
    Off,
    Connecting,
    Connected,
    Warning,
    Error,
}
