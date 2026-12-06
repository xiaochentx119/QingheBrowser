using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Qinghe.Core;

internal sealed class BookmarkStore
{
    private readonly object _gate = new();
    private List<BookmarkItem> _items;

    public event Action Changed;

    public BookmarkStore()
    {
        _items = JsonStore.Load(AppPaths.BookmarksFile, () => new List<BookmarkItem>()) ?? new List<BookmarkItem>();
    }

    public IReadOnlyList<BookmarkItem> All
    {
        get { lock (_gate) return _items.ToList(); }
    }

    public int Count { get { lock (_gate) return _items.Count; } }

    public bool Contains(string url)
    {
        var key = UrlHelper.NormalizeForCompare(url);
        lock (_gate) return _items.Any(b => UrlHelper.NormalizeForCompare(b.Url) == key);
    }

    public BookmarkItem Add(string title, string url, string folder = "")
    {
        var item = new BookmarkItem
        {
            Title = string.IsNullOrWhiteSpace(title) ? UrlHelper.Display(url) : title.Trim(),
            Url = url ?? "",
            Folder = folder ?? "",
        };
        lock (_gate) _items.Insert(0, item);
        Persist();
        return item;
    }

    public void Update(BookmarkItem item)
    {
        if (item == null) return;
        lock (_gate)
        {
            var existing = _items.FirstOrDefault(b => b.Id == item.Id);
            if (existing == null) return;
            existing.Title = item.Title;
            existing.Url = item.Url;
            existing.Folder = item.Folder;
        }
        Persist();
    }

    public bool Remove(string id)
    {
        bool ok;
        lock (_gate) ok = _items.RemoveAll(b => b.Id == id) > 0;
        if (ok) Persist();
        return ok;
    }

    public bool RemoveByUrl(string url)
    {
        var key = UrlHelper.NormalizeForCompare(url);
        bool ok;
        lock (_gate) ok = _items.RemoveAll(b => UrlHelper.NormalizeForCompare(b.Url) == key) > 0;
        if (ok) Persist();
        return ok;
    }

    public void ReplaceAll(IEnumerable<BookmarkItem> items)
    {
        lock (_gate) _items = items?.ToList() ?? new List<BookmarkItem>();
        Persist();
    }

    public List<BookmarkItem> Search(string query)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(query)) return _items.ToList();
            var q = query.Trim();
            return _items.Where(b =>
                (b.Title ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (b.Url ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }
    }

    /// <summary>Bookmark-bar source: items with an empty folder, oldest first.</summary>
    public List<BookmarkItem> BarItems
    {
        get { lock (_gate) return _items.Where(b => string.IsNullOrEmpty(b.Folder)).Reverse().ToList(); }
    }

    private void Persist()
    {
        List<BookmarkItem> snapshot;
        lock (_gate) snapshot = _items.ToList();
        JsonStore.Save(AppPaths.BookmarksFile, snapshot);
        try { Changed?.Invoke(); } catch (Exception ex) { Log.Error("书签变更广播失败", ex); }
    }

    // ---- Netscape bookmark file (Chrome / Edge / IE compatible) -------------

    /// <summary>
    /// v5: folders are written as real Netscape &lt;H3&gt; groups so a round trip keeps
    /// the hierarchy (v4 wrote folders into HTML comments that the importer ignored).
    /// </summary>
    public string ExportHtml()
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE NETSCAPE-Bookmark-file-1>");
        sb.AppendLine("<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">");
        sb.AppendLine("<TITLE>Bookmarks</TITLE>");
        sb.AppendLine("<H1>收藏夹 - 轻和浏览器</H1>");
        sb.AppendLine("<DL><p>");

        var all = All;
        foreach (var b in all.Where(x => string.IsNullOrWhiteSpace(x.Folder)))
            AppendLink(sb, b, "    ");

        foreach (var group in all.Where(x => !string.IsNullOrWhiteSpace(x.Folder)).GroupBy(x => x.Folder))
        {
            sb.AppendLine($"    <DT><H3>{Escape(group.Key)}</H3>");
            sb.AppendLine("    <DL><p>");
            foreach (var b in group) AppendLink(sb, b, "        ");
            sb.AppendLine("    </DL><p>");
        }

        sb.AppendLine("</DL><p>");
        return sb.ToString();
    }

    private static void AppendLink(StringBuilder sb, BookmarkItem b, string indent) =>
        sb.AppendLine($"{indent}<DT><A HREF=\"{Escape(b.Url)}\" ADD_DATE=\"{b.Created}\">{Escape(b.Title)}</A>");

    /// <summary>
    /// v5: walks the Netscape tree so items inside &lt;H3&gt; folders keep their folder,
    /// and flat files (no folders at all) still import as before.
    /// </summary>
    public int ImportHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return 0;

        var existing = new HashSet<string>(All.Select(b => UrlHelper.NormalizeForCompare(b.Url)));
        var list = new List<BookmarkItem>();
        var folderStack = new Stack<string>();
        int added = 0;

        // One pass over the structural tags; H3 opens a folder, </DL> closes one.
        var rx = new Regex(
            "<H3[^>]*>(?<folder>[^<]*)</H3>|<A\\s+[^>]*HREF\\s*=\\s*[\"'](?<url>[^\"']+)[\"'][^>]*>(?<title>[^<]*)</A>|</DL>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        foreach (Match m in rx.Matches(html))
        {
            if (m.Groups["folder"].Success)
            {
                folderStack.Push(System.Net.WebUtility.HtmlDecode(m.Groups["folder"].Value).Trim());
                continue;
            }
            if (m.Value.StartsWith("</DL", StringComparison.OrdinalIgnoreCase))
            {
                if (folderStack.Count > 0) folderStack.Pop();
                continue;
            }

            var url = System.Net.WebUtility.HtmlDecode(m.Groups["url"].Value);
            var title = System.Net.WebUtility.HtmlDecode(m.Groups["title"].Value);
            if (string.IsNullOrWhiteSpace(url)) continue;
            if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("ftp", StringComparison.OrdinalIgnoreCase)) continue;
            if (!existing.Add(UrlHelper.NormalizeForCompare(url))) continue;

            list.Add(new BookmarkItem
            {
                Title = string.IsNullOrWhiteSpace(title) ? UrlHelper.Display(url) : title.Trim(),
                Url = url,
                Folder = folderStack.Count > 0 ? folderStack.Peek() : "",
            });
            added++;
        }

        if (list.Count > 0)
        {
            lock (_gate) _items.AddRange(list);
            Persist();
        }
        return added;
    }

    private static string Escape(string s) =>
        (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
