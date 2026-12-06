using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Qinghe.Core;

/// <summary>One search provider. {q} is replaced with the encoded query.</summary>
internal sealed class SearchEngine
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Shortcut { get; set; } = "";
    public string Color { get; set; } = "#2C5FA8";
    public bool BuiltIn { get; set; } = true;

    public string SearchUrl(string query) =>
        Url.Replace("{q}", Uri.EscapeDataString(query ?? string.Empty));
}

internal sealed class QuickLink
{
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public int Order { get; set; }
}

internal sealed class BookmarkItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string Folder { get; set; } = "";
    public long Created { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}

internal sealed class HistoryEntry
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public long Time { get; set; }
    public int Visits { get; set; } = 1;

    [JsonIgnore] public DateTime LocalTime => DateTimeOffset.FromUnixTimeSeconds(Time).LocalDateTime;
    [JsonIgnore] public string Host
    {
        get
        {
            try { return new Uri(Url).Host; } catch { return "本地页面"; }
        }
    }
}

internal sealed class StartupTab
{
    public string Url { get; set; } = "";
    public bool Pinned { get; set; }
}

/// <summary>
/// Every user-facing preference. Serializable to a single portable JSON file so the
/// macOS / mobile shells can read the exact same settings document.
///
/// v5 removed the switches that were declared but never read (compactTabs, enableSpellCheck,
/// ultraLowMemoryHint, themeId/accentColor) and added the ones the v5 guide asks for.
/// </summary>
internal sealed class AppSettings
{
    // ---- 搜索 -------------------------------------------------------------
    public string SearchEngineId { get; set; } = "bing";
    public List<SearchEngine> CustomEngines { get; set; } = new();
    public bool OpenSearchInNewTab { get; set; }
    public bool ShowSearchSuggestions { get; set; } = true;

    // ---- 启动 / 主页 -------------------------------------------------------
    public string StartupMode { get; set; } = "home";        // home | restore | blank
    public string HomePage { get; set; } = "qinghe://home";
    public bool RestoreSession { get; set; } = true;
    public bool ConfirmOnCloseMultipleTabs { get; set; }
    /// <summary>False until the first-run wizard has been completed.</summary>
    public bool FirstRunDone { get; set; }

    // ---- 外观 -------------------------------------------------------------
    /// <summary>v5: MD3 tab-strip tint only. Empty = default surface. See Theme.TabStripColors.</summary>
    public string TabStripColor { get; set; } = "";
    public bool ShowBookmarkBar { get; set; } = true;
    public int DefaultZoomPercent { get; set; } = 100;
    public string ColorScheme { get; set; } = "auto";          // auto | light | dark
    public bool AlwaysOnTop { get; set; }
    /// <summary>zh-CN | en-US. Applies to the shell chrome and the built-in pages.</summary>
    public string Language { get; set; } = "zh-CN";

    // ---- 新标签页个性化 ---------------------------------------------------
    public string GreetingName { get; set; } = "";
    public string NewTabBackground { get; set; } = "plain";   // plain | aurora | sunrise | gray | dark
    public bool ShowQuickLinks { get; set; } = true;
    public List<QuickLink> QuickLinks { get; set; } = new();
    public int QuickLinksPerRow { get; set; } = 6;

    // ---- 省内存核心 -------------------------------------------------------
    public bool MemorySaver { get; set; } = true;
    public int SuspendDelaySeconds { get; set; } = 15;
    public int DiscardDelayMinutes { get; set; } = 20;
    /// <summary>balanced | frugal | extreme. Controls the Chromium switches at startup.</summary>
    public string MemoryMode { get; set; } = "frugal";
    /// <summary>GPU 合成为默认路径；关闭它只是按需降级（软件合成），需要重启。</summary>
    public bool EnableGpuCompositing { get; set; } = true;
    public bool LimitRendererProcesses { get; set; } = true;
    public bool SuspendWhenMinimized { get; set; } = true;

    // ---- 隐私 / 数据 ------------------------------------------------------
    public int HistoryDays { get; set; } = 90;
    public bool SaveHistory { get; set; } = true;
    public bool SavePasswords { get; set; }
    public bool EnableAutofill { get; set; }
    public bool EnableDevTools { get; set; } = true;
    public string DownloadFolder { get; set; } = "";
    public bool AskDownloadLocation { get; set; }
    public bool OpenDownloadFolderOnFinish { get; set; }
    public int CacheSizeMb { get; set; } = 320;      // 0 = unlimited

    // ---- 高级 -------------------------------------------------------------
    public string ProxyServer { get; set; } = "";     // e.g. http://127.0.0.1:7890
    public string ExtraArgs { get; set; } = "";
    public bool EnableSmoothScroll { get; set; } = true;

    // ---- 窗口状态（自动记忆） ---------------------------------------------
    public int WindowX { get; set; } = int.MinValue;
    public int WindowY { get; set; } = int.MinValue;
    public int WindowWidth { get; set; } = 1180;
    public int WindowHeight { get; set; } = 760;
    public bool WindowMaximized { get; set; }

    [JsonIgnore]
    public string EffectiveDownloadFolder =>
        string.IsNullOrWhiteSpace(DownloadFolder) ? AppPaths.DefaultDownloadDir : DownloadFolder;
}

internal sealed class SessionSnapshot
{
    public List<StartupTab> Tabs { get; set; } = new();
    public int ActiveIndex { get; set; }
}
