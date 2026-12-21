using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DiscordPresence;

/// <summary>A single timestamped activity log entry for the in-window ring buffer.</summary>
public sealed record LogEntry(DateTime Time, string Message);

/// <summary>discord-presence.log next to the exe; kept short (starts over at 512 KB), plus a 15-entry memory buffer.</summary>
public static class Log
{
    private const int MaxEntries = 15;
    private static readonly object Gate = new();
    private static readonly Queue<LogEntry> Entries = new(MaxEntries);
    private static int version;

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "discord-presence.log");
    public static int Version { get { lock (Gate) return version; } }

    public static void Write(string message)
    {
        var now = DateTime.Now;
        lock (Gate)
        {
            if (Entries.Count >= MaxEntries) Entries.Dequeue();
            Entries.Enqueue(new LogEntry(now, message));
            version++;
            try
            {
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > 512 * 1024) file.Delete();
                File.AppendAllText(FilePath, $"{now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Snapshot of the most recent events, newest first.</summary>
    public static LogEntry[] Recent()
    {
        lock (Gate)
        {
            return Entries.Reverse().ToArray();
        }
    }
}
