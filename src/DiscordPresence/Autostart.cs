using System;
using System.IO;
using Microsoft.Win32;

namespace DiscordPresence;

/// <summary>Start with Windows: the usual "Run" entry for the current user, started in the tray.</summary>
public static class Autostart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "discord-presence";

    private static string Command => $"\"{Environment.ProcessPath}\" --tray";

    public static bool Enabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(Key);
                return key?.GetValue(Name) is string value && value.Equals(Command, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key);
            if (value) key.SetValue(Name, Command);
            else key.DeleteValue(Name, false);
            // The Node.js version (0.x) started from a shortcut in the Startup folder via start-hidden.vbs;
            // remove it so the two never race for the single-instance lock.
            string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "discord-presence.lnk");
            if (value && File.Exists(old)) File.Delete(old);
        }
    }

    /// <summary>An entry pointing to an older place of the exe (moved): there, but not this one.</summary>
    public static bool Elsewhere
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(Key);
                return key?.GetValue(Name) is string && !Enabled;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
