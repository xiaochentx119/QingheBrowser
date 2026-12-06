using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Qinghe.Core;

/// <summary>Turns whatever the user typed into something navigable.</summary>
internal static class UrlHelper
{
    private static readonly Regex SchemeRx =
        new(@"^(?<scheme>[a-zA-Z][a-zA-Z0-9+.\-]*):", RegexOptions.Compiled);

    private static readonly Regex HostRx = new(
        @"^(?<host>[\w\-]+(\.[\w\-]+)+)(?::(?<port>\d{1,5}))?(?<path>/[^\s]*)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex IpRx = new(
        @"^(?<host>\d{1,3}(\.\d{1,3}){3})(?::(?<port>\d{1,5}))?(?<path>/[^\s]*)?$",
        RegexOptions.Compiled);

    private static readonly string[] SearchPrefixes = { "?", "？", "搜索:", "搜索：" };

    public static bool IsInternal(string url) =>
        !string.IsNullOrEmpty(url) &&
        url.StartsWith(AppInfo.AppScheme + ":", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the text should be treated as a location rather than a query.</summary>
    public static bool LooksLikeUrl(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        var text = input.Trim();

        if (text.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return true;
        if (IsInternal(text)) return true;
        if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return true;
        if (text.StartsWith("//", StringComparison.Ordinal)) return true;

        var scheme = SchemeRx.Match(text);
        if (scheme.Success)
        {
            var s = scheme.Groups["scheme"].Value.ToLowerInvariant();
            if (s == "http" || s == "https" || s == "ftp" || s == "edge" || s == "view-source" ||
                s == "mailto" || s == "data" || s == "chrome" || s == "about")
                return true;
            // "c:\path\file.html" is a drive letter, not a scheme.
            if (s.Length == 1) return File.Exists(text);
        }

        if (text.Contains(' ') || text.Contains('\t')) return false;
        if (IpRx.IsMatch(text)) return true;
        if (HostRx.IsMatch(text)) return true;
        if (text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Resolves typed text into a final URL, searching when needed.</summary>
    public static string Resolve(string input, SearchEngine engine, out bool wasSearch)
    {
        wasSearch = false;
        if (string.IsNullOrWhiteSpace(input)) return "qinghe://home";
        var text = input.Trim();

        // Force-search prefixes: "?hello" always searches.
        foreach (var prefix in SearchPrefixes)
        {
            if (text.StartsWith(prefix, StringComparison.Ordinal))
            {
                var q = text.Substring(prefix.Length).Trim();
                wasSearch = true;
                return (engine ?? SearchEngineCatalog.BuiltIn[0]).SearchUrl(q);
            }
        }

        // "bing 关键词" style engine shortcut.
        var space = text.IndexOf(' ');
        if (space > 0)
        {
            var head = text.Substring(0, space);
            var match = SearchEngineCatalog.ResolveByShortcut(null, head);
            if (match != null)
            {
                wasSearch = true;
                return match.SearchUrl(text.Substring(space + 1).Trim());
            }
        }

        if (IsInternal(text)) return text;
        if (text.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return text;
        if (text.StartsWith("//", StringComparison.Ordinal))
            return "https:" + text;

        if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return text;

        if (File.Exists(text))
            return new Uri(Path.GetFullPath(text)).AbsoluteUri;

        if (LooksLikeUrl(text))
        {
            var scheme = SchemeRx.Match(text);
            if (scheme.Success && scheme.Groups["scheme"].Value.Length > 1)
                return text;

            // Bare host: prefer http for local/dev hosts, https everywhere else.
            var hostPart = text.Split('/')[0].Split(':')[0];
            bool local = text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                         IpRx.IsMatch(text) ||
                         hostPart.StartsWith("192.168.") ||
                         hostPart.StartsWith("127.") ||
                         hostPart.StartsWith("10.");
            return (local ? "http://" : "https://") + text;
        }

        wasSearch = true;
        return (engine ?? SearchEngineCatalog.BuiltIn[0]).SearchUrl(text);
    }

    public static string Display(string url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        if (IsInternal(url))
        {
            var rest = url.Substring(url.IndexOf(':') + 1).TrimStart('/');
            if (rest.Length == 0) return "轻和主页";
            var name = rest.Split('?')[0].Split('#')[0];
            return name switch
            {
                "home" => "轻和主页",
                "settings" => "轻和设置",
                "history" => "历史记录",
                "bookmarks" => "收藏夹",
                "downloads" => "下载内容",
                "about" => "关于轻和",
                _ => "轻和页面",
            };
        }
        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return url.Substring(8).TrimEnd('/');
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return url.Substring(7).TrimEnd('/');
        return url;
    }

    public static string HostOf(string url)
    {
        try
        {
            if (IsInternal(url)) return "轻和";
            var uri = new Uri(url);
            return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                ? uri.Host.Substring(4)
                : uri.Host;
        }
        catch { return ""; }
    }

    public static string NormalizeForCompare(string url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        var u = url.Trim();
        if (u.EndsWith("/", StringComparison.Ordinal) && u.Length > "https://x/".Length)
            u = u.TrimEnd('/');
        if (u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) u = u.Substring(8);
        else if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) u = u.Substring(7);
        return u.ToLowerInvariant();
    }
}
