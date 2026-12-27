using System.IO;
using System.Security;
using Microsoft.Win32;

namespace StreamRecorder.App.Services;

/// <summary>The "Start with Windows" switch: one value under HKCU\...\Run, present only while the setting is on.</summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "StreamRecorder";

    private static string Command => $"\"{Environment.ProcessPath}\" --minimized";

    /// <summary>
    /// Adds or removes the value. Removes it only when it starts this exe, so another portable copy keeps its entry.
    /// Returns false when the registry refused.
    /// </summary>
    public static bool Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (enabled) key.SetValue(ValueName, Command);
            else if (string.Equals(key.GetValue(ValueName) as string, Command, StringComparison.OrdinalIgnoreCase))
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// App start: with the setting on, rewrites a value that points to another folder (the app was moved).
    /// With it off, removes the value only when it is ours, so a copy in another folder keeps its own entry.
    /// </summary>
    public static void Repair(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            var stored = key?.GetValue(ValueName) as string;
            if (enabled ? stored != Command : stored == Command) Set(enabled);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            // the user will see the toggle do nothing at most; nothing else depends on it
        }
    }
}
