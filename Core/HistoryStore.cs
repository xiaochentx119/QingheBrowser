using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Qinghe.Core;

/// <summary>
/// Append-only history. In-memory list is capped, disk is JSON-lines so a visit costs
/// one small append instead of rewriting the whole database.
///
/// v5: a revisit no longer forces a full compaction (v4 marked _needCompaction on every
/// repeat visit, rewriting up to 20k entries every 4 seconds while browsing).
/// </summary>
internal sealed class HistoryStore
{
    private const int MaxEntries = 20000;
    private const int MaxAgeDays = 400;

    private readonly object _gate = new();
    private readonly List<HistoryEntry> _entries = new(MaxEntries);
    private readonly Dictionary<string, HistoryEntry> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _pendingLines = new(64);
    private readonly System.Threading.Timer _flushTimer;
    private bool _dirty;
    private bool _needCompaction;

    public event Action Changed;

    public HistoryStore()
    {
        Load();
        _flushTimer = new System.Threading.Timer(_ => Flush(), null, 4000, 4000);
    }

    public int Count { get { lock (_gate) return _entries.Count; } }

    private static string Key(string url) => UrlHelper.NormalizeForCompare(url);

    public void Record(string url, string title) => Record(url, title, countVisit: true);

    /// <summary>
    /// Records a visit. <paramref name="countVisit"/> is false when the caller only wants
    /// to refresh the stored title (DocumentTitleChanged) — v4 counted the visit in both
    /// NavigationCompleted and DocumentTitleChanged, so every page open added 2.
    /// </summary>
    public void Record(string url, string title, bool countVisit)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (UrlHelper.IsInternal(url)) return;
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
        if (url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return;

        var key = Key(url);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        lock (_gate)
        {
            if (_byKey.TryGetValue(key, out var existing))
            {
                if (countVisit) existing.Visits++;
                if (countVisit) existing.Time = now;
                if (!string.IsNullOrWhiteSpace(title) && title != existing.Title)
                    existing.Title = title.Trim();
                _dirty = true;
                // v5: append the updated entry instead of compacting the whole file.
                _pendingLines.Add(JsonSerializer.Serialize(existing, JsonStore.CompactOptions));
                return;
            }

            var entry = new HistoryEntry
            {
                Url = url,
                Title = string.IsNullOrWhiteSpace(title) ? UrlHelper.Display(url) : title.Trim(),
                Time = now,
                Visits = 1,
            };
            _entries.Add(entry);
            _byKey[key] = entry;
            _pendingLines.Add(JsonSerializer.Serialize(entry, JsonStore.CompactOptions));
            _dirty = true;

            if (_entries.Count > MaxEntries)
            {
                TrimLocked();
                _needCompaction = true;
            }
        }
    }

    /// <summary>Most recent entries, newest first.</summary>
    public List<HistoryEntry> Recent(int limit = 200)
    {
        lock (_gate)
        {
            return _entries
                .OrderByDescending(e => e.Time)
                .Take(Math.Max(1, limit))
                .ToList();
        }
    }

    public List<HistoryEntry> Search(string query, int limit = 400)
    {
        lock (_gate)
        {
            var source = _entries.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(query))
            {
                var q = query.Trim();
                source = source.Where(e =>
                    (e.Title ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    (e.Url ?? "").Contains(q, StringComparison.OrdinalIgnoreCase));
            }
            return source.OrderByDescending(e => e.Time).Take(Math.Max(1, limit)).ToList();
        }
    }

