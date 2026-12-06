using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Qinghe.Browser;
using Qinghe.Core;

namespace Qinghe.Shell;

internal sealed partial class MainForm
{
    // ------------------------------------------------------------------ menu

    private static ToolStripMenuItem Mi(string text, string shortcut, Action action)
    {
        var item = new ToolStripMenuItem(text);
        if (!string.IsNullOrEmpty(shortcut)) item.ShortcutKeyDisplayString = shortcut;
        item.Click += (_, __) => action();
        return item;
    }

    private static ToolStripMenuItem Check(string text, bool value, Action<bool> toggle)
    {
        var item = new ToolStripMenuItem(text) { CheckOnClick = false, Checked = value };
        item.Click += (_, __) =>
        {
            item.Checked = !item.Checked;
            toggle(item.Checked);
        };
        return item;
    }

    private ContextMenuStrip NewMenu()
    {
        var menu = new ContextMenuStrip
        {
            Renderer = new Md3MenuRenderer(_theme),
            Font = _theme.WithSize(9f),
            ShowImageMargin = false,
        };

        // v5.1: the renderer draws a rounded border, but the popup window itself was a
        // plain rectangle, so the four corners showed the square window edges outside the
        // rounded stroke. Clipping the window to the same rounded path makes the popup
        // genuinely round.
        menu.Opening += (_, __) => ApplyMenuRegion(menu);
        menu.SizeChanged += (_, __) => ApplyMenuRegion(menu);
        return menu;
    }

    private static void ApplyMenuRegion(ToolStrip menu)
    {
        if (menu == null || menu.Width <= 0 || menu.Height <= 0) return;
        try
        {
            using var path = ChromeDraw.RoundedRect(
                new Rectangle(0, 0, menu.Width, menu.Height), Ui.Px(12));
            var old = menu.Region;
            menu.Region = new Region(path);
            old?.Dispose();
        }
        catch { }
    }

    private static string Shorten(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        text = text.Replace("&", "&&");
        return text.Length <= max ? text : text.Substring(0, max - 1) + "…";
    }

