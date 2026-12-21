using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordPresence;

/// <summary>Metadata about the latest GitHub release, including the discord-presence.exe download URL if attached.</summary>
public sealed record ReleaseInfo(string Version, string? AssetUrl, string? AssetName);

/// <summary>Looks on GitHub whether there is a newer release, and can download &amp; install the exe update.</summary>
public static class Updates
{
    public const string Releases = "https://github.com/OctoMiku01/discord-presence/releases/latest";
    public const string Source = "https://github.com/OctoMiku01/discord-presence";
    private const string Api = "https://api.github.com/repos/OctoMiku01/discord-presence/releases/latest";
    private const long MinExeBytes = 100 * 1024;
    /// <summary>GitHub is asked at most this often by itself.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6);

    public static string Installed
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? "0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public static async Task<ReleaseInfo> LatestReleaseAsync()
    {
        var release = await SiteClient.GetJsonAsync(Api).ConfigureAwait(false);
        string tag = release?["tag_name"]?.GetValue<string>() ?? throw new InvalidOperationException("No release found");
        string version = tag.TrimStart('v');

        string? assetUrl = null;
        string? assetName = null;
        if (release?["assets"] is JsonArray assets)
        {
            foreach (var node in assets)
            {
                string? name = node?["name"]?.GetValue<string>();
                string? url = node?["browser_download_url"]?.GetValue<string>();
                if (string.Equals(name, "discord-presence.exe", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(url))
                {
                    assetName = name;
                    assetUrl = url;
                    break;
                }
            }
        }
        return new ReleaseInfo(version, assetUrl, assetName);
    }

    public static async Task<bool> DownloadAndInstallAsync(
        string assetUrl,
        bool reopenTray,
        Action<int>? onProgress = null,
        CancellationToken cancel = default)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        string folder = Config.Folder;
        string newPath = Path.Combine(folder, "discord-presence.exe.new");
        string scriptPath = Path.Combine(folder, "discord-presence-update.cmd");

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("discord-presence");
            using var response = await http.GetAsync(assetUrl, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long? total = response.Content.Headers.ContentLength;
            await using (var source = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false))
            await using (var target = new FileStream(newPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int lastPercent = -1;
                int read;
                while ((read = await source.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                    received += read;
                    if (total is > 0 && onProgress != null)
                    {
                        int pct = (int)Math.Clamp(received * 100 / total.Value, 0, 100);
                        if (pct != lastPercent)
                        {
                            lastPercent = pct;
                            onProgress(pct);
                        }
                    }
                }
            }

            var info = new FileInfo(newPath);
            if (!info.Exists || info.Length <= MinExeBytes)
            {
                TryDelete(newPath);
                Log.Write("Update download failed validation (file too small)");
                return false;
            }

            int pid = Environment.ProcessId;
            string launchArgs = reopenTray ? " --tray" : "";
            string escNew = newPath.Replace("%", "%%");
            string escExe = exePath.Replace("%", "%%");
            string script =
                "@echo off\r\n" +
                "setlocal\r\n" +
                $"for /l %%i in (1,1,60) do (\r\n" +
                $"  tasklist /FI \"PID eq {pid}\" 2>NUL | find /I \"{pid}\" >NUL\r\n" +
                "  if errorlevel 1 goto replace\r\n" +
                "  ping -n 2 127.0.0.1 >NUL\r\n" +
                ")\r\n" +
                ":replace\r\n" +
                "for /l %%i in (1,1,20) do (\r\n" +
                $"  move /Y \"{escNew}\" \"{escExe}\" >NUL 2>NUL\r\n" +
                "  if not errorlevel 1 goto launch\r\n" +
                "  ping -n 2 127.0.0.1 >NUL\r\n" +
                ")\r\n" +
                ":launch\r\n" +
                $"if exist \"{escNew}\" del /F /Q \"{escNew}\" >NUL 2>NUL\r\n" +
                $"start \"\" \"{escExe}\"{launchArgs}\r\n" +
                "del /F /Q \"%~f0\" >NUL 2>NUL\r\n";

            File.WriteAllText(scriptPath, script);

            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{scriptPath}\"")
            {
                WorkingDirectory = folder,
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            Log.Write($"Launching updater script for {exePath}");
            return true;
        }
        catch (Exception e)
        {
            Log.Write($"Update download error: {e.Message}");
            TryDelete(newPath);
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static bool Newer(string a, string b)
    {
        static int[] Parts(string s) => Array.ConvertAll(s.Split('.', '-'), p => int.TryParse(new string(p.TakeDigits()), out int n) ? n : 0);
        int[] x = Parts(a), y = Parts(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int p = i < x.Length ? x[i] : 0, q = i < y.Length ? y[i] : 0;
            if (p != q) return p > q;
        }
        return false;
    }

    private static char[] TakeDigits(this string s)
    {
        int n = 0;
        while (n < s.Length && char.IsDigit(s[n])) n++;
        return s[..n].ToCharArray();
    }
}
