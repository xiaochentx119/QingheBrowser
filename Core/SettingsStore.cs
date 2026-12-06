using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Qinghe.Core;

/// <summary>Loads/saves <see cref="AppSettings"/> and notifies the shell about changes.</summary>
internal sealed class SettingsStore
{
    private readonly object _gate = new();
    private AppSettings _current;

    public event Action<AppSettings> Changed;

    public AppSettings Current
    {
        get
        {
            lock (_gate) return _current ??= JsonStore.Load(AppPaths.SettingsFile, () => new AppSettings());
        }
    }

    public SettingsStore()
    {
        _current = JsonStore.Load(AppPaths.SettingsFile, () => new AppSettings());
        if (Current.DefaultZoomPercent < 25 || Current.DefaultZoomPercent > 500)
            Current.DefaultZoomPercent = 100;
    }

    /// <summary>
    /// v5: serialise *inside* the lock. v4 snapshotted the reference under the lock and
    /// serialised it outside, so a concurrent Update could mutate the object mid-write
    /// ("Collection was modified") and the change was silently dropped.
    /// </summary>
    public void Save(bool notify = true)
    {
        string json;
        AppSettings snapshot;
        lock (_gate)
        {
            snapshot = _current;
            try { json = JsonSerializer.Serialize(snapshot, JsonStore.Options); }
            catch (Exception ex) { Log.Error("序列化设置失败", ex); return; }
        }

        JsonStore.Save(AppPaths.SettingsFile, json);
        if (notify) Changed?.Invoke(snapshot);
    }

    /// <summary>Applies a mutation and persists it immediately.</summary>
    public void Update(Action<AppSettings> mutate, bool notify = true)
    {
        lock (_gate) mutate(_current);
        Save(notify);
    }

    public void Reset()
    {
        lock (_gate) _current = new AppSettings();
        Save();
    }
}

/// <summary>Built-in providers plus user-defined ones from settings.</summary>
internal static class SearchEngineCatalog
{
    public static readonly SearchEngine[] BuiltIn =
    {
        new() { Id = "bing",       Name = "必应",     Shortcut = "bing",   Color = "#0F6CBD", Url = "https://www.bing.com/search?q={q}" },
        new() { Id = "baidu",      Name = "百度",     Shortcut = "baidu",  Color = "#2932E1", Url = "https://www.baidu.com/s?ie=utf-8&wd={q}" },
        new() { Id = "google",     Name = "Google",   Shortcut = "g",      Color = "#4285F4", Url = "https://www.google.com/search?q={q}" },
        new() { Id = "sogou",      Name = "搜狗",     Shortcut = "sogou",  Color = "#FD6D00", Url = "https://www.sogou.com/web?query={q}" },
        new() { Id = "so360",      Name = "360",      Shortcut = "so",     Color = "#19B955", Url = "https://www.so.com/s?q={q}" },
        new() { Id = "duckduckgo", Name = "DuckDuckGo", Shortcut = "ddg",  Color = "#DE5833", Url = "https://duckduckgo.com/?q={q}" },
        new() { Id = "zhihu",      Name = "知乎",     Shortcut = "zh",     Color = "#0084FF", Url = "https://www.zhihu.com/search?type=content&q={q}" },
        new() { Id = "bilibili",   Name = "哔哩哔哩", Shortcut = "bili",   Color = "#FB7299", Url = "https://search.bilibili.com/all?keyword={q}" },
    };

    public static IReadOnlyList<SearchEngine> All(AppSettings settings)
    {
        var list = new List<SearchEngine>(BuiltIn);
        if (settings?.CustomEngines != null)
        {
            foreach (var custom in settings.CustomEngines)
            {
                if (custom == null || string.IsNullOrWhiteSpace(custom.Url)) continue;
                if (list.Any(e => string.Equals(e.Id, custom.Id, StringComparison.OrdinalIgnoreCase))) continue;
                if (!custom.Url.Contains("{q}")) custom.Url += "{q}";
                list.Add(custom);
            }
        }
        return list;
    }

    public static SearchEngine Resolve(AppSettings settings, string id)
    {
        var all = All(settings);
        return all.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))
               ?? all[0];
    }

    public static SearchEngine ResolveByShortcut(AppSettings settings, string shortcut)
    {
        if (string.IsNullOrWhiteSpace(shortcut)) return null;
        return All(settings).FirstOrDefault(e =>
            string.Equals(e.Shortcut, shortcut, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.Id, shortcut, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.Name, shortcut, StringComparison.OrdinalIgnoreCase));
    }
}
