using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Qinghe.Core;

namespace Qinghe.Browser;

/// <summary>Routing between the qinghe:// scheme and the local HTML files on disk.</summary>
internal static class InternalPages
{
    public const string Home = "qinghe://home";
    public const string Settings = "qinghe://settings";
    public const string History = "qinghe://history";
    public const string Bookmarks = "qinghe://bookmarks";
    public const string Downloads = "qinghe://downloads";
    public const string About = "qinghe://about";
    public const string Error = "qinghe://error";

    private static readonly Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        ["home"] = "home.html",
        ["welcome"] = "welcome.html",
        ["settings"] = "settings.html",
        ["history"] = "history.html",
        ["bookmarks"] = "bookmarks.html",
        ["downloads"] = "downloads.html",
        ["about"] = "about.html",
        ["error"] = "error.html",
    };

    public static bool IsInternal(string url) => UrlHelper.IsInternal(url);

    /// <summary>Splits "qinghe://settings?x=1#memory" into ("settings", "?x=1#memory").</summary>
    public static bool TryParse(string url, out string page, out string query)
    {
        page = null;
        query = "";
        if (!UrlHelper.IsInternal(url)) return false;

        var rest = url.Substring(url.IndexOf("://", StringComparison.Ordinal) + 3);
        if (rest.StartsWith("//", StringComparison.Ordinal)) rest = rest.Substring(2);

        // "#" is meaningful for internal pages (qinghe://settings#memory) so it travels
        // with the query part instead of being treated as part of the page name.
        int q = rest.IndexOfAny(new[] { '?', '#' });
        if (q >= 0)
        {
            query = rest.Substring(q);
            rest = rest.Substring(0, q);
        }
        rest = rest.Trim('/');
        if (rest.Length == 0) rest = "home";
        page = rest.ToLowerInvariant();
        return true;
    }

    /// <summary>Maps a qinghe:// URL to the virtual-host URL served from the web folder.</summary>
    public static string ToVirtualUrl(string url)
    {
        if (!TryParse(url, out var page, out var query)) return url;
        if (!Files.TryGetValue(page, out var file))
        {
            page = "home";
            file = "home.html";
        }
        return "https://" + AppInfo.InternalHost + "/" + file + query;
    }

    /// <summary>Reverse mapping: which internal page is this virtual URL?</summary>
    public static string FromVirtualUrl(string virtualUrl)
    {
        if (string.IsNullOrEmpty(virtualUrl)) return null;
        var prefix = "https://" + AppInfo.InternalHost + "/";
        if (!virtualUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;

        var file = virtualUrl.Substring(prefix.Length);
        int q = file.IndexOfAny(new[] { '?', '#' });
        if (q >= 0) file = file.Substring(0, q);
        var match = Files.FirstOrDefault(kv => string.Equals(kv.Value, file, StringComparison.OrdinalIgnoreCase));
        return match.Key ?? "home";
    }

    /// <summary>True when the URL is served by our own virtual host (the only trusted bridge source).</summary>
    public static bool IsTrustedSource(string url)
    {
        if (string.IsNullOrEmpty(url)) return false;
        var prefix = "https://" + AppInfo.InternalHost + "/";
        return url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static string DisplayName(string page) => page switch
    {
        "home" => "轻和主页",
        "welcome" => "欢迎使用",
        "settings" => "轻和设置",
        "history" => "历史记录",
        "bookmarks" => "收藏夹",
        "downloads" => "下载内容",
        "about" => "关于轻和",
        "error" => "无法访问",
        _ => "轻和页面",
    };

    public static string ErrorUrl(string target, string code, string description)
    {
        return "error.html?code=" + Uri.EscapeDataString(code ?? "") +
               "&status=" + Uri.EscapeDataString(description ?? "") +
               "&url=" + Uri.EscapeDataString(target ?? "");
    }
}

/// <summary>
/// Owns the single WebView2 environment shared by *all* tabs. One environment means one
/// browser process tree for the whole app - the single biggest memory win available:
/// extra windows/tabs reuse the same network, GPU and storage services.
/// </summary>
internal sealed class BrowserEnvironment
{
    private readonly Func<AppSettings> _settings;
    private Task<CoreWebView2Environment> _task;
    private readonly object _gate = new();

    public BrowserEnvironment(Func<AppSettings> settings)
    {
        _settings = settings;
    }

    public string RuntimeVersion { get; private set; } = "未知";

    public Task<CoreWebView2Environment> GetAsync()
    {
        lock (_gate)
        {
            return _task ??= CreateAsync();
        }
    }

    private async Task<CoreWebView2Environment> CreateAsync()
    {
        Directory.CreateDirectory(AppPaths.ProfileDir);
        var settings = _settings();

        if (!Directory.Exists(AppPaths.WebDir))
            Log.Error("内置页面目录缺失: " + AppPaths.WebDir);

        var args = BuildBrowserArguments(settings);
        Log.Info("启动 WebView2, 参数: " + args);

        var options = new CoreWebView2EnvironmentOptions(args)
        {
            Language = string.IsNullOrWhiteSpace(settings.Language) ? "zh-CN" : settings.Language,
        };

        var env = await CoreWebView2Environment.CreateAsync(null, AppPaths.ProfileDir, options).ConfigureAwait(true);
        try { RuntimeVersion = env.BrowserVersionString; } catch { }
        return env;
    }

    /// <summary>
    /// Chromium switches tuned for a tiny footprint. Everything here is optional and
    /// derived from settings so the same code can drive a low-memory preset or a
    /// compatibility preset.
    /// </summary>
    private static string BuildBrowserArguments(AppSettings settings)
    {
        var args = new StringBuilder();
        var disabledFeatures = new List<string>
        {
            // Edge surface area WebView2 would otherwise spin up for an embedded browser.
            "msEdgeSidebarV2", "msEdgeShoppingAssistant", "msEdgeVerifier",
            "EdgeCollections", "msEdgeAutofillServer", "msEdgeReadAloud",
        };

        // Networking / background services a browsing session never needs.
        args.Append("--disable-background-networking ");
        args.Append("--disable-component-update ");
        args.Append("--disable-sync ");
        args.Append("--no-first-run ");
        args.Append("--no-default-browser-check ");
        args.Append("--disable-domain-reliability ");

        // Do not start media on its own (IE-era behaviour, saves CPU + memory).
        args.Append("--autoplay-policy=user-gesture-required ");

        if (settings.CacheSizeMb > 0)
        {
            var bytes = (long)settings.CacheSizeMb * 1024L * 1024L;
            args.Append("--disk-cache-size=").Append(bytes).Append(' ');
        }

        if (settings.LimitRendererProcesses)
        {
            // Share renderer processes between sites instead of one-per-site.
            // Trade-off: weaker site isolation, far lower memory with many tabs.
            args.Append("--renderer-process-limit=4 ");
            args.Append("--process-per-site ");
        }

        // Memory profiles. "frugal" is the default: Chromium's own low-end mode trims
        // caches, drops the back/forward page cache and keeps audio in-process.
        var mode = (settings.MemoryMode ?? "frugal").ToLowerInvariant();
        if (mode == "frugal" || mode == "extreme")
        {
            args.Append("--enable-low-end-device-mode ");
            disabledFeatures.Add("CalculateNativeWinOcclusion");
            disabledFeatures.Add("BackForwardCache");
            disabledFeatures.Add("AudioServiceOutOfProcess");
        }

        if (mode == "extreme")
        {
            // Software rendering: kills the GPU process (~40-70 MB) at some cost in
            // scroll smoothness and video playback. Opt-in, needs an app restart.
            args.Append("--disable-gpu ");
            args.Append("--disable-gpu-compositing ");
            args.Append("--disable-accelerated-2d-canvas ");
        }

        if (!settings.EnableGpuCompositing || AppRuntime.ForceSoftwareCompositing)
        {
            // 按需降级：只关合成器的 GPU 路径（保留 GPU 光栅/WebGL），用于极少数
            // 驱动导致的画面残留。默认不开启，避免牺牲性能。
            // AppRuntime.ForceSoftwareCompositing 来自 --sw-compose，只影响本次运行。
            args.Append("--disable-gpu-compositing ");
            args.Append("--disable-gpu-rasterization ");
            disabledFeatures.Add("CanvasOopRasterization");
        }

        if (!settings.EnableSmoothScroll)
            args.Append("--disable-smooth-scrolling ");

        if (!string.IsNullOrWhiteSpace(settings.ProxyServer))
            args.Append("--proxy-server=").Append(settings.ProxyServer.Trim()).Append(' ');

        if (!string.IsNullOrWhiteSpace(settings.ExtraArgs))
        {
            foreach (var chunk in settings.ExtraArgs.Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (chunk.StartsWith("--", StringComparison.Ordinal)) args.Append(chunk).Append(' ');
            }
        }

        // A single --disable-features switch: repeating the switch would let the last
        // occurrence win and silently drop the earlier feature list.
        args.Append("--disable-features=").Append(string.Join(",", disabledFeatures)).Append(' ');

        return args.ToString().Trim();
    }
}
