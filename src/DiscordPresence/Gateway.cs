using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordPresence;

/// <summary>
/// Discord gateway connection as a bot, only to watch one user's presence (status and activities).
/// Needs the "Presence Intent" and must share a server with that user.
/// </summary>
public sealed class Gateway : IAsyncDisposable
{
    private const string GatewayUrl = "wss://gateway.discord.gg/?v=10&encoding=json";
    private const int Intents = (1 << 0) | (1 << 8); // GUILDS | GUILD_PRESENCES

    private const int OpDispatch = 0;
    private const int OpHeartbeat = 1;
    private const int OpIdentify = 2;
    private const int OpReconnect = 7;
    private const int OpInvalidSession = 9;
    private const int OpHello = 10;
    private const int OpHeartbeatAck = 11;

    private static readonly Dictionary<int, string> FatalCodes = new()
    {
        [4004] = "Bot token is wrong",
        [4010] = "Invalid shard",
        [4011] = "Sharding required",
        [4012] = "Invalid API version",
        [4013] = "Invalid intents",
        [4014] = "Presence Intent is not enabled for the bot (Developer Portal → Bot → Privileged Gateway Intents)",
    };

    private readonly string token;
    private readonly string userId;
    private readonly Func<PresenceSnapshot, Task> onPresence;
    private readonly SemaphoreSlim sendGate = new(1, 1);

    private CancellationTokenSource? loopCts;
    private Task? loopTask;
    private ClientWebSocket? ws;
    private int? seq;
    private bool acked = true;
    private TimeSpan retryDelay = TimeSpan.FromSeconds(5);
    private bool stopped;

    public bool Ready { get; private set; }
    public string? BotUsername { get; private set; }
    public int GuildCount { get; private set; }
    public string? LastError { get; private set; }
    public event Action? StateChanged;

    public Gateway(string token, string userId, Func<PresenceSnapshot, Task> onPresence)
    {
        this.token = token;
        this.userId = userId;
        this.onPresence = onPresence;
    }

    public void Start()
    {
        if (loopTask != null) return;
        stopped = false;
        loopCts = new CancellationTokenSource();
        loopTask = Task.Run(() => RunLoopAsync(loopCts.Token));
    }

