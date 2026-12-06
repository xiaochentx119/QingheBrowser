using System;
using System.IO;

namespace Qinghe.Core;

/// <summary>Static product facts shared by every platform shell.</summary>
internal static class AppInfo
{
    public const string Name = "轻和浏览器";
    public const string EnglishName = "Qinghe Browser";
    public const string Version = "5.0.0";
    public const string Build = "2026.12";
    public const string Developer = "xiaochen";
    public const string InternalHost = "qinghe.local";
    public const string AppScheme = "qinghe";
}

/// <summary>
/// Process-wide switches that must never be persisted.
///
/// v4's <c>--sw-compose</c> wrote <c>EnableGpuCompositing = false</c> into settings.json
/// even though the comment said "本次运行", so one diagnostic launch permanently degraded
/// every later run. v5 keeps the flag in memory only.
/// </summary>
internal static class AppRuntime
{
    /// <summary>Set by <c>--sw-compose</c>: force software compositing for this run only.</summary>
    public static bool ForceSoftwareCompositing { get; set; } = true;   // v5.1: default ON, fixes ghost white boxes on some GPU drivers
}

/// <summary>
/// Resolves every on-disk location the browser uses. Nothing here depends on WinForms,
/// so the macOS / mobile shells can reuse the same layout rules with their own roots.
/// </summary>
internal static class AppPaths
{
    public static readonly string ExeDir = AppContext.BaseDirectory;
    public static readonly string Root = ResolveRoot();

    /// <summary>True when a "portable.txt" marker sits next to the executable.</summary>
    public static readonly bool IsPortable =
        File.Exists(Path.Combine(ExeDir, "portable.txt"));

    public static string DataDir => Path.Combine(Root, "data");
    public static string LogDir => Path.Combine(Root, "logs");
    public static string WebDir => Path.Combine(ExeDir, "web");
    public static string ProfileDir => Path.Combine(DataDir, "profile");
    public static string CacheDir => Path.Combine(DataDir, "cache");

    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string BookmarksFile => Path.Combine(DataDir, "bookmarks.json");
    public static string HistoryFile => Path.Combine(DataDir, "history.jsonl");
    public static string SessionFile => Path.Combine(DataDir, "session.json");
    public static string DownloadsFile => Path.Combine(DataDir, "downloads.json");
    public static string LogFile => Path.Combine(LogDir, "app.log");

    /// <summary>Fallback log location used when the normal one is not writable.</summary>
    public static string FallbackLogFile => Path.Combine(ExeDir, "logs", "app.log");

    public static string DefaultDownloadDir
    {
        get
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(profile))
                profile = Environment.GetEnvironmentVariable("USERPROFILE") ?? ExeDir;
            var downloads = Path.Combine(profile, "Downloads");
            return Directory.Exists(downloads) ? downloads : profile;
        }
    }

    private static string ResolveRoot()
    {
        if (File.Exists(Path.Combine(ExeDir, "portable.txt")))
            return Path.Combine(ExeDir, "UserData");

        // %LOCALAPPDATA% can be missing in restricted environments; walk through the
        // documented fallbacks instead of silently landing in the roaming profile.
        var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(local))
            local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile))
                local = Path.Combine(profile, "AppData", "Local");
        }
        if (string.IsNullOrWhiteSpace(local))
            return Path.Combine(ExeDir, "UserData");

        return Path.Combine(local, "QingheBrowser");
    }

    private static bool _created;

    /// <summary>Creates the data directories once per process (v4 called this on every flush).</summary>
    public static void EnsureCreated()
    {
        if (_created) return;
        foreach (var dir in new[] { Root, DataDir, LogDir, WebDir, ProfileDir, CacheDir })
        {
            try { Directory.CreateDirectory(dir); } catch { /* best effort */ }
        }
        _created = true;
    }
}