    /// <summary>Edge-style "all tabs" dropdown next to the tab strip.</summary>
    private void ShowTabActionsMenu()
    {
        var menu = NewMenu();
        foreach (var tab in _host.Tabs)
        {
            var captured = tab;
            var item = new ToolStripMenuItem(Shorten(tab.Title, 42))
            {
                Checked = ReferenceEquals(tab, _host.Active),
            };
            item.Click += (_, __) => _host.Activate(captured);
            menu.Items.Add(item);
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Mi("新建标签页", "Ctrl+T", () => _ = NewTabAsync(null)));
        if (_host.CanReopenClosed)
            menu.Items.Add(Mi("重新打开关闭的标签页", "Ctrl+Shift+T", ReopenClosedTab));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Mi("设置", "", () => NavigateInActiveTab("qinghe://settings")));
        menu.Show(_chrome.Title, new Point(4, _chrome.Title.Height - 4));
    }

    // -------------------------------------------------------------- toolbar

    private void OnToolbarCommand(string id)
    {
        switch (id)
        {
            case "back": _host.GoBack(ActiveTab); break;
            case "forward": _host.GoForward(ActiveTab); break;
            case "stop": _host.Stop(ActiveTab); break;
            case "refresh":
                // One button, two meanings: stop while loading, reload otherwise.
                if (ActiveTab?.IsLoading == true) _host.Stop(ActiveTab);
                else ReloadActive();
                break;
            case "home": _host.GoHome(ActiveTab); break;
            case "bookmarks": ToggleExplorer(ExplorerBar.BarMode.Bookmarks); break;
            case "history": ToggleExplorer(ExplorerBar.BarMode.History); break;
            case "downloads": ShowDownloadsFlyout(); break;
            case "settings": NavigateInActiveTab("qinghe://settings"); break;
        }
    }

    /// <summary>v5: pop the MD3 download flyout under the toolbar button.</summary>
    private void ShowDownloadsFlyout()
    {
        if (_downloadFlyout == null) return;
        if (_downloadFlyout.IsOpen) { _downloadFlyout.HideFlyout(); return; }
        var anchor = _chrome?.RightTools?.GetItemScreenBounds("downloads") ?? Rectangle.Empty;
        if (anchor.IsEmpty)
        {
            SetTransientStatus("窗口太窄，下载按钮已隐藏；按 Ctrl+J 可打开下载", 4);
            return;
        }
        _downloadFlyout.ShowAt(anchor);
    }

    private void ShowToolbarMenu(Point screenPoint)
    {
        var menu = NewMenu();
        menu.Items.Add(Check("在主页显示收藏夹栏", Settings.ShowBookmarkBar,
            v => SetSetting(s => s.ShowBookmarkBar = v)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Mi("立即释放内存", "", TrimMemory));
        menu.Items.Add(Mi("休眠其他标签页", "", HibernateOtherTabs));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Mi("键盘快捷键", "", ShowShortcutHelp));
        menu.Items.Add(Mi("自定义外观...", "", () => NavigateInActiveTab("qinghe://settings#appearance")));
        menu.Show(screenPoint);
    }

    private void ShowTabStripMenu(Point screenPoint)
    {
        var menu = NewMenu();
        menu.Items.Add(Mi("新建标签页", "Ctrl+T", () => _ = NewTabAsync(null)));
        if (_host.CanReopenClosed)
            menu.Items.Add(Mi("重新打开关闭的标签页", "Ctrl+Shift+T", ReopenClosedTab));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Mi("关闭所有标签页", "", () =>
        {
            _host.CloseAll();
            _ = NewTabAsync(null);
        }));
        menu.Show(screenPoint);
    }

    private void ShowTabContextMenu(BrowserTab tab, Point screenPoint)
    {
        var menu = NewMenu();
        menu.Items.Add(Mi("关闭", "", () => _host.Close(tab)));
        menu.Items.Add(Mi("关闭其他标签页", "", () =>
        {
            foreach (var other in _host.Tabs.Where(t => !ReferenceEquals(t, tab)).ToList())
                _host.Close(other);
            _host.Activate(tab);
        }));
        menu.Items.Add(Mi("关闭右侧标签页", "", () =>
        {
            var index = _host.Tabs.ToList().IndexOf(tab);
            foreach (var other in _host.Tabs.Skip(index + 1).ToList()) _host.Close(other);
        }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Mi("刷新", "", () => _host.Reload(tab)));
        menu.Items.Add(Mi("复制标签页地址", "", () =>
        {
            try { Clipboard.SetText(tab.DisplayUrl); } catch { }
            SetTransientStatus("已复制地址");
        }));
        menu.Items.Add(Mi(tab.IsPinned ? "取消固定" : "固定标签页", "", () =>
        {
            tab.IsPinned = !tab.IsPinned;
            SyncTabStrip();
        }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Mi("休眠此标签页", "", () => _ = _host.DiscardAsync(tab)));
        menu.Show(screenPoint);
    }

    // ----------------------------------------------------------- navigation

    private async Task<BrowserTab> NewTabAsync(string input, bool background = false)
    {
        return await _host.OpenAsync(input ?? "", activate: !background, privateMode: _privateMode);
    }

    private void NavigateInActiveTab(string text, bool newTab = false)
    {
        _downloadFlyout?.HideFlyout();   // navigating closes the flyout
        if (string.IsNullOrWhiteSpace(text)) return;
        if (newTab)
        {
            _ = NewTabAsync(text);
            return;
        }
        var tab = ActiveTab;
        if (tab == null)
        {
            _ = NewTabAsync(text);
            return;
        }
        _chrome.Address.HidePopup();
        _ = _host.NavigateAsync(tab, text);
        _webContainer.Focus();
    }

    private void SearchInActiveTab(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return;
        var engine = SearchEngineCatalog.Resolve(Settings, Settings.SearchEngineId);
        var url = engine.SearchUrl(query);
        if (Settings.OpenSearchInNewTab) _ = NewTabAsync(url);
        else NavigateInActiveTab(url);
    }

    private void CloseActiveTab()
    {
        var tab = ActiveTab;
        if (tab == null) return;
        if (_host.Tabs.Count <= 1)
        {
            Close();
            return;
        }
        _host.Close(tab);
    }

    private void ReopenClosedTab()
    {
        var url = _host.TakeReopenUrl();
        if (url != null) _ = NewTabAsync(url);
        else SetTransientStatus("没有可重新打开的标签页");
    }

    /// <summary>
    /// v5: a real cache-bypass refresh.
    ///
    /// v4 implemented "强制刷新" by navigating to <c>url + "?_qhr=" + TickCount</c>, which
    /// rewrote the address the user saw, broke any site that echoes its query string, and
    /// could leak a unique token into server logs. v5 drops the disk cache for the profile
    /// and then does an ordinary reload, so the URL is never touched.
    /// </summary>
    private async void ReloadActive(bool ignoreCache = false)
    {
        var tab = ActiveTab;
        if (tab == null) return;

        if (ignoreCache && tab.HasWebView)
        {
            try
            {
                await tab.Core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache);
            }
            catch (Exception ex) { Log.Warn("强制刷新清理缓存失败: " + ex.Message); }
        }

        _host.Reload(tab);
    }

    private void OpenNewWindow()
    {
        try { System.Diagnostics.Process.Start(Application.ExecutablePath); } catch { }
    }

    private void OpenPrivateWindow()
    {
        try { System.Diagnostics.Process.Start(Application.ExecutablePath, "--inprivate"); } catch { }
    }

    private void OpenLocalFile()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "打开",
            Filter = "网页文件 (*.html;*.htm;*.mht;*.pdf;*.svg;*.txt;*.xml)|*.html;*.htm;*.mht;*.pdf;*.svg;*.txt;*.xml|所有文件 (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            NavigateInActiveTab(dialog.FileName);
    }

    private void PrintPage()
    {
        var tab = ActiveTab;
        if (tab?.Core == null) return;
        try { tab.Core.ShowPrintUI(CoreWebView2PrintDialogKind.Browser); }
        catch (Exception ex) { Log.Warn("打印失败: " + ex.Message); }
    }

    private void SavePageAs()
    {
        var tab = ActiveTab;
        if (tab?.Core == null) return;
        try
        {
            _ = tab.Core.ShowSaveAsUIAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("另存为失败: " + ex.Message);
            SetTransientStatus("当前内核不支持另存为，请使用下载功能");
        }
    }

    private async void ViewSource()
    {
        var tab = ActiveTab;
        if (tab?.Core == null) return;
        try
        {
            var json = await tab.Core.ExecuteScriptAsync("document.documentElement.outerHTML");
            var html = JsonSerializer.Deserialize<string>(json ?? "\"\"") ?? "";
            var path = Path.Combine(Path.GetTempPath(), "qinghe-source-" + DateTime.Now.Ticks + ".html");
            File.WriteAllText(path, html);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) { Log.Warn("查看源代码失败: " + ex.Message); }
    }

    private void OpenDevTools()
    {
        var tab = ActiveTab;
        if (tab?.Core == null) return;
        if (!Settings.EnableDevTools)
        {
            SetTransientStatus("开发者工具已在设置中关闭");
            return;
        }
        try { tab.Core.OpenDevToolsWindow(); }
        catch (Exception ex) { Log.Warn("开发者工具失败: " + ex.Message); }
    }

    private async void CopySelection()
    {
        var tab = ActiveTab;
        if (tab?.Core == null) { CopyUrl(); return; }
        try { await tab.Core.ExecuteScriptAsync("document.execCommand('copy')"); }
        catch { }
    }

    private async void SelectAll()
    {
        var tab = ActiveTab;
        if (tab?.Core == null) return;
        try { await tab.Core.ExecuteScriptAsync("document.execCommand('selectAll')"); }
        catch { }
    }

    private void PasteAndGo()
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            var text = Clipboard.GetText().Trim();
            if (text.Length == 0) return;
            NavigateInActiveTab(text);
        }
        catch { }
    }

    private void CopyUrl()
    {
        var tab = ActiveTab;
        if (tab == null) return;
        try
        {
            Clipboard.SetText(tab.DisplayUrl);
            SetTransientStatus("已复制地址");
        }
        catch { }
    }

    // ---------------------------------------------------------------- zoom

    private void SetZoom(double factor)
    {
        var tab = ActiveTab;
        if (tab == null) return;
        _host.SetZoom(tab, factor);
        SetTransientStatus("缩放 " + Math.Round(tab.Zoom * 100) + "%", 2);
    }

    private void ZoomBy(int direction)
    {
        var tab = ActiveTab;
        if (tab == null) return;
        double current = tab.Zoom <= 0 ? 1.0 : tab.Zoom;
        double next = direction > 0 ? current * 1.1 : current / 1.1;
        next = Math.Round(next * 20) / 20;   // snap to 5% steps
        SetZoom(Math.Clamp(next, 0.25, 5.0));
    }

    // ---------------------------------------------------------------- find

    private void ShowFindBar()
    {
        _findBar.Height = Ui.Grid(FindBarHeight);
        _findBar.Activate("");
    }

    private void HideFindBar()
    {
        _findBar.Visible = false;
        _webContainer.Focus();
    }

    private async void DoFind(string text, bool backwards)
    {
        var tab = ActiveTab;
        if (tab?.Core == null || string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var literal = JsonSerializer.Serialize(text);
            var script = "window.find(" + literal + ", false, " + (backwards ? "true" : "false") +
                         ", true, false, false, false)";
            var result = await tab.Core.ExecuteScriptAsync(script);
            _findBar.CountText = result == "true" ? "找到：" + text : "找不到：" + text;
            _findBar.Invalidate();
        }
        catch (Exception ex) { Log.Warn("查找失败: " + ex.Message); }
    }

    // -------------------------------------------------------------- memory

    private void TrimMemory()
    {
        long before = MemoryMeter.TreeBytes();
        _host.TrimWorkingSet(force: true);
        MemoryMeter.Invalidate();
        long after = MemoryMeter.TreeBytes();
        SetTransientStatus($"已释放内存 {MemoryMeter.Format(Math.Max(0, before - after))}，当前 {MemoryMeter.Format(after)}", 5);
    }

    private void HibernateOtherTabs()
    {
        int count = 0;
        foreach (var tab in _host.Tabs.ToList())
        {
            if (ReferenceEquals(tab, ActiveTab) || !tab.HasWebView) continue;
            if (tab.IsAudio || tab.HasActiveDownload) continue;   // v5: never kill audio or a download
            _ = _host.DiscardAsync(tab);
            count++;
        }
        SetTransientStatus(count > 0 ? $"已休眠 {count} 个标签页" : "没有可休眠的标签页", 4);
    }

    // -------------------------------------------------------------- sidebar

    private void ToggleExplorer(ExplorerBar.BarMode mode)
    {
        if (_explorerVisible && _explorer.Mode == mode) SetExplorerVisible(false);
        else ShowExplorer(mode);
        SyncTabStrip();
    }

    private void ShowSideItemMenu(string url, Point screenPoint)
    {
        var menu = NewMenu();
        menu.Items.Add(Mi("打开", "", () => NavigateInActiveTab(url)));
        menu.Items.Add(Mi("在新标签页中打开", "", () => NavigateInActiveTab(url, true)));
        menu.Items.Add(Mi("复制地址", "", () =>
        {
            try { Clipboard.SetText(url); } catch { }
        }));
        menu.Items.Add(new ToolStripSeparator());
        if (_explorer.Mode == ExplorerBar.BarMode.Bookmarks)
        {
            menu.Items.Add(Mi("删除收藏", "", () =>
            {
                _bookmarks.RemoveByUrl(url);
                ReloadExplorer();
            }));
        }
        else
        {
            menu.Items.Add(Mi("从历史记录中删除", "", () =>
            {
                _history.Remove(url);
                ReloadExplorer();
            }));
        }
        menu.Show(screenPoint);
    }

    /// <summary>Right-click on the empty part of the side panel.</summary>
    private void ShowExplorerEmptyMenu(Point screenPoint)
    {
        var menu = NewMenu();
        menu.Items.Add(Mi("添加当前页到收藏夹", "Ctrl+D", BookmarkCurrentPage));
        menu.Items.Add(Mi("整理收藏夹...", "", () => NavigateInActiveTab("qinghe://bookmarks")));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Mi("关闭侧栏", "", () => SetExplorerVisible(false)));
        menu.Show(screenPoint);
    }

    private void ShowBookmarkBarMenu(Point screenPoint)
    {
        var menu = NewMenu();
        menu.Items.Add(Mi("添加当前页到收藏夹", "Ctrl+D", BookmarkCurrentPage));
        menu.Items.Add(Mi("整理收藏夹...", "", () => NavigateInActiveTab("qinghe://bookmarks")));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Mi("隐藏收藏夹栏", "", () => SetSetting(s => s.ShowBookmarkBar = false)));
        menu.Show(screenPoint);
    }

    private void BookmarkCurrentPage()
    {
        var tab = ActiveTab;
        if (tab == null || string.IsNullOrWhiteSpace(tab.DisplayUrl)) return;

        if (_bookmarks.Contains(tab.Url))
        {
            _bookmarks.RemoveByUrl(tab.Url);
            SetTransientStatus("已从收藏夹移除");
            return;
        }

        var title = string.IsNullOrWhiteSpace(tab.Title) ? UrlHelper.Display(tab.Url) : tab.Title;
        _bookmarks.Add(title, tab.Url);
        SetTransientStatus("已添加到收藏夹：" + title);
    }

    // -------------------------------------------------------- shell commands

    private void SetSetting(Action<AppSettings> mutate)
    {
        // SettingsStore.Update raises Changed, which re-themes the shell on the UI thread.
        _settings.Update(mutate);
    }

    private void OpenDataFolder() => TryOpenPath(AppPaths.Root);

    private void ShowShortcutHelp()
    {
        const string help =
            "轻和浏览器 快捷键\r\n\r\n" +
            "Ctrl+T / Ctrl+W       新建 / 关闭标签页\r\n" +
            "Ctrl+Shift+T          重新打开关闭的标签页\r\n" +
            "Ctrl+Tab              切换标签页\r\n" +
            "Ctrl+1..8             跳到第 N 个标签页，Ctrl+9 到最后一个\r\n" +
            "Ctrl+L / Alt+D / F6   选中地址栏\r\n" +
            "Ctrl+E                定位搜索框\r\n" +
            "Ctrl+F                页内查找\r\n" +
            "Ctrl+D                收藏当前页\r\n" +
            "Ctrl+H / Ctrl+J       历史记录 / 下载\r\n" +
            "Ctrl+I                收藏夹侧栏\r\n" +
            "F5 / Ctrl+F5          刷新 / 强制刷新\r\n" +
            "Esc                   停止加载\r\n" +
            "Ctrl+加号/减号/0      放大 / 缩小 / 重置\r\n" +
            "F11                   全屏\r\n" +
            "F12                   开发者工具\r\n" +
            "Ctrl+Shift+N          无痕窗口\r\n" +
            "Ctrl+Alt+R            重置渲染表面（画面残留时使用）";
        MessageBox.Show(this, help, "快捷键", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void ShowClearDataMenuPoint()
    {
        var menu = NewMenu();
        menu.Items.Add(Mi("清除缓存和 Cookie", "", () => _ = ClearBrowsingData(false)));
        menu.Items.Add(Mi("清除历史记录", "", ClearHistoryWithConfirm));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Mi("清除全部浏览数据", "", () => _ = ClearBrowsingData(true)));
        menu.Show(Cursor.Position);
    }

    private void ClearHistoryWithConfirm()
    {
        if (MessageBox.Show(this, "确定要清除全部历史记录吗？", AppInfo.Name,
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        _history.ClearAll();
        SetTransientStatus("历史记录已清除");
    }

    private async Task ClearBrowsingData(bool includeHistory)
    {
        var tab = ActiveTab;
        if (tab?.Core == null) return;
        try
        {
            var kinds = includeHistory
                ? CoreWebView2BrowsingDataKinds.AllProfile
                : CoreWebView2BrowsingDataKinds.DiskCache | CoreWebView2BrowsingDataKinds.Cookies;
            await tab.Core.Profile.ClearBrowsingDataAsync(kinds);
            if (includeHistory) _history.ClearAll();
            SetTransientStatus("浏览数据已清除", 5);
        }
        catch (Exception ex)
        {
            Log.Warn("清除数据失败: " + ex.Message);
            SetTransientStatus("清除失败：" + ex.Message);
        }
    }

    // ------------------------------------------------------------ shortcuts

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (HandleShortcut(keyData)) return true;
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private bool TextInputFocused()
    {
        if (_chrome?.Address?.AddressBox?.Focused == true) return true;
        if (_findBar != null && _findBar.Visible && _findBar.Input.Focused) return true;
        return false;
    }

    private bool HandleShortcut(Keys keyData)
    {
        var key = keyData & Keys.KeyCode;
        bool ctrl = (keyData & Keys.Control) == Keys.Control;
        bool shift = (keyData & Keys.Shift) == Keys.Shift;
        bool alt = (keyData & Keys.Alt) == Keys.Alt;

        // v5: the Shift variants MUST be tested before their plain counterparts.
        // v4 tested "ctrl && key == T" first without excluding Shift, so Ctrl+Shift+T fell
        // into the Ctrl+T branch and "reopen closed tab" could never fire.
        if (ctrl && alt && key == Keys.R) { _host?.ResetSurfaces(); return true; }
        if (ctrl && shift && key == Keys.N) { OpenPrivateWindow(); return true; }
        if (ctrl && shift && key == Keys.T) { ReopenClosedTab(); return true; }
        if (ctrl && shift && key == Keys.O) { NavigateInActiveTab("qinghe://bookmarks"); return true; }
        if (ctrl && shift && key == Keys.Delete) { _ = ClearBrowsingData(true); return true; }

        if (ctrl && !shift && !alt && key == Keys.N) { OpenNewWindow(); return true; }
        if (ctrl && !shift && !alt && key == Keys.T) { _ = NewTabAsync(null); return true; }
        if (ctrl && !shift && key == Keys.W) { CloseActiveTab(); return true; }
        if (ctrl && !shift && key == Keys.L) { _chrome.Address.FocusAddress(); return true; }
        if (alt && key == Keys.D) { _chrome.Address.FocusAddress(); return true; }
        if (key == Keys.F6) { _chrome.Address.FocusAddress(); return true; }
        if (ctrl && key == Keys.E) { _chrome.Address.FocusSearch(); return true; }
        if (ctrl && key == Keys.F) { ShowFindBar(); return true; }
        if (ctrl && !shift && key == Keys.D) { BookmarkCurrentPage(); return true; }
        if (ctrl && key == Keys.H) { NavigateInActiveTab("qinghe://history"); return true; }
        if (ctrl && key == Keys.J) { ShowDownloadsFlyout(); return true; }
        if (ctrl && key == Keys.I) { ToggleExplorer(ExplorerBar.BarMode.Bookmarks); return true; }
        if (ctrl && !shift && key == Keys.O) { OpenLocalFile(); return true; }
        if (ctrl && key == Keys.P) { PrintPage(); return true; }
        if (ctrl && key == Keys.S) { SavePageAs(); return true; }
        if (ctrl && key == Keys.U) { ViewSource(); return true; }
        if (ctrl && key == Keys.R) { ReloadActive(ignoreCache: shift); return true; }
        if (ctrl && (key == Keys.Oemplus || key == Keys.Add)) { ZoomBy(1); return true; }
        if (ctrl && (key == Keys.OemMinus || key == Keys.Subtract)) { ZoomBy(-1); return true; }
        if (ctrl && key == Keys.D0) { SetZoom(1.0); return true; }
        if (ctrl && key == Keys.Tab) { CycleTab(shift ? -1 : 1); return true; }
        if (ctrl && key >= Keys.D1 && key <= Keys.D8) { JumpToTab(key - Keys.D1); return true; }
        if (ctrl && key == Keys.D9) { JumpToTab(_host.Tabs.Count - 1); return true; }
        if (alt && key == Keys.Left) { _host.GoBack(ActiveTab); return true; }
        if (alt && key == Keys.Right) { _host.GoForward(ActiveTab); return true; }
        if (key == Keys.F5) { ReloadActive(ignoreCache: ctrl); return true; }
        if (key == Keys.F11) { ToggleFullScreen(); return true; }
        if (key == Keys.F12) { OpenDevTools(); return true; }
        if (key == Keys.Escape && !TextInputFocused())
        {
            if (_downloadFlyout != null && _downloadFlyout.IsOpen) { _downloadFlyout.HideFlyout(); return true; }
            _host.Stop(ActiveTab);
            return true;
        }

        return false;
    }

    private void CycleTab(int direction)
    {
        var tabs = _host.Tabs;
        if (tabs.Count < 2) return;
        int index = 0;
        for (int i = 0; i < tabs.Count; i++) if (ReferenceEquals(tabs[i], _host.Active)) index = i;
        int next = (index + direction + tabs.Count) % tabs.Count;
        _host.Activate(tabs[next]);
    }

    private void JumpToTab(int index)
    {
        var tabs = _host.Tabs;
        if (tabs.Count == 0) return;
        _host.Activate(tabs[Math.Clamp(index, 0, tabs.Count - 1)]);
    }

    // ------------------------------------------------------------- session

    private void SaveSession()
    {
        if (_host == null) return;
        try
        {
            var snapshot = new SessionSnapshot
            {
                ActiveIndex = Math.Max(0, _host.Tabs.ToList().FindIndex(t => ReferenceEquals(t, _host.Active))),
                Tabs = _host.Tabs
                    .Where(t => !t.IsPrivate && !string.IsNullOrWhiteSpace(t.Url) &&
                                t.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    .Select(t => new StartupTab { Url = t.Url, Pinned = t.IsPinned })
                    .ToList(),
            };
            JsonStore.Save(AppPaths.SessionFile, snapshot);
        }
        catch (Exception ex) { Log.Warn("保存会话失败: " + ex.Message); }
    }

    // ------------------------------------------------------------ context menus

    private void ShowPageContextMenu(BrowserTab tab, PageContext context)
    {
        var menu = NewMenu();

        if (context?.IsLink == true && !string.IsNullOrWhiteSpace(context.LinkUrl))
        {
            var link = context.LinkUrl;
            menu.Items.Add(Mi("在新标签页中打开链接", "", () => NavigateInActiveTab(link, true)));
            menu.Items.Add(Mi("复制链接地址", "", () =>
            {
                try { Clipboard.SetText(link); } catch { }
                SetTransientStatus("已复制链接");
            }));
            menu.Items.Add(new ToolStripSeparator());
        }

        if (context?.IsImage == true && !string.IsNullOrWhiteSpace(context.SourceUrl))
        {
            var source = context.SourceUrl;
            menu.Items.Add(Mi("在新标签页中打开图片", "", () => NavigateInActiveTab(source, true)));
            menu.Items.Add(Mi("复制图片地址", "", () =>
            {
                try { Clipboard.SetText(source); } catch { }
            }));
            menu.Items.Add(new ToolStripSeparator());
        }

        menu.Items.Add(Mi("后退", "", () => _host.GoBack(tab)));
        menu.Items.Add(Mi("前进", "", () => _host.GoForward(tab)));
        menu.Items.Add(Mi("刷新", "", () => _host.Reload(tab)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Mi("全选", "", SelectAll));
        menu.Items.Add(Mi("复制", "", CopySelection));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Mi("查看源代码", "", ViewSource));
        if (Settings.EnableDevTools)
            menu.Items.Add(Mi("检查元素", "", OpenDevTools));

        menu.Show(Cursor.Position);
    }

    // ------------------------------------------------------------ suggestions

    private IReadOnlyList<SuggestItem> BuildSuggestions(string text)
    {
        var results = new List<SuggestItem>();

        // v5 search setting: the user can turn the dropdown off entirely.
        if (!Settings.ShowSearchSuggestions) return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var query = (text ?? "").Trim();

        if (query.Length == 0)
        {
            foreach (var entry in _history.Recent(6))
            {
                results.Add(new SuggestItem { Title = entry.Title, Url = entry.Url, Kind = "历史" });
                seen.Add(entry.Url);
            }
            return results;
        }

        if (UrlHelper.LooksLikeUrl(query))
        {
            var engine = SearchEngineCatalog.Resolve(Settings, Settings.SearchEngineId);
            var url = UrlHelper.Resolve(query, engine, out _);
            results.Add(new SuggestItem { Title = "打开 " + UrlHelper.Display(url), Url = url, Kind = "网址" });
        }

        foreach (var entry in _history.Suggest(query, 5))
        {
            if (!seen.Add(entry.Url)) continue;
            results.Add(new SuggestItem { Title = entry.Title, Url = entry.Url, Kind = "历史" });
        }

        foreach (var bookmark in _bookmarks.Search(query).Take(4))
        {
            if (!seen.Add(bookmark.Url)) continue;
            results.Add(new SuggestItem { Title = bookmark.Title, Url = bookmark.Url, Kind = "收藏" });
        }

        if (results.Count < 8)
        {
            var engine = SearchEngineCatalog.Resolve(Settings, Settings.SearchEngineId);
            results.Add(new SuggestItem
            {
                Title = "用" + engine.Name + "搜索 “" + query + "”",
                Url = engine.SearchUrl(query),
                Kind = "搜索",
            });
        }

        return results.Take(8).ToList();
    }

    // ------------------------------------------------------- external requests

    internal void OpenFromExternalRequest(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        BringToForeground();
        _ = NewTabAsync(url);
    }

    internal void BringToForeground()
    {
        try
        {
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            Activate();
            TopMost = Settings.AlwaysOnTop;
            Focus();
        }
        catch { }
    }
}
