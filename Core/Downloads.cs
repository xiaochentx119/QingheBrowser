using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace Qinghe.Core;

internal sealed class DownloadRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Path { get; set; } = "";
    public string State { get; set; } = "running"; // running|paused|completed|cancelled|interrupted
    public long Received { get; set; }
    public long Total { get; set; }
    public long Started { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public long Finished { get; set; }

    public string DisplaySize
    {
        get
        {
            if (Total <= 0) return MemoryMeter.Format(Received);
            return MemoryMeter.Format(Received) + " / " + MemoryMeter.Format(Total);
        }
    }

    public int Percent => Total > 0 ? (int)Math.Clamp(Received * 100 / Total, 0, 100) : 0;
}

/// <summary>
/// v5: progress updates only touch memory. Persisting is throttled to one write per
/// 400ms (v4 rewrote the whole downloads.json on every BytesReceivedChanged, which fires
/// dozens of times per second and made the UI jitter).
/// </summary>
internal sealed class DownloadStore : IDisposable
{
    private const int PersistIntervalMs = 400;

    private readonly object _gate = new();
    private List<DownloadRecord> _items;
    private bool _dirty;
    private readonly System.Threading.Timer _flushTimer;

    public event Action Changed;

    public DownloadStore()
    {
        _items = JsonStore.Load(AppPaths.DownloadsFile, () => new List<DownloadRecord>()) ?? new List<DownloadRecord>();
        // Anything left "running" from a previous run is stale.
        foreach (var item in _items.Where(i => i.State == "running" || i.State == "paused"))
            item.State = "interrupted";

        _flushTimer = new System.Threading.Timer(_ => Flush(), null, PersistIntervalMs, PersistIntervalMs);
    }

    public IReadOnlyList<DownloadRecord> All
    {
        get { lock (_gate) return _items.ToList(); }
    }

    public int ActiveCount
    {
        get { lock (_gate) return _items.Count(i => i.State == "running" || i.State == "paused"); }
    }

    public int Count
    {
        get { lock (_gate) return _items.Count; }
    }

    public DownloadRecord Add(string url, string fileName, string path)
    {
        var record = new DownloadRecord { Url = url, FileName = fileName, Path = path };
        lock (_gate) _items.Insert(0, record);
        Persist();
        return record;
    }

    /// <summary>Progress-only update: memory + throttled flush, no immediate disk write.</summary>
    public void Update(string id, Action<DownloadRecord> mutate)
    {
        lock (_gate)
        {
            var item = _items.FirstOrDefault(i => i.Id == id);
            if (item == null) return;
            mutate(item);
            _dirty = true;
        }
        try { Changed?.Invoke(); } catch { }
    }

    /// <summary>Structural change (state transition, add, remove): persist right away.</summary>
    public void Commit(string id, Action<DownloadRecord> mutate)
    {
        lock (_gate)
        {
            var item = _items.FirstOrDefault(i => i.Id == id);
            if (item == null) return;
            mutate(item);
        }
        Persist();
    }

    public void Remove(string id)
    {
        lock (_gate) _items.RemoveAll(i => i.Id == id);
        Persist();
    }

    public void ClearFinished()
    {
        lock (_gate) _items.RemoveAll(i => i.State != "running" && i.State != "paused");
        Persist();
    }

    private void Persist()
    {
        string json;
        lock (_gate)
        {
            _dirty = false;
            try { json = JsonSerializer.Serialize(_items.Take(200).ToList(), JsonStore.Options); }
            catch (Exception ex) { Log.Error("序列化下载记录失败", ex); return; }
        }
        JsonStore.Save(AppPaths.DownloadsFile, json);
        try { Changed?.Invoke(); } catch { }
    }

    private void Flush()
    {
        lock (_gate) { if (!_dirty) return; }
        try { Persist(); } catch { }
    }

    public void Dispose()
    {
        try { _flushTimer.Dispose(); } catch { }
        try { Flush(); } catch { }
    }
}