    /// <summary>Ranked URL matches for the address bar dropdown.</summary>
    public List<HistoryEntry> Suggest(string input, int limit = 6)
    {
        if (string.IsNullOrWhiteSpace(input)) return new List<HistoryEntry>();
        var q = Key(input);
        if (q.Length < 2) return new List<HistoryEntry>();

        lock (_gate)
        {
            return _entries
                .Where(e =>
                {
                    var k = Key(e.Url);
                    return k.StartsWith(q, StringComparison.OrdinalIgnoreCase)
                        || k.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || (e.Title ?? "").Contains(input.Trim(), StringComparison.OrdinalIgnoreCase);
                })
                .OrderByDescending(e => Key(e.Url).StartsWith(q, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(e => e.Visits)
                .ThenByDescending(e => e.Time)
                .Take(limit)
                .ToList();
        }
    }

    /// <summary>Hosts ranked by visit count - the automatic part of "frequently used sites".</summary>
    public List<HistoryEntry> TopSites(int limit = 12)
    {
        lock (_gate)
        {
            return _entries
                .Where(e => e.Visits > 0 && e.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                .GroupBy(e => e.Host, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(e => e.Visits).ThenByDescending(e => e.Time).First())
                .OrderByDescending(e => e.Visits)
                .ThenByDescending(e => e.Time)
                .Take(Math.Max(1, limit))
                .ToList();
        }
    }

    public bool Remove(string url)
    {
        var key = Key(url);
        lock (_gate)
        {
            var item = _entries.FirstOrDefault(e => Key(e.Url) == key);
            if (item == null) return false;
            _entries.Remove(item);
            _byKey.Remove(key);
            _needCompaction = true;
            _dirty = true;
        }
        Flush();
        Changed?.Invoke();
        return true;
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            _entries.Clear();
            _byKey.Clear();
            _pendingLines.Clear();
            _needCompaction = false;
            _dirty = false;
        }
        try
        {
            if (File.Exists(AppPaths.HistoryFile)) File.Delete(AppPaths.HistoryFile);
        }
        catch (Exception ex) { Log.Warn("清空历史失败: " + ex.Message); }
        Changed?.Invoke();
    }

    public void ClearSince(DateTime localTime)
    {
        var cutoff = new DateTimeOffset(localTime.ToUniversalTime()).ToUnixTimeSeconds();
        lock (_gate)
        {
            _entries.RemoveAll(e => e.Time >= cutoff);
            RebuildIndexLocked();
            _needCompaction = true;
            _dirty = true;
        }
        Flush();
        Changed?.Invoke();
    }

    public void PurgeOlderThan(int days)
    {
        if (days <= 0) return;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeSeconds();
        lock (_gate)
        {
            int removed = _entries.RemoveAll(e => e.Time < cutoff);
            if (removed > 0)
            {
                RebuildIndexLocked();
                _needCompaction = true;
                _dirty = true;
            }
        }
        Flush();
    }

    private void TrimLocked()
    {
        var ordered = _entries.OrderByDescending(e => e.Time).Take(MaxEntries).ToList();
        _entries.Clear();
        _entries.AddRange(ordered);
        RebuildIndexLocked();
    }

    private void RebuildIndexLocked()
    {
        _byKey.Clear();
        foreach (var e in _entries)
            _byKey[Key(e.Url)] = e;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(AppPaths.HistoryFile)) return;
            var cutoff = DateTimeOffset.UtcNow.AddDays(-MaxAgeDays).ToUnixTimeSeconds();
            using var stream = new FileStream(AppPaths.HistoryFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length < 5) continue;
                HistoryEntry entry;
                try { entry = JsonSerializer.Deserialize<HistoryEntry>(line, JsonStore.CompactOptions); }
                catch { continue; }
                if (entry == null || string.IsNullOrWhiteSpace(entry.Url)) continue;
                if (entry.Time < cutoff) continue;

                var key = Key(entry.Url);
                if (_byKey.TryGetValue(key, out var existing))
                {
                    existing.Visits += entry.Visits;
                    if (entry.Time > existing.Time)
                    {
                        existing.Time = entry.Time;
                        if (!string.IsNullOrWhiteSpace(entry.Title)) existing.Title = entry.Title;
                    }
                    continue;
                }
                _entries.Add(entry);
                _byKey[key] = entry;
            }

            if (_entries.Count > MaxEntries)
            {
                TrimLocked();
                _needCompaction = true;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("读取历史记录失败: " + ex.Message);
        }
    }

    private void Flush()
    {
        List<HistoryEntry> snapshot = null;
        List<string> appends = null;
        bool compaction;
        lock (_gate)
        {
            if (!_dirty) return;
            _dirty = false;
            compaction = _needCompaction;
            _needCompaction = false;
            if (compaction)
            {
                snapshot = _entries.ToList();
                _pendingLines.Clear();
            }
            else if (_pendingLines.Count > 0)
            {
                appends = _pendingLines.ToList();
                _pendingLines.Clear();
            }
        }

        try
        {
            AppPaths.EnsureCreated();
            if (compaction && snapshot != null)
            {
                var sb = new StringBuilder(snapshot.Count * 100);
                foreach (var e in snapshot)
                    sb.AppendLine(JsonSerializer.Serialize(e, JsonStore.CompactOptions));
                var tmp = AppPaths.HistoryFile + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                File.Move(tmp, AppPaths.HistoryFile, true);
            }
            else if (appends != null && appends.Count > 0)
            {
                var sb = new StringBuilder(appends.Count * 100);
                foreach (var line in appends) sb.AppendLine(line);
                File.AppendAllText(AppPaths.HistoryFile, sb.ToString(), new UTF8Encoding(false));
            }
        }
        catch (Exception ex)
        {
            Log.Warn("写入历史记录失败: " + ex.Message);
        }
    }

    public void Shutdown()
    {
        try { _flushTimer.Dispose(); } catch { }
        Flush();
    }
}
