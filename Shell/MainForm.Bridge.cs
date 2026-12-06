using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Qinghe.Browser;
using Qinghe.Core;

namespace Qinghe.Shell;

/// <summary>
/// The bridge between the native shell and the internal HTML pages.
///
/// Protocol (page -> shell, via window.chrome.webview.postMessage):
///   { t: "ready", page: "home" }
///   { t: "search", q: "..." }
///   { t: "nav", url: "...", newTab: false }
///   { t: "set", k: "tabStripColor", v: "#D3E3FD" }
///   { t: "action", a: "clearHistory" }
///   { t: "history.list", q: "", limit: 300 }
/// Shell -> page: { t: "...", d: { ... } }
///
/// v5 security model (this is the single highest-priority fix from the v4 audit):
///   1. TabHost.WebMessageReceived rejects any message whose source is not
///      https://qinghe.local/, so a third-party page or iframe can no longer reach the
///      bridge at all (v4 forwarded everything, which let any website rewrite settings,
///      launch programs through openFolder, or quit the browser).
///   2. <see cref="ApplySetting"/> only accepts an explicit whitelist of keys, validates
///      enums, clamps numbers and sanitises free text — v4 reflected any public property
///      of AppSettings, including the window geometry, and never range-checked anything.
///   3. <see cref="TryOpenPath"/> only shell-opens paths under the app data directory or a
///      download directory, refuses UNC paths and refuses executable extensions — v4
///      handed an arbitrary page-supplied string to ShellExecute.
/// </summary>
internal sealed partial class MainForm
{
    private static readonly JsonSerializerOptions BridgeJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
    };

    private static readonly HashSet<string> RestartRequiredKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "memoryMode", "proxyServer", "extraArgs", "cacheSizeMb", "limitRendererProcesses",
        "enableGpuCompositing", "language",
    };

    // ---- settings whitelist ------------------------------------------------

    /// <summary>
    /// The only keys a page may write. Window geometry is deliberately absent: it is shell
    /// state, and letting a page move/resize the window is not a setting.
    /// </summary>
    private static readonly HashSet<string> AllowedSettingKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        // 搜索
        "searchEngineId", "customEngines", "openSearchInNewTab", "showSearchSuggestions",
        // 启动 / 主页
        "startupMode", "homePage", "restoreSession", "confirmOnCloseMultipleTabs", "firstRunDone",
        // 外观
        "tabStripColor", "showBookmarkBar", "defaultZoomPercent", "colorScheme", "alwaysOnTop", "language",
        // 新标签页
        "greetingName", "newTabBackground", "showQuickLinks", "quickLinks", "quickLinksPerRow",
        // 省内存
        "memorySaver", "suspendDelaySeconds", "discardDelayMinutes", "memoryMode",
        "enableGpuCompositing", "limitRendererProcesses", "suspendWhenMinimized",
        // 隐私 / 数据
        "historyDays", "saveHistory", "savePasswords", "enableAutofill", "enableDevTools",
        "downloadFolder", "askDownloadLocation", "openDownloadFolderOnFinish", "cacheSizeMb",
        // 高级
        "proxyServer", "extraArgs", "enableSmoothScroll",
    };

    private static readonly Dictionary<string, string[]> AllowedValues = new(StringComparer.OrdinalIgnoreCase)
    {
        ["colorScheme"] = new[] { "auto", "light", "dark" },
        ["language"] = new[] { "zh-CN", "en-US" },
        ["memoryMode"] = new[] { "balanced", "frugal", "extreme" },
        ["startupMode"] = new[] { "home", "restore", "blank" },
        ["newTabBackground"] = new[] { "plain", "aurora", "sunrise", "gray", "dark" },
    };

    private static readonly Dictionary<string, (int Min, int Max)> NumericRanges = new(StringComparer.OrdinalIgnoreCase)
    {
        ["defaultZoomPercent"] = (25, 500),
        ["suspendDelaySeconds"] = (3, 3600),
        ["discardDelayMinutes"] = (0, 1440),
        ["historyDays"] = (0, 400),
        ["cacheSizeMb"] = (0, 8192),
        ["quickLinksPerRow"] = (1, 12),
    };

    private static readonly Regex HexColorRx = new(@"^#?[0-9a-fA-F]{6}$", RegexOptions.Compiled);
    private static readonly Regex ProxyRx =
        new(@"^(?:(?:https?|socks5?)://)?[^\s/\\:]+(?::\d{1,5})?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ArgTokenRx = new(@"^--[A-Za-z0-9][A-Za-z0-9\-_.=]*$", RegexOptions.Compiled);

    /// <summary>Never shell-open these, even from inside an allowed directory.</summary>
    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".com", ".scr", ".pif", ".msi", ".msp", ".lnk", ".url", ".scf",
        ".ps1", ".psm1", ".psd1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta",
        ".reg", ".cpl", ".jar", ".appref-ms", ".msc", ".inf",
    };

    // --------------------------------------------------------------- dispatch

    private void OnBridgeMessage(string json, Action<string> reply)
    {
        if (string.IsNullOrWhiteSpace(json)) return;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var type = Str(root, "t") ?? "";

            switch (type)
            {
                case "ready":
                case "state":
                    ReplyState(reply);
                    break;

                case "search":
                {
                    var query = Str(root, "q") ?? "";
                    var engineId = Str(root, "engine");
                    var engine = string.IsNullOrWhiteSpace(engineId)
                        ? SearchEngineCatalog.Resolve(Settings, Settings.SearchEngineId)
                        : SearchEngineCatalog.Resolve(Settings, engineId);
                    if (query.Trim().Length == 0) break;
                    SearchInActiveTabWith(engine, query.Trim());
                    break;
                }

                case "nav":
                {
                    var url = Str(root, "url");
                    if (string.IsNullOrWhiteSpace(url)) break;
                    NavigateInActiveTab(url, Bool(root, "newTab"));
                    break;
                }

                case "set":
                {
                    var key = Str(root, "k");
                    if (string.IsNullOrWhiteSpace(key)) break;
                    if (!root.TryGetProperty("v", out var value)) break;
                    bool ok = ApplySetting(key, value);
                    reply(Msg("saved", new
                    {
                        ok,
                        key,
                        restart = RestartRequiredKeys.Contains(key),
                        settings = Settings,
                    }));
                    break;
                }

                case "action":
                    HandleBridgeAction(Str(root, "a"), root, reply);
                    break;

                case "history.list":
                {
                    var query = Str(root, "q") ?? "";
                    var limit = Math.Clamp(Num(root, "limit", 300), 1, 5000);
                    var entries = query.Trim().Length == 0 ? _history.Recent(limit) : _history.Search(query, limit);
                    reply(Msg("history", new
                    {
                        total = _history.Count,
                        items = entries.Select(e => new
                        {
                            e.Title, e.Url, e.Time, e.Visits,
                            host = e.Host,
                            when = e.LocalTime.ToString("yyyy-MM-dd HH:mm"),
                            day = e.LocalTime.ToString("yyyy-MM-dd"),
                        }).ToList(),
                    }));
                    break;
                }

                case "history.delete":
                {
                    var url = Str(root, "url");
                    var removed = !string.IsNullOrWhiteSpace(url) && _history.Remove(url);
                    reply(Msg("history.deleted", new { removed }));
                    if (_explorerVisible) ReloadExplorer();
                    break;
                }

                case "history.clear":
                    _history.ClearAll();
                    reply(Msg("done", new { ok = true }));
                    if (_explorerVisible) ReloadExplorer();
                    break;

                case "bookmarks.list":
                {
                    var query = Str(root, "q") ?? "";
                    var items = string.IsNullOrWhiteSpace(query) ? _bookmarks.All : _bookmarks.Search(query);
                    reply(Msg("bookmarks", new
                    {
                        total = _bookmarks.Count,
                        items = items.Select(b => new
                        {
                            b.Id, b.Title, b.Url, b.Folder,
                            when = b.Created > 0
                                ? DateTimeOffset.FromUnixTimeSeconds(b.Created).LocalDateTime.ToString("yyyy-MM-dd")
                                : "",
                            host = UrlHelper.HostOf(b.Url),
                        }).ToList(),
                    }));
                    break;
                }

                case "bookmarks.add":
                {
                    var url = Str(root, "url");
                    if (string.IsNullOrWhiteSpace(url)) break;
                    if (!_bookmarks.Contains(url))
                        _bookmarks.Add(Str(root, "title") ?? "", url, Str(root, "folder") ?? "");
                    reply(Msg("done", new { ok = true }));
                    break;
                }

                case "bookmarks.delete":
                {
                    var id = Str(root, "id");
                    reply(Msg("done", new { ok = _bookmarks.Remove(id) }));
                    break;
                }

                case "bookmarks.update":
                {
                    var id = Str(root, "id");
                    var existing = _bookmarks.All.FirstOrDefault(b => b.Id == id);
                    if (existing != null)
                    {
                        existing.Title = Str(root, "title") ?? existing.Title;
                        existing.Url = Str(root, "url") ?? existing.Url;
                        existing.Folder = Str(root, "folder") ?? existing.Folder;
                        _bookmarks.Update(existing);
                    }
                    reply(Msg("done", new { ok = existing != null }));
                    break;
                }

                case "downloads.list":
                {
                    reply(Msg("downloads", new
                    {
                        items = _downloads.All.Select(d => new
                        {
                            d.Id, d.Url, d.FileName, d.Path, d.State, d.Received, d.Total,
                            size = d.DisplaySize,
                            percent = d.Percent,
                            exists = SafeExists(d.Path),
                            when = DateTimeOffset.FromUnixTimeSeconds(d.Started).LocalDateTime.ToString("yyyy-MM-dd HH:mm"),
                        }).ToList(),
                    }));
                    break;
                }

                case "downloads.remove":
                    _downloads.Remove(Str(root, "id"));
                    reply(Msg("done", new { ok = true }));
                    break;

                case "downloads.stop":
                {
                    // v5.6: cancel the live operation behind a record.
                    string id = Str(root, "id");
                    bool ok = _host != null && _host.CancelDownload(id);
                    reply(Msg("done", new { ok, reason = ok ? "" : "该下载已结束" }));
                    break;
                }

                case "downloads.clear":
                    _downloads.ClearFinished();
                    reply(Msg("done", new { ok = true }));
                    break;

                case "memory.query":
                {
                    long bytes = MemoryMeter.TreeBytes();
                    reply(Msg("memory", new
                    {
                        total = bytes,
                        totalText = MemoryMeter.Format(bytes),
                        tabs = _host?.Tabs.Count ?? 0,
                    }));
                    break;
                }

                case "copy":
                {
                    var text = Str(root, "text");
                    try { if (!string.IsNullOrEmpty(text)) Clipboard.SetText(text); } catch { }
                    reply(Msg("done", new { ok = true }));
                    break;
                }

                case "toast":
                    SetTransientStatus(Str(root, "text") ?? "", Math.Clamp(Num(root, "seconds", 4), 1, 30));
                    break;

                case "openFolder":
                    // v5: goes through the same allow-list as every other shell-open.
                    reply(Msg("done", new { ok = TryOpenPath(Str(root, "path")) }));
                    break;

                case "quit":
                    Close();
                    break;

                default:
                    Log.Warn("未知的页面消息: " + type);
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error("处理页面消息失败: " + json, ex);
        }
    }

    private void SearchInActiveTabWith(SearchEngine engine, string query)
    {
        var url = engine.SearchUrl(query);
        if (Settings.OpenSearchInNewTab) _ = NewTabAsync(url);
        else NavigateInActiveTab(url);
    }

    private void ReplyState(Action<string> reply)
    {
        var settings = Settings;
        var engines = SearchEngineCatalog.All(settings)
            .Select(e => new { e.Id, e.Name, e.Url, e.Shortcut, e.Color, e.BuiltIn })
            .ToList();

        long tree = MemoryMeter.TreeBytes();

        reply(Msg("init", new
        {
            app = new
            {
                name = AppInfo.Name,
                englishName = AppInfo.EnglishName,
                version = AppInfo.Version,
                build = AppInfo.Build,
                developer = AppInfo.Developer,
                privateMode = _privateMode,
                portable = AppPaths.IsPortable,
                dataDir = AppPaths.Root,
                webView = _host?.Environment?.RuntimeVersion ?? "",
                os = Environment.OSVersion.VersionString,
                memory = MemoryMeter.Format(tree),
            },
            settings,
            engines,
            // v5: the appearance page renders its swatches from the shell's MD3 palette
            // instead of hard-coding colours that could drift out of sync.
            swatches = Theme.TabStripColors.Select(c => new { hex = c.Hex, name = c.Name }).ToList(),
            quickLinks = (settings.QuickLinks ?? new List<QuickLink>())
                .Where(q => q != null && !string.IsNullOrWhiteSpace(q.Url))
                .OrderBy(q => q.Order)
                .Select(q => new { q.Title, q.Url })
                .ToList(),
            topSites = _history.TopSites(12).Select(h => new { h.Title, h.Url, h.Visits, host = h.Host }).ToList(),
            recent = _history.Recent(10).Select(h => new { h.Title, h.Url, h.Time, host = h.Host }).ToList(),
            bookmarks = _bookmarks.BarItems.Take(14).Select(b => new { b.Title, b.Url }).ToList(),
            bookmarkCount = _bookmarks.Count,
            historyCount = _history.Count,
            downloadCount = _downloads.Count,
            activeDownloads = _downloads.ActiveCount,
            memory = new
            {
                total = tree,
                totalText = MemoryMeter.Format(tree),
                tabs = _host?.Tabs.Count ?? 0,
                managed = MemoryMeter.ManagedBytes,
            },
        }));
    }

    private void HandleBridgeAction(string action, JsonElement root, Action<string> reply)
    {
        switch (action)
        {
            case "clearHistory":
                _history.ClearAll();
                if (_explorerVisible) ReloadExplorer();
                reply(Msg("done", new { ok = true }));
                break;

            case "clearCache":
                _ = ClearCacheAsync(reply);
                break;

            case "clearAll":
                _ = ClearAllDataAsync(reply);
                break;

            case "resetSettings":
                _settings.Reset();
                reply(Msg("reset", new { settings = Settings }));
                break;

            case "exportBookmarks":
            case "importBookmarks":
            case "importBookmarksFromFile":
                if (action == "exportBookmarks") ExportBookmarks(reply);
                else ImportBookmarks(reply);
                break;

            case "openDataFolder":
                reply(Msg("done", new { ok = TryOpenPath(AppPaths.Root) }));
                break;

            case "openDownloadFolder":
                reply(Msg("done", new { ok = TryOpenPath(ResolveDownloadFolder()) }));
                break;

            case "trimMemory":
            {
                long before = MemoryMeter.TreeBytes();
                _host.TrimWorkingSet(force: true);
                MemoryMeter.Invalidate();
                long after = MemoryMeter.TreeBytes();
                reply(Msg("memory", new
                {
                    freed = MemoryMeter.Format(Math.Max(0, before - after)),
                    total = after,
                    totalText = MemoryMeter.Format(after),
                }));
                break;
            }

            case "hibernateOthers":
            {
                int count = 0;
                foreach (var tab in _host.Tabs.ToList())
                {
                    if (ReferenceEquals(tab, ActiveTab) || !tab.HasWebView) continue;
                    if (tab.IsAudio || tab.HasActiveDownload) continue;
                    _ = _host.DiscardAsync(tab);
                    count++;
                }
                reply(Msg("done", new { ok = true, count }));
                break;
            }

            case "newPrivateTab":
                _ = NewTabAsync(Str(root, "url"), false);
                break;

            case "finishWelcome":
                _settings.Update(s => s.FirstRunDone = true, notify: false);
                ApplyTheme();
                NavigateInActiveTab("qinghe://home");
                break;

            case "setHomeCurrentPage":
            {
                var tab = ActiveTab;
                if (tab != null && !string.IsNullOrWhiteSpace(tab.Url) && !UrlHelper.IsInternal(tab.Url))
                {
                    _settings.Update(s => s.HomePage = tab.Url, notify: false);
                    reply(Msg("saved", new
                    {
                        ok = true,
                        key = "homePage",
                        value = tab.Url,
                        settings = Settings,
                    }));
                }
                else
                {
                    reply(Msg("done", new { ok = false, reason = "当前页面不能作为主页" }));
                }
                break;
            }

            case "closeTab":
                CloseActiveTab();
                break;

            case "openSettings":
                NavigateInActiveTab("qinghe://settings");
                break;

            case "openDownloads":
                ShowDownloadsFlyout();
                break;

            case "showShortcuts":
                ShowShortcutHelp();
                break;

            default:
                reply(Msg("done", new { ok = false, reason = "未知操作 " + action }));
                break;
        }
    }

    private async Task ClearCacheAsync(Action<string> reply)
    {
        try
        {
            var tab = ActiveTab;
            if (tab?.Core != null)
                await tab.Core.Profile.ClearBrowsingDataAsync(
                    CoreWebView2BrowsingDataKinds.DiskCache |
                    CoreWebView2BrowsingDataKinds.Cookies);
            reply(Msg("done", new { ok = true }));
        }
        catch (Exception ex)
        {
            Log.Warn("清除缓存失败: " + ex.Message);
            reply(Msg("done", new { ok = false, reason = ex.Message }));
        }
    }

    private async Task ClearAllDataAsync(Action<string> reply)
    {
        try
        {
            var tab = ActiveTab;
            if (tab?.Core != null)
                await tab.Core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllProfile);
            _history.ClearAll();
            reply(Msg("done", new { ok = true }));
        }
        catch (Exception ex)
        {
            reply(Msg("done", new { ok = false, reason = ex.Message }));
        }
    }

    private void ExportBookmarks(Action<string> reply)
    {
        using var dialog = new SaveFileDialog
        {
            Title = "导出收藏夹",
            Filter = "网页书签 (*.html)|*.html",
            FileName = "轻和书签-" + DateTime.Now.ToString("yyyyMMdd") + ".html",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            reply(Msg("done", new { ok = false, cancelled = true }));
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, _bookmarks.ExportHtml(), System.Text.Encoding.UTF8);
            reply(Msg("done", new { ok = true, path = dialog.FileName }));
        }
        catch (Exception ex)
        {
            reply(Msg("done", new { ok = false, reason = ex.Message }));
        }
    }

    private void ImportBookmarks(Action<string> reply)
    {
        using var dialog = new OpenFileDialog
        {
            Title = "导入收藏夹",
            Filter = "网页书签 (*.html;*.htm)|*.html;*.htm|所有文件 (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            reply(Msg("done", new { ok = false, cancelled = true }));
            return;
        }

        try
        {
            var html = File.ReadAllText(dialog.FileName);
            int count = _bookmarks.ImportHtml(html);
            reply(Msg("imported", new { ok = true, count }));
        }
        catch (Exception ex)
        {
            reply(Msg("done", new { ok = false, reason = ex.Message }));
        }
    }

    // ------------------------------------------------------------- helpers

    private static string Msg(string type, object payload) =>
        JsonSerializer.Serialize(new { t = type, d = payload }, BridgeJson);

    private static string Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int Num(JsonElement element, string name, int fallback) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number)
            ? number
            : fallback;

    private static bool Bool(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False) &&
        value.GetBoolean();

    private static bool SafeExists(string path)
    {
        try { return !string.IsNullOrEmpty(path) && File.Exists(path); }
        catch { return false; }
    }

    private static string SafeDirectoryOf(string path)
    {
        try { return string.IsNullOrWhiteSpace(path) ? null : Path.GetDirectoryName(path); }
        catch { return null; }
    }

    /// <summary>The directory that actually holds the downloads (first existing one, else the default).</summary>
    private string ResolveDownloadFolder()
    {
        var folder = _downloads.All
            .Select(d => SafeDirectoryOf(d.Path))
            .FirstOrDefault(d => !string.IsNullOrEmpty(d) && Directory.Exists(d));
        return string.IsNullOrEmpty(folder) ? Settings.EffectiveDownloadFolder : folder;
    }

    private IEnumerable<string> AllowedRoots()
    {
        yield return AppPaths.Root;
        yield return Settings.EffectiveDownloadFolder;
        yield return AppPaths.DefaultDownloadDir;
        foreach (var record in _downloads.All)
        {
            var dir = SafeDirectoryOf(record.Path);
            if (!string.IsNullOrEmpty(dir)) yield return dir;
        }
    }

    private static bool IsUnder(string full, string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        try
        {
            var normalized = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(full, normalized, StringComparison.OrdinalIgnoreCase)) return true;
            return full.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// v5: shell-open a path, but only one we own.
    ///
    /// v4 passed an arbitrary page-supplied string straight to ShellExecute, so a crafted
    /// page could launch any program or reach a UNC share. The bridge source check already
    /// blocks third-party pages; this is the second layer, so even a bug in a built-in page
    /// cannot turn into arbitrary code execution.
    /// </summary>
    private bool TryOpenPath(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;

            var trimmed = path.Trim();
            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                Log.Warn("已拒绝打开 UNC 路径: " + trimmed);
                return false;
            }

            var full = Path.GetFullPath(trimmed);

            bool allowed = false;
            foreach (var root in AllowedRoots())
            {
                if (IsUnder(full, root)) { allowed = true; break; }
            }
            if (!allowed)
            {
                Log.Warn("已拒绝打开白名单之外的路径: " + full);
                return false;
            }

            if (File.Exists(full))
            {
                var ext = Path.GetExtension(full);
                if (BlockedExtensions.Contains(ext))
                {
                    Log.Warn("已拒绝打开可执行文件: " + full);
                    return false;
                }
            }
            else if (!Directory.Exists(full))
            {
                Log.Warn("路径不存在: " + full);
                return false;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = full,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("打开路径失败: " + ex.Message);
            return false;
        }
    }

    // --------------------------------------------------------- apply setting

    /// <summary>
    /// Applies one settings key coming from a page.
    ///
    /// v5: whitelist + enum validation + numeric clamping + text sanitising. v4 used
    /// reflection over every public property of AppSettings with no allow-list and no
    /// range checks, so a page could write the window geometry, set DefaultZoomPercent to
    /// 100000, or point DownloadFolder at a UNC share.
    /// </summary>
    private bool ApplySetting(string key, JsonElement value)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        if (!AllowedSettingKeys.Contains(key)) { Log.Warn("已拒绝写入非白名单设置: " + key); return false; }

        var property = typeof(AppSettings).GetProperty(key,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.IgnoreCase);
        if (property == null || !property.CanWrite) return false;

        object converted;
        try
        {
            converted = ConvertSettingValue(key, property.PropertyType, value);
        }
        catch (Exception ex)
        {
            Log.Warn("设置项转换失败 " + key + ": " + ex.Message);
            return false;
        }
        if (converted == null) return false;

        try
        {
            property.SetValue(Settings, converted);
        }
        catch (Exception ex)
        {
            Log.Warn("设置项写入失败 " + key + ": " + ex.Message);
            return false;
        }

        Log.Info("页面设置 " + key + " = " + converted + " (from " + value.GetRawText() + ")");

        // notify: false — the shell re-themes itself right here, and ApplyWebSettings must
        // not race with the Changed event.
        _settings.Save(notify: false);
        ApplyTheme();
        if (_webViewReady) ApplyWebSettings(Settings);
        return true;
    }

    /// <summary>Returns null when the value is not acceptable for this key.</summary>
    private static object ConvertSettingValue(string key, Type target, JsonElement value)
    {
        var underlying = Nullable.GetUnderlyingType(target) ?? target;

        // ---- enums ---------------------------------------------------------
        if (AllowedValues.TryGetValue(key, out var allowed))
        {
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (text == null) return null;
            var match = allowed.FirstOrDefault(a => string.Equals(a, text, StringComparison.OrdinalIgnoreCase));
            return match;
        }

        // ---- numbers -------------------------------------------------------
        if (NumericRanges.TryGetValue(key, out var range))
        {
            double number;
            if (value.ValueKind == JsonValueKind.Number) number = value.GetDouble();
            else if (value.ValueKind == JsonValueKind.String &&
                     double.TryParse(value.GetString(), out var parsed)) number = parsed;
            else return null;
            if (double.IsNaN(number) || double.IsInfinity(number)) return null;
            return Math.Clamp((int)Math.Round(number), range.Min, range.Max);
        }

        // ---- strings that need sanitising ----------------------------------
        if (underlying == typeof(string))
        {
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            return SanitizeText(key, text);
        }

        // ---- complex types -------------------------------------------------
        if (string.Equals(key, "customEngines", StringComparison.OrdinalIgnoreCase))
            return SanitizeEngines(value);
        if (string.Equals(key, "quickLinks", StringComparison.OrdinalIgnoreCase))
            return SanitizeQuickLinks(value);

        // ---- everything else (booleans) ------------------------------------
        switch (value.ValueKind)
        {
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Null: return underlying.IsValueType ? Activator.CreateInstance(underlying) : null;
            case JsonValueKind.Number:
                if (underlying == typeof(bool)) return value.GetDouble() != 0;
                return Convert.ChangeType(value.GetDouble(), underlying);
            case JsonValueKind.String:
            {
                var text = value.GetString() ?? "";
                if (underlying == typeof(bool))
                    return text.Equals("true", StringComparison.OrdinalIgnoreCase) || text == "1";
                return Convert.ChangeType(text, underlying);
            }
            default:
                return JsonSerializer.Deserialize(value.GetRawText(), underlying, BridgeJson);
        }
    }

    private static string SanitizeText(string key, string text)
    {
        text = text ?? "";

        if (string.Equals(key, "tabStripColor", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0) return "";              // "" = default surface
            if (!HexColorRx.IsMatch(trimmed)) return null;   // reject anything that is not #RRGGBB
            return trimmed.StartsWith("#", StringComparison.Ordinal) ? trimmed : "#" + trimmed;
        }

        if (string.Equals(key, "homePage", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0) return "qinghe://home";
            if (trimmed.Length > 2048) return null;
            bool ok = trimmed.StartsWith("qinghe://", StringComparison.OrdinalIgnoreCase) ||
                      trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                      trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                      trimmed.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
                      trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase);
            return ok ? trimmed : null;
        }

        if (string.Equals(key, "downloadFolder", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0) return "";              // "" = system Downloads
            if (trimmed.Length > 260) return null;
            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal)) return null;   // no UNC
            try { return Path.GetFullPath(trimmed); } catch { return null; }
        }

        if (string.Equals(key, "proxyServer", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0) return "";
            if (trimmed.Length > 200 || !ProxyRx.IsMatch(trimmed)) return null;
            return trimmed;
        }

        if (string.Equals(key, "extraArgs", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0) return "";
            if (trimmed.Length > 500) return null;
            var kept = trimmed
                .Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(token => ArgTokenRx.IsMatch(token))
                .Take(12);
            return string.Join(" ", kept);
        }

        if (string.Equals(key, "searchEngineId", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = text.Trim();
            return trimmed.Length == 0 || trimmed.Length > 64 ? null : trimmed;
        }

        if (string.Equals(key, "greetingName", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = text.Trim();
            return trimmed.Length > 32 ? trimmed.Substring(0, 32) : trimmed;
        }

        // Generic string setting: bound the length and strip control characters.
        if (text.Length > 512) text = text.Substring(0, 512);
        return new string(text.Where(c => !char.IsControl(c) || c == '\t').ToArray());
    }

    private static List<SearchEngine> SanitizeEngines(JsonElement value)
    {
        var list = new List<SearchEngine>();
        if (value.ValueKind != JsonValueKind.Array) return list;

        foreach (var item in value.EnumerateArray().Take(20))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var url = Str(item, "url") ?? "";
            if (string.IsNullOrWhiteSpace(url)) continue;
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
            if (!url.Contains("{q}")) url += "{q}";

            var id = (Str(item, "id") ?? "").Trim();
            if (id.Length == 0 || id.Length > 64) continue;

            list.Add(new SearchEngine
            {
                Id = id,
                Name = Trim(Str(item, "name"), 32) ?? id,
                Url = url.Length > 512 ? null : url,
                Shortcut = Trim(Str(item, "shortcut"), 16) ?? "",
                Color = HexColorRx.IsMatch(Str(item, "color") ?? "") ? Str(item, "color") : "#0B57D0",
                BuiltIn = false,
            });
        }

        return list.Where(e => e.Url != null).ToList();
    }

    private static List<QuickLink> SanitizeQuickLinks(JsonElement value)
    {
        var list = new List<QuickLink>();
        if (value.ValueKind != JsonValueKind.Array) return list;

        int order = 0;
        foreach (var item in value.EnumerateArray().Take(24))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var url = (Str(item, "url") ?? "").Trim();
            if (string.IsNullOrWhiteSpace(url) || url.Length > 2048) continue;
            bool ok = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                      url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                      url.StartsWith("qinghe://", StringComparison.OrdinalIgnoreCase);
            if (!ok) continue;

            list.Add(new QuickLink
            {
                Title = Trim(Str(item, "title"), 32) ?? UrlHelper.Display(url),
                Url = url,
                Order = order++,
            });
        }

        return list;
    }

    private static string Trim(string text, int max)
    {
        if (text == null) return null;
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return null;
        return trimmed.Length <= max ? trimmed : trimmed.Substring(0, max);
    }
}
