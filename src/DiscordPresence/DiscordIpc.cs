using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordPresence;

/// <summary>
/// Minimal client for the local Discord RPC pipe (\\.\pipe\discord-ipc-N), enough to set and clear
/// Rich Presence activities. Reconnects automatically when Discord is closed or restarted and sends
/// the last activity again once it is back.
/// </summary>
public sealed class DiscordIpc : IAsyncDisposable
{
    private const int OpHandshake = 0;
    private const int OpFrame = 1;
    private const int OpClose = 2;
    private const int OpPing = 3;
    private const int OpPong = 4;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);
    private static readonly string[] NewFields = ["status_display_type", "details_url", "state_url"];

    private readonly string label;
    private readonly string clientId;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject?>> pending = new();
    private CancellationTokenSource? loopCts;
    private Task? loopTask;
    private NamedPipeClientStream? pipe;
    private JsonObject? desiredActivity;
    private bool legacy;
    private bool ready;
    private bool stopped;

    public string ClientId => clientId;
    public bool Connected { get; private set; }
    public string? Username { get; private set; }
    public string? LastError { get; private set; }
    public event Action? StateChanged;

    public DiscordIpc(string label, string clientId)
    {
        this.label = label;
        this.clientId = clientId;
    }

    public void Start()
    {
        if (loopTask != null) return;
        stopped = false;
        loopCts = new CancellationTokenSource();
        loopTask = Task.Run(() => RunLoopAsync(loopCts.Token));
    }

    /// <summary>Sets the activity (null clears it). Remembered and resent after a reconnect.</summary>
    public async Task SetActivityAsync(JsonObject? activity)
    {
        desiredActivity = activity;
        if (ready && pipe is { IsConnected: true })
        {
            await SendActivityAsync(activity).ConfigureAwait(false);
        }
    }

    public async Task StopAsync()
    {
        stopped = true;
        try
        {
            if (ready && pipe is { IsConnected: true })
            {
                await SendActivityAsync(null).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
        catch (Exception) { }

        loopCts?.Cancel();
        CloseCurrentPipe();
        if (loopTask != null)
        {
            try { await loopTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (Exception) { }
        }
        loopTask = null;
        SetState(false, Username, null);
    }

    private void SetState(bool isConnected, string? user, string? error)
    {
        bool changed = Connected != isConnected || Username != user || LastError != error;
        Connected = isConnected;
        Username = user;
        LastError = error;
        if (changed) StateChanged?.Invoke();
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !stopped)
        {
            NamedPipeClientStream? stream = await OpenFirstPipeAsync(ct).ConfigureAwait(false);
            if (stream == null)
            {
                SetState(false, null, "Discord not running");
                try { await Task.Delay(RetryDelay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            pipe = stream;
            ready = false;
            try
            {
                var handshake = new JsonObject { ["v"] = 1, ["client_id"] = clientId };
                await WriteFrameAsync(stream, OpHandshake, handshake, ct).ConfigureAwait(false);
                await ReadLoopAsync(stream, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!stopped)
                    SetState(false, null, ex.Message);
            }
            finally
            {
                bool wasReady = ready;
                ready = false;
                CloseCurrentPipe();
                FailAllPending("connection closed");
                if (wasReady && !stopped)
                {
                    Log.Write($"Discord RPC ({label}): connection closed, retrying");
                    SetState(false, null, "Connection closed, retrying");
                }
            }

            if (!ct.IsCancellationRequested && !stopped)
            {
                try { await Task.Delay(RetryDelay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private static async Task<NamedPipeClientStream?> OpenFirstPipeAsync(CancellationToken ct)
    {
        for (int i = 0; i < 10; i++)
        {
            if (ct.IsCancellationRequested) return null;
            NamedPipeClientStream? client = null;
            try
            {
                client = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(500, ct).ConfigureAwait(false);
                return client;
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                throw;
            }
            catch (Exception)
            {
                client?.Dispose();
            }
        }
        return null;
    }

    private async Task ReadLoopAsync(NamedPipeClientStream stream, CancellationToken ct)
    {
        var header = new byte[8];
        while (!ct.IsCancellationRequested && stream.IsConnected)
        {
            if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false)) break;
            int op = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
            if (length < 0 || length > 8 * 1024 * 1024) break;

            var payload = new byte[length];
            if (length > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false)) break;

            JsonObject? msg;
            try
            {
                msg = JsonNode.Parse(payload) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }
            if (msg == null) continue;

            if (op == OpPing)
            {
                await WriteFrameAsync(stream, OpPong, msg, ct).ConfigureAwait(false);
                continue;
            }

            if (op == OpClose)
            {
                string code = msg["code"]?.ToString() ?? "?";
                string text = msg["message"]?.GetValue<string>() ?? "closed";
                Log.Write($"Discord RPC ({label}): closed by Discord ({code}: {text})");
                SetState(false, null, $"{code}: {text}");
                break;
            }

            string? cmd = msg["cmd"]?.GetValue<string>();
            string? evt = msg["evt"]?.GetValue<string>();
            if (cmd == "DISPATCH" && evt == "READY")
            {
                ready = true;
                string user = msg["data"]?["user"]?["username"]?.GetValue<string>() ?? "?";
                Log.Write($"Discord RPC ({label}): connected as {user}");
                SetState(true, user, null);
                var current = desiredActivity;
                if (current != null)
                {
                    _ = Task.Run(() => SendActivityAsync(current));
                }
                continue;
            }

            string? nonce = msg["nonce"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(nonce) && pending.TryRemove(nonce, out var tcs))
            {
                if (evt == "ERROR")
                {
                    string errMsg = msg["data"]?["message"]?.GetValue<string>() ?? "unknown error";
                    tcs.TrySetException(new InvalidOperationException(errMsg));
                }
                else
                {
                    tcs.TrySetResult(msg["data"] as JsonObject);
                }
            }
        }
    }

    private async Task SendActivityAsync(JsonObject? activity, bool retry = true)
    {
        try
        {
            var payload = activity == null ? null : (legacy ? StripNewFields(activity) : CloneJson(activity));
            var args = new JsonObject
            {
                ["pid"] = Environment.ProcessId,
                ["activity"] = payload,
            };
            await RequestAsync("SET_ACTIVITY", args).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!retry || activity == null)
            {
                Log.Write($"Discord RPC ({label}): could not set activity ({ex.Message})");
                return;
            }
            bool unknownNewField = NewFields.Any(k => ex.Message.Contains($"\"{k}\" is not allowed", StringComparison.OrdinalIgnoreCase));
            if (!legacy && unknownNewField)
            {
                Log.Write($"Discord RPC ({label}): this Discord doesn't know the newer fields, leaving them out ({ex.Message})");
                legacy = true;
                await SendActivityAsync(activity, true).ConfigureAwait(false);
                return;
            }
            Log.Write($"Discord RPC ({label}): activity rejected ({ex.Message}), trying again without links and cover");
            var fallback = new JsonObject();
            foreach (string key in new[] { "type", "status_display_type", "details", "state", "timestamps", "instance" })
            {
                if (activity.TryGetPropertyValue(key, out var node) && node != null)
                    fallback[key] = node.DeepClone();
            }
            await SendActivityAsync(fallback, false).ConfigureAwait(false);
        }
    }

    private async Task<JsonObject?> RequestAsync(string cmd, JsonObject args)
    {
        var stream = pipe;
        if (stream is not { IsConnected: true })
            throw new InvalidOperationException("not connected");

        string nonce = Guid.NewGuid().ToString("D");
        var tcs = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[nonce] = tcs;

        try
        {
            var frame = new JsonObject
            {
                ["cmd"] = cmd,
                ["args"] = args,
                ["nonce"] = nonce,
            };
            await WriteFrameAsync(stream, OpFrame, frame, CancellationToken.None).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            pending.TryRemove(nonce, out _);
            throw new TimeoutException("no answer from Discord");
        }
        catch
        {
            pending.TryRemove(nonce, out _);
            throw;
        }
    }

    private async Task WriteFrameAsync(NamedPipeClientStream stream, int op, JsonObject data, CancellationToken ct)
    {
        byte[] jsonBytes = Encoding.UTF8.GetBytes(data.ToJsonString());
        byte[] packet = new byte[8 + jsonBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, 4), op);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4, 4), jsonBytes.Length);
        Buffer.BlockCopy(jsonBytes, 0, packet, 8, jsonBytes.Length);

        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (stream.IsConnected)
            {
                await stream.WriteAsync(packet, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            writeGate.Release();
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    private static JsonObject StripNewFields(JsonObject src)
    {
        var copy = new JsonObject();
        foreach (var kv in src)
        {
            if (!NewFields.Contains(kv.Key, StringComparer.Ordinal))
                copy[kv.Key] = kv.Value?.DeepClone();
        }
        return copy;
    }

    private static JsonObject CloneJson(JsonObject src) => (JsonObject)src.DeepClone();

    private void FailAllPending(string reason)
    {
        foreach (var key in pending.Keys.ToList())
        {
            if (pending.TryRemove(key, out var tcs))
                tcs.TrySetException(new IOException(reason));
        }
    }

    private void CloseCurrentPipe()
    {
        var p = pipe;
        pipe = null;
        if (p != null)
        {
            try { p.Dispose(); }
            catch (Exception) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        loopCts?.Dispose();
        writeGate.Dispose();
    }
}
