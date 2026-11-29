using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AiStudioProxy.Services;

/// <summary>
/// Autostart registration for the current user. On Windows this is the HKCU Run key;
/// on Linux it is a XDG autostart .desktop file so the flag still means something.
/// On any other platform it reports disabled and declines to enable.
/// </summary>
public static class StartWithWindows
{
    private const string WindowsRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string WindowsValueName = "AiStudioProxy";
    private const string LinuxAutostartFile = "aistudioproxy.desktop";

    public static bool IsSupported =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
        RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

    public static bool IsEnabled()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return IsEnabledWindows();
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                return File.Exists(LinuxAutostartPath());
        }
        catch
        {
            // Treated as "not registered" below.
        }
        return false;
    }

    public static bool Apply(bool enabled)
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return ApplyWindows(enabled);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                return ApplyLinux(enabled);
        }
        catch
        {
            return false;
        }
        return false;
    }

    // ----------------------------------------------------------------- Windows

    // CA1416 is silenced per call site: the Registry API is Windows-only but every entry point
    // here is already guarded by an OSPlatform check in IsEnabled/Apply.
#pragma warning disable CA1416

    private static bool IsEnabledWindows()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(WindowsRunKey, writable: false);
        return key?.GetValue(WindowsValueName) is string value && value.Length > 0;
    }

    private static bool ApplyWindows(bool enabled)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(WindowsRunKey, writable: true);
        if (key is null) return false;

        if (enabled)
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            key.SetValue(WindowsValueName, "\"" + exe + "\" --minimized", Microsoft.Win32.RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(WindowsValueName, throwOnMissingValue: false);
        }

        return true;
    }

#pragma warning restore CA1416

    // ----------------------------------------------------------------- Linux

    private static string LinuxAutostartPath()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "autostart");
        return Path.Combine(dir, LinuxAutostartFile);
    }

    private static bool ApplyLinux(bool enabled)
    {
        var path = LinuxAutostartPath();
        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) return false;
        Directory.CreateDirectory(dir);

        if (!enabled)
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return false;

        const string marker = "X-ZCodeGenerated=true";
        var contents = string.Join("\n",
            "[Desktop Entry]",
            "Type=Application",
            "Name=AI Studio Proxy",
            "Exec=" + QuoteExec(exe) + " --minimized",
            "Terminal=false",
            "X-GNOME-Autostart-enabled=true",
            marker,
            "");

        File.WriteAllText(path, contents);
        return true;
    }

    // The Exec key needs shell-style quoting for paths with spaces; double quotes inside a
    // double-quoted Exec argument are escaped per the desktop entry spec.
    private static string QuoteExec(string exe) =>
        "\"" + exe.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