    public async Task StopAsync()
    {
        stopped = true;
        Ready = false;
        loopCts?.Cancel();
        await CloseWsAsync(WebSocketCloseStatus.NormalClosure, "stopping").ConfigureAwait(false);
        if (loopTask != null)
        {
            try { await loopTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (Exception) { }
        }
        loopTask = null;
        StateChanged?.Invoke();
    }

    private void SetState(bool ready, string? user, int guilds, string? error)
    {
        bool changed = Ready != ready || BotUsername != user || GuildCount != guilds || LastError != error;
        Ready = ready;
        BotUsername = user;
        GuildCount = guilds;
        LastError = error;
        if (changed) StateChanged?.Invoke();
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !stopped)
        {
            var socket = new ClientWebSocket();
            ws = socket;
            CancellationTokenSource? hbCts = null;
            Task? hbTask = null;
            bool wasReady = false;
            bool fatal = false;

            try
            {
                await socket.ConnectAsync(new Uri(GatewayUrl), ct).ConfigureAwait(false);
                var buffer = new byte[16 * 1024];

                while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    string? raw = await ReceiveTextAsync(socket, buffer, ct).ConfigureAwait(false);
                    if (raw == null) break;

                    JsonObject? msg;
                    try { msg = JsonNode.Parse(raw) as JsonObject; }
                    catch (JsonException) { continue; }
                    if (msg == null) continue;

                    if (msg["s"] is JsonValue sv && sv.TryGetValue<int>(out int sVal))
                        seq = sVal;

                    int op = msg["op"]?.GetValue<int>() ?? -1;
                    switch (op)
                    {
                        case OpHello:
                        {
                            int intervalMs = msg["d"]?["heartbeat_interval"]?.GetValue<int>() ?? 45_000;
                            acked = true;
                            hbCts?.Cancel();
                            hbCts?.Dispose();
                            hbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            hbTask = RunHeartbeatAsync(socket, intervalMs, hbCts.Token);

                            var identify = new JsonObject
                            {
                                ["token"] = token,
                                ["intents"] = Intents,
                                ["properties"] = new JsonObject
                                {
                                    ["os"] = "windows",
                                    ["browser"] = "discord-presence",
                                    ["device"] = "discord-presence",
                                },
                            };
                            await SendAsync(socket, OpIdentify, identify, ct).ConfigureAwait(false);
                            break;
                        }
                        case OpHeartbeat:
                            await SendAsync(socket, OpHeartbeat, seq == null ? null : JsonValue.Create(seq.Value), ct).ConfigureAwait(false);
                            break;
                        case OpHeartbeatAck:
                            acked = true;
                            break;
                        case OpReconnect:
                        case OpInvalidSession:
                            await CloseWsAsync((WebSocketCloseStatus)4000, "reconnect").ConfigureAwait(false);
                            break;
                        case OpDispatch:
                        {
                            string? type = msg["t"]?.GetValue<string>();
                            var data = msg["d"] as JsonObject;
                            if (type != null && data != null)
                                await HandleDispatchAsync(type, data).ConfigureAwait(false);
                            break;
                        }
                    }
                }

                wasReady = Ready;
                int closeCode = (int)(socket.CloseStatus ?? WebSocketCloseStatus.Empty);
                if (!stopped && FatalCodes.TryGetValue(closeCode, out string? fatalReason))
                {
                    Log.Write($"Discord bot: {fatalReason} – giving up (close code {closeCode})");
                    SetState(false, BotUsername, GuildCount, fatalReason);
                    fatal = true;
                }
                else if (!stopped)
                {
                    if (wasReady) retryDelay = TimeSpan.FromSeconds(5);
                    Log.Write($"Discord bot: disconnected ({closeCode}), reconnecting in {(int)retryDelay.TotalSeconds} s");
                    SetState(false, BotUsername, GuildCount, $"Disconnected ({closeCode}), reconnecting…");
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!stopped)
                {
                    if (wasReady || Ready) retryDelay = TimeSpan.FromSeconds(5);
                    Log.Write($"Discord bot: {ex.Message}, reconnecting in {(int)retryDelay.TotalSeconds} s");
                    SetState(false, BotUsername, GuildCount, ex.Message);
                }
            }
            finally
            {
                hbCts?.Cancel();
                if (hbTask != null)
                {
                    try { await hbTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                    catch (Exception) { }
                }
                hbCts?.Dispose();
                if (ws == socket) ws = null;
                socket.Dispose();
                Ready = false;
            }

            if (fatal || stopped || ct.IsCancellationRequested) break;

            try { await Task.Delay(retryDelay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            retryDelay = TimeSpan.FromSeconds(Math.Min(retryDelay.TotalSeconds * 2, 300));
        }
    }

    private async Task RunHeartbeatAsync(ClientWebSocket socket, int intervalMs, CancellationToken ct)
    {
        try
        {
            int jitter = Random.Shared.Next(0, Math.Max(1, intervalMs));
            await Task.Delay(jitter, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                if (!acked)
                {
                    await CloseWsAsync((WebSocketCloseStatus)4000, "heartbeat timeout").ConfigureAwait(false);
                    break;
                }
                acked = false;
                await SendAsync(socket, OpHeartbeat, seq == null ? null : JsonValue.Create(seq.Value), ct).ConfigureAwait(false);
                await Task.Delay(intervalMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    private async Task HandleDispatchAsync(string type, JsonObject d)
    {
        if (type == "READY")
        {
            string user = d["user"]?["username"]?.GetValue<string>() ?? "?";
            int guilds = d["guilds"] is JsonArray arr ? arr.Count : 0;
            Log.Write($"Discord bot: connected as {user}, in {guilds} server(s)");
            string? err = guilds == 0 ? "Bot is in no server – invite it to one you are in" : null;
            if (err != null) Log.Write($"Discord bot: {err}");
            SetState(true, user, guilds, err);
            await onPresence(new PresenceSnapshot("offline", Array.Empty<RawActivity>())).ConfigureAwait(false);
        }
        else if (type == "GUILD_CREATE")
        {
            if (d["presences"] is JsonArray presences)
            {
                foreach (var node in presences)
                {
                    if (node is not JsonObject p) continue;
                    string? id = p["user"]?["id"]?.GetValue<string>();
                    if (id == userId)
                    {
                        await onPresence(ParsePresence(p)).ConfigureAwait(false);
                        break;
                    }
                }
            }
        }
        else if (type == "PRESENCE_UPDATE")
        {
            string? id = d["user"]?["id"]?.GetValue<string>();
            if (id == userId)
                await onPresence(ParsePresence(d)).ConfigureAwait(false);
        }
    }

    private static PresenceSnapshot ParsePresence(JsonObject p)
    {
        string status = p["status"]?.GetValue<string>() ?? "offline";
        var activities = new List<RawActivity>();
        if (p["activities"] is JsonArray arr)
        {
            foreach (var node in arr)
            {
                if (node is not JsonObject a) continue;
                int type = a["type"]?.GetValue<int>() ?? -1;
                string name = a["name"]?.GetValue<string>() ?? "";
                string? appId = a["application_id"]?.GetValue<string>();
                string? details = a["details"]?.GetValue<string>();
                string? state = a["state"]?.GetValue<string>();
                long? tsStart = TryGetLong(a["timestamps"]?["start"]);
                long? createdAt = TryGetLong(a["created_at"]);
                string? largeImg = a["assets"]?["large_image"]?.GetValue<string>();
                activities.Add(new RawActivity(type, name, appId, details, state, tsStart, createdAt, largeImg));
            }
        }
        return new PresenceSnapshot(status, activities);
    }

    private static long? TryGetLong(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<long>(out long l)) return l;
        if (v.TryGetValue<double>(out double d) && double.IsFinite(d)) return (long)d;
        return null;
    }

    private async Task SendAsync(ClientWebSocket socket, int op, JsonNode? d, CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open) return;
        var frame = new JsonObject
        {
            ["op"] = op,
            ["d"] = d,
        };
        byte[] bytes = Encoding.UTF8.GetBytes(frame.ToJsonString());
        await sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            sendGate.Release();
        }
    }

    private static async Task<string?> ReceiveTextAsync(ClientWebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var sb = new StringBuilder();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.Count > 0)
                sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
        }
        while (!result.EndOfMessage);
        return sb.ToString();
    }

    private async Task CloseWsAsync(WebSocketCloseStatus status, string description)
    {
        var s = ws;
        if (s is { State: WebSocketState.Open or WebSocketState.CloseReceived })
        {
            try
            {
                await s.CloseOutputAsync(status, description, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (Exception) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        loopCts?.Dispose();
        sendGate.Dispose();
    }
}
