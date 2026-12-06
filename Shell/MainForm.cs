using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Qinghe.Browser;
using Qinghe.Core;

namespace Qinghe.Shell;

/// <summary>
/// The shell window. Everything the user sees around the page is drawn by Qinghe itself:
/// no tab bar control library, no ribbon, no extra renderer processes for chrome.
///
/// v5 shape: a 40px tab band, a 48px navigation row, an optional 32px bookmark bar (home
/// page only), the page, and an overlay snackbar. There is no status bar and no menu bar —
/// v4 declared both, force-hid the status bar, and still had twenty call sites writing into
/// it, so every transient message was silently lost.
/// </summary>
internal sealed partial class MainForm : Form
{
    private readonly SettingsStore _settings;
    private readonly HistoryStore _history;
    private readonly BookmarkStore _bookmarks;
    private readonly DownloadStore _downloads;
    private readonly bool _privateMode;
    private readonly string _startUrl;

    private Theme _theme;
    private bool _themeOwned;              // true when _theme is a tinted instance we must dispose
    private ChromePanel _chrome;
    private Panel _content;
    private Panel _webContainer;
    private ExplorerBar _explorer;
    private FindBar _findBar;
    private DownloadFlyout _downloadFlyout;
    /// <summary>
    /// v5.6: downloads whose flyout has already been auto-shown, so a progress tick never
    /// re-opens it. Without this the store's throttled Changed event re-opened the flyout
    /// several times a second for the whole duration of the download.
    /// </summary>
    private readonly HashSet<string> _autoShownDownloads = new();
    private Snackbar _snackbar;
    private TabHost _host;
    private System.Windows.Forms.Timer _sessionTimer;
    private Icon _appIcon;

    private bool _explorerVisible;
    private bool _fullScreen;
    private FormWindowState _previousState = FormWindowState.Normal;
    private FormBorderStyle _previousBorder = FormBorderStyle.Sizable;
    private Rectangle _previousBounds;
    private FormWindowState _lastWindowState = FormWindowState.Normal;
    private bool _closing;
    private bool _webViewReady;
    private bool _sizePending;

    // ---- design constants (96 DPI px, multiples of 4) ---------------------
    private const int ExplorerWidth = 300;
    private const int FindBarHeight = 48;
    private const int DefaultWindowWidth = 1180;
    private const int DefaultWindowHeight = 760;
    private const int MinWindowWidth = 720;
    private const int MinWindowHeight = 460;

    public MainForm(bool privateMode, string startUrl)
    {
        _privateMode = privateMode;
        _startUrl = startUrl;
        _settings = new SettingsStore();
        _history = new HistoryStore();
        _bookmarks = new BookmarkStore();
        _downloads = new DownloadStore();
        _theme = Theme.ForSettings(_settings.Current);
        _themeOwned = !ReferenceEquals(_theme, Theme.Light) && !ReferenceEquals(_theme, Theme.Dark);

        InitializeWindow();
        BuildContent();
        BuildChrome();
        BuildBars();
        ApplyTheme();
        RestoreWindowState();

        Load += OnFormLoad;
        FormClosing += OnFormClosing;
        Resize += OnFormResize;
        _settings.Changed += OnSettingsChanged;
        _bookmarks.Changed += OnBookmarksChanged;
        _history.Changed += () =>
        {
            if (_explorerVisible && _explorer.Mode == ExplorerBar.BarMode.History) ReloadExplorer();
        };
    }

    private int Sc(int value) => Ui.Px(value);

    private AppSettings Settings => _settings.Current;
    private BrowserTab ActiveTab => _host?.Active;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Ui.Scale = DeviceDpi / 96f;
        MaximizedBounds = Screen.FromControl(this).WorkingArea;
        ApplyDpiMetrics();
    }

    /// <summary>Borderless window: supply resize borders and the system menu hit zones.</summary>
    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x0084;

        if (m.Msg == NativeSurface.WM_GETMINMAXINFO)
        {
            // 无边框窗口默认按"带边框"计算最大化尺寸，会超出工作区 8px：顶部标签栏
            // 被裁掉、底部露出旧帧。这里直接给出显示器工作区。
            NativeSurface.FixMaxTrackMetrics(Handle, m.LParam, MinimumSize.Width, MinimumSize.Height);
            m.Result = IntPtr.Zero;
            return;
        }

        if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal)
        {
            base.WndProc(ref m);
            if ((int)m.Result != 1) return;   // only adjust plain client hits

            int lParam = m.LParam.ToInt32();
            var screenPoint = new Point((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
            var p = PointToClient(screenPoint);

            int edge = Sc(6);
            bool left = p.X <= edge;
            bool right = p.X >= ClientSize.Width - edge;
            bool top = p.Y <= edge;
            bool bottom = p.Y >= ClientSize.Height - edge;

            if (top && left) m.Result = (IntPtr)13;          // HTTOPLEFT
            else if (top && right) m.Result = (IntPtr)14;    // HTTOPRIGHT
            else if (bottom && left) m.Result = (IntPtr)16;  // HTBOTTOMLEFT
            else if (bottom && right) m.Result = (IntPtr)17; // HTBOTTOMRIGHT
            else if (left) m.Result = (IntPtr)10;            // HTLEFT
            else if (right) m.Result = (IntPtr)11;           // HTRIGHT
            else if (top) m.Result = (IntPtr)12;             // HTTOP
            else if (bottom) m.Result = (IntPtr)15;          // HTBOTTOM
            return;
        }

        base.WndProc(ref m);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        Ui.Scale = e.DeviceDpiNew / 96f;
        Icons.ClearCache();   // drop old-DPI bitmaps instead of growing the cache forever
        ApplyDpiMetrics();
        ApplyTheme();
        // DPI 变了：内核的 CSS 像素↔物理像素映射也要跟着变，否则右侧/底部留白。
        _host?.SyncSurfaces(deep: true);
    }

    /// <summary>Re-applies every pixel size we own after the DPI (or theme) changed.</summary>
    private void ApplyDpiMetrics()
    {
        MinimumSize = new Size(Sc(MinWindowWidth), Sc(MinWindowHeight));

        if (_findBar != null) _findBar.Height = Ui.Grid(FindBarHeight);
        if (_explorer != null) _explorer.Width = Ui.Grid(ExplorerWidth);

        _chrome?.RefreshLayout();
        _snackbar?.LayoutSelf();

        if (_sizePending)
        {
            _sizePending = false;
            Size = new Size(Sc(DefaultWindowWidth), Sc(DefaultWindowHeight));
            var area = Screen.FromControl(this).WorkingArea;
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
        }
    }

    // ----------------------------------------------------------- construction

    private void InitializeWindow()
    {
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        Text = AppInfo.Name;
        MinimumSize = new Size(Sc(MinWindowWidth), Sc(MinWindowHeight));
        StartPosition = FormStartPosition.CenterScreen;
        // Edge-style chrome: we draw the title bar ourselves (tabs live up there).
        FormBorderStyle = FormBorderStyle.None;
        BackColor = _theme.ChromeBack;
        ForeColor = _theme.ChromeText;
        Font = _theme.Font;
        AllowDrop = true;
        try
        {
            _appIcon = Icons.AppIcon();
            Icon = _appIcon;
        }
        catch (Exception ex) { Log.Warn("图标生成失败: " + ex.Message); }
    }

    private void BuildContent()
    {
        _content = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Margin = Padding.Empty };
        _webContainer = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Margin = Padding.Empty };

        _explorer = new ExplorerBar { Dock = DockStyle.Left, Visible = false };
        _explorer.ApplyTheme(_theme);
        _explorer.UrlActivated += url => NavigateInActiveTab(url);
        _explorer.CloseRequested += () => SetExplorerVisible(false);
        _explorer.ModeChanged += _ => ReloadExplorer();
        _explorer.ItemContextMenuRequested += ShowSideItemMenu;
        _explorer.EmptyContextMenuRequested += ShowExplorerEmptyMenu;

        _snackbar = new Snackbar { Theme = _theme };
        _content.Resize += (_, __) => _snackbar?.LayoutSelf();

        // Docking order: last added is laid out first, so the snackbar (overlay, undocked)
        // sits on top, the explorer takes the left edge and the page fills the rest.
        _content.Controls.Add(_webContainer);
        _content.Controls.Add(_explorer);
        _content.Controls.Add(_snackbar);

        _host = new TabHost(_webContainer, this, _settings, _history, _downloads);
        WireHost();
    }

    private void WireHost()
    {
        _host.TabsChanged += OnTabsChanged;
        _host.TabUpdated += OnTabUpdated;
        _host.ActiveChanged += OnActiveTabChanged;
        _host.StatusChanged += OnStatusTextChanged;
        _host.FullScreenChanged += OnFullScreenChanged;
        _host.ShortcutPressed += keys => HandleShortcut(keys);
        _host.ContextMenuRequested += ShowPageContextMenu;
        _host.DownloadChanged += OnDownloadChanged;
        _host.BridgeMessage += OnBridgeMessage;
    }

    private void BuildChrome()
    {
        _chrome = new ChromePanel(_theme) { Dock = DockStyle.Top };

        var toolbar = _chrome.Toolbar;
        toolbar.Add("back", "后退", "back");
        toolbar.Add("forward", "前进", "forward");
        toolbar.Add("refresh", "刷新", "refresh");
        toolbar.Add("home", "主页", "home");
        toolbar.Command += OnToolbarCommand;
        toolbar.ContextMenuRequested += ShowToolbarMenu;

        var right = _chrome.RightTools;
        right.Add("bookmarks", "收藏夹", "star");
        right.Add("history", "历史记录", "history");
        right.Add("downloads", "下载", "download");
        right.Add("settings", "设置", "settings");
        right.Command += OnToolbarCommand;
        right.ContextMenuRequested += ShowToolbarMenu;

        var address = _chrome.Address;
        address.SuggestProvider = BuildSuggestions;
        address.NavigateRequested += text => NavigateInActiveTab(text);
        address.StarClicked += BookmarkCurrentPage;

        var title = _chrome.Title;
        title.MinimizeRequested += () => WindowState = FormWindowState.Minimized;
        title.MaximizeRequested += ToggleMaximize;
        title.CloseRequested += Close;
        title.TabActionsRequested += ShowTabActionsMenu;

        var tabs = title.Tabs;
        tabs.Host = _host;
        tabs.NewTabRequested += () => _ = NewTabAsync(null);
        tabs.TabContextMenuRequested += ShowTabContextMenu;
        tabs.EmptyContextMenuRequested += ShowTabStripMenu;
        tabs.DragRequested += () => title.BeginDrag();

        _chrome.Bookmarks.OpenRequested += item => NavigateInActiveTab(item.Url);
        _chrome.Bookmarks.ContextMenuRequested += ShowBookmarkBarMenu;
    }

    private void ToggleMaximize()
    {
        if (WindowState == FormWindowState.Maximized)
        {
            WindowState = FormWindowState.Normal;
        }
        else
        {
            MaximizedBounds = Screen.FromControl(this).WorkingArea;
            WindowState = FormWindowState.Maximized;
        }
        _chrome?.Title.ApplyTheme(_theme, WindowState == FormWindowState.Maximized);
    }

    private void BuildBars()
    {
        _findBar = new FindBar { Dock = DockStyle.Top, Visible = false };
        _findBar.ApplyTheme(_theme);
        _findBar.FindRequested += DoFind;
        _findBar.Dismissed += HideFindBar;

        // v5: the download flyout is an MD3 popup anchored to the toolbar button; there is
        // no docked download bar, so the page is never squeezed to make room for it.
        _downloadFlyout = new DownloadFlyout(_downloads);
        _downloadFlyout.ApplyTheme(_theme);
        _downloadFlyout.ShowAllRequested += () => NavigateInActiveTab("qinghe://downloads", true);
        // v5.6: wire the per-row stop button to the live download operation.
        _downloadFlyout.CanStop = id => _host != null && _host.CanCancelDownload(id);
        _downloadFlyout.StopRequested += id =>
        {
            try
            {
                if (_host != null && _host.CancelDownload(id))
                    SetTransientStatus("已停止下载", 3);
                else
                    SetTransientStatus("该下载已结束，无法停止", 3);
            }
            catch (Exception ex) { Log.Warn("停止下载失败: " + ex.Message); }
        };

        Controls.Add(_content);
        Controls.Add(_findBar);
        Controls.Add(_chrome);

        _findBar.Visible = false;
    }

    private void ApplyTheme()
    {
        var next = Theme.ForSettings(Settings);
        bool owned = !ReferenceEquals(next, Theme.Light) && !ReferenceEquals(next, Theme.Dark);
        var previous = _theme;
        bool previousOwned = _themeOwned;

        _theme = next;
        _themeOwned = owned;

        BackColor = _theme.ChromeBack;
        ForeColor = _theme.ChromeText;
        Font = _theme.Font;

        _chrome?.ApplyTheme(_theme);
        if (_chrome?.Title != null && _chrome.Title.IsMaximized != (WindowState == FormWindowState.Maximized))
            _chrome.Title.ApplyTheme(_theme, WindowState == FormWindowState.Maximized);
        _findBar?.ApplyTheme(_theme);
        _downloadFlyout?.ApplyTheme(_theme);
        _explorer?.ApplyTheme(_theme);
        if (_snackbar != null) { _snackbar.Theme = _theme; _snackbar.Invalidate(); }

        TopMost = Settings.AlwaysOnTop;

        ApplyChromeVisibility();
        SyncBookmarkBar();
        SyncTabStrip();
        SyncStarState();

        // Tinted themes are allocated per call, so their cached GDI fonts must be released.
        // The static Light/Dark palettes are shared and deliberately kept alive.
        if (previousOwned && !ReferenceEquals(previous, _theme))
        {
            try { previous.DisposeFonts(); } catch { }
        }
    }

    /// <summary>
    /// v5: the bookmark bar only exists on the home page. v4 showed it on every page, which
    /// is what the guide asks to change.
    /// </summary>
    private void ApplyChromeVisibility()
    {
        if (_chrome == null) return;
        bool chrome = !_fullScreen;

        if (_chrome.Title != null) _chrome.Title.IsMaximized = WindowState == FormWindowState.Maximized;
        _chrome.Visible = chrome;

        var tab = ActiveTab;
        bool onHome = tab != null && string.Equals(tab.InternalPage, "home", StringComparison.OrdinalIgnoreCase);
        bool wantBookmarks = chrome && Settings.ShowBookmarkBar && onHome;

        if (_chrome.Bookmarks.Visible != wantBookmarks)
        {
            _chrome.Bookmarks.Visible = wantBookmarks;
            _chrome.RefreshLayout();
        }
    }

    private void RestoreWindowState()
    {
        var settings = Settings;
        var bounds = new Rectangle(settings.WindowX, settings.WindowY, settings.WindowWidth, settings.WindowHeight);
        if (settings.WindowX == int.MinValue || bounds.Width < Sc(400) || bounds.Height < Sc(300))
        {
            _sizePending = true;
            Size = new Size(Sc(DefaultWindowWidth), Sc(DefaultWindowHeight));
        }
        else
        {
            var screen = Screen.FromRectangle(bounds).WorkingArea;
            if (screen.IntersectsWith(bounds))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = Rectangle.Intersect(bounds, screen);
                if (Bounds.Width < Sc(400))
                    Bounds = new Rectangle(bounds.X, bounds.Y, Sc(DefaultWindowWidth), Sc(DefaultWindowHeight));
            }
            else
            {
                Size = new Size(Sc(DefaultWindowWidth), Sc(DefaultWindowHeight));
            }
        }

        if (settings.WindowMaximized)
            WindowState = FormWindowState.Maximized;
    }

    // ------------------------------------------------------------------ load

    private async void OnFormLoad(object sender, EventArgs e)
    {
        Ui.Scale = DeviceDpi / 96f;
        ApplyDpiMetrics();

        Log.Info(string.Format(
            "布局 dpi={0} scale={1:0.##} client={2} chrome={3}@{4} content={5}",
            DeviceDpi, Ui.Scale, ClientSize, _chrome.Height, _chrome.Visible, _content.Bounds));

        _sessionTimer = new System.Windows.Forms.Timer { Interval = 15000 };
        _sessionTimer.Tick += (_, __) => SaveSession();
        _sessionTimer.Start();

        var ok = await _host.InitializeAsync();
        if (!ok)
        {
            ShowEnvironmentError();
            return;
        }

        _webViewReady = true;
        await RestoreStartupTabs();
        _host.RefreshBounds();
        Log.Info(string.Format("v5 布局 content={0} web={1} find={2} chrome={3}",
            _content.Bounds, _webContainer.Bounds, _findBar.Visible, _chrome.Bounds));

        try
        {
            await Task.Delay(1200);
            // One extra bounds refresh after the first paint: WebView2 sometimes keeps
            // compositing the pre-resize frame, which looks like an unpainted band.
            _host.RefreshBounds();
        }
        catch { }

        _history.PurgeOlderThan(Settings.HistoryDays);
    }

    private void ShowEnvironmentError()
    {
        var message =
            "无法启动内置浏览器内核（WebView2）。\r\n\r\n" +
            "轻和浏览器使用系统中已安装的 Microsoft Edge WebView2 运行时，因此安装包只有几 MB，" +
            "并且可以和系统共享内核以节省内存。\r\n\r\n" +
            "请安装 WebView2 运行时后重新打开：\r\n" +
            "https://go.microsoft.com/fwlink/p/?LinkId=2124703\r\n\r\n" +
            "错误信息：" + (_host.EnvironmentError ?? "未知");

        MessageBox.Show(this, message, "轻和浏览器 - 缺少 WebView2 运行时",
            MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private async Task RestoreStartupTabs()
    {
        var urls = new List<string>();
        int activeIndex = 0;

        // First launch: the wizard asks for theme / colour scheme / memory mode.
        if (!Settings.FirstRunDone && string.IsNullOrWhiteSpace(_startUrl))
        {
            await _host.OpenAsync("qinghe://welcome", activate: true, privateMode: _privateMode);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_startUrl))
        {
            foreach (var part in _startUrl.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var url = part.Trim();
                if (url.Length > 0) urls.Add(url);
            }
        }
        else if (Settings.StartupMode == "restore" && Settings.RestoreSession)
        {
            var session = JsonStore.Load(AppPaths.SessionFile, () => new SessionSnapshot());
            foreach (var tab in session.Tabs)
            {
                if (tab?.Url != null && tab.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    urls.Add(tab.Url);
            }
            activeIndex = Math.Clamp(session.ActiveIndex, 0, Math.Max(0, urls.Count - 1));
        }

        if (urls.Count == 0)
            urls.Add(string.IsNullOrWhiteSpace(Settings.HomePage) ? "qinghe://home" : Settings.HomePage);

        for (int i = 0; i < urls.Count; i++)
            await _host.OpenAsync(urls[i], activate: i == activeIndex || i == 0, privateMode: _privateMode);

        if (_host.Tabs.Count > 0)
        {
            var target = _host.Tabs[Math.Clamp(activeIndex, 0, _host.Tabs.Count - 1)];
            _host.Activate(target);
            _webContainer.Focus();
        }
    }

    // --------------------------------------------------------------- events

    private void OnTabsChanged()
    {
        SyncTabStrip();
        if (_host.Tabs.Count == 0)
            _ = NewTabAsync(null);
    }

    private void OnTabUpdated(BrowserTab tab)
    {
        if (tab == null) return;
        _chrome.Title.Tabs.NotifyTabsChanged();
        if (ReferenceEquals(tab, ActiveTab))
            SyncChromeToTab(tab);
    }

    private void OnActiveTabChanged(BrowserTab tab)
    {
        SyncChromeToTab(tab);
        SyncTabStrip();
    }

    private void SyncTabStrip()
    {
        if (_chrome?.Title?.Tabs == null) return;
        _chrome.Title.Tabs.NotifyTabsChanged();
    }

    private void SyncChromeToTab(BrowserTab tab)
    {
        if (tab == null) return;

        if (!_chrome.Address.AddressBox.Focused)
            _chrome.Address.SetAddress(tab.DisplayUrl);

        var toolbar = _chrome.Toolbar;
        bool canBack = tab.Core?.CanGoBack == true;
        bool canForward = tab.Core?.CanGoForward == true;
        toolbar.SetEnabled("back", canBack);
        toolbar.SetEnabled("forward", canForward);
        // v5: one refresh button that turns into "stop" while the page is loading, instead
        // of v4's two permanently allocated buttons.
        toolbar.SetIcon("refresh", tab.IsLoading ? "stop" : "refresh");
        toolbar.SetEnabled("refresh", true);

        SetWindowTitle(tab);
        ApplyChromeVisibility();
        SyncStarState();
    }

    private void SyncStarState()
    {
        var tab = ActiveTab;
        if (_chrome?.Address == null) return;
        bool starred = tab != null && !string.IsNullOrWhiteSpace(tab.Url) && _bookmarks.Contains(tab.Url);
        _chrome.Address.SetStarred(starred);
    }

    private void SetWindowTitle(BrowserTab tab)
    {
        var title = tab?.Title;
        if (string.IsNullOrWhiteSpace(title)) title = "新标签页";
        Text = title + " · " + AppInfo.Name;
        if (_privateMode) Text = "[无痕] " + Text;
    }

    /// <summary>v5: every transient message goes to the snackbar overlay (v4 wrote to a hidden status bar).</summary>
    private void SetTransientStatus(string message, int seconds = 4)
    {
        if (string.IsNullOrWhiteSpace(message)) { _snackbar?.Hide(); return; }
        _snackbar?.Show(message, seconds);
    }

    /// <summary>
    /// v5: link-target / progress hints are shown in the snackbar only while they carry
    /// information the user asked for. v4 pushed every StatusBarText change into a bar that
    /// was permanently hidden.
    /// </summary>
    private void OnStatusTextChanged(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var tab = ActiveTab;
        if (tab == null) return;
        // Loading progress is already visible in the tab's progress indicator, so only
        // surface the message when it is an explicit search / restore notice.
        if (text.StartsWith("正在搜索", StringComparison.Ordinal) ||
            text.StartsWith("已从休眠恢复", StringComparison.Ordinal))
            SetTransientStatus(text, 3);
    }

    private void OnDownloadChanged(DownloadRecord record)
    {
        if (record == null) return;

        // v5.5: pop the flyout as soon as a download starts, so the user sees it begin
        // instead of nothing happening until it finishes.
        // v5.6: only once per download. The store raises Changed on every throttled
        // progress tick, so re-opening here made the flyout flash open/closed dozens of
        // times a second — it never settled, and when the user opened the full downloads
        // page the small flyout kept popping back over it.
        if (record.State == "running" && _downloadFlyout != null && !_downloadFlyout.IsOpen &&
            _autoShownDownloads.Add(record.Id))
        {
            try
            {
                // Never steal focus from the full downloads page the user is looking at.
                var active = _host?.Active;
                if (active != null && string.Equals(active.InternalPage, "downloads", StringComparison.Ordinal))
                    return;

                var anchor = _chrome?.RightTools?.GetItemScreenBounds("downloads") ?? Rectangle.Empty;
                if (!anchor.IsEmpty) _downloadFlyout.ShowAt(anchor);
            }
            catch { }
        }

        if (record.State == "completed")
        {
            SetTransientStatus("下载完成：" + record.FileName, 6);
            if (Settings.OpenDownloadFolderOnFinish)
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = "/select,\"" + record.Path + "\"",
                        UseShellExecute = true,
                    });
                }
                catch { }
            }
        }
    }

    private void OnFullScreenChanged(BrowserTab tab)
    {
        if (ReferenceEquals(tab, ActiveTab) && tab.IsFullScreen && !_fullScreen)
            ToggleFullScreen();
    }

    private void OnBookmarksChanged()
    {
        SyncBookmarkBar();
        SyncStarState();
        if (_explorerVisible && _explorer.Mode == ExplorerBar.BarMode.Bookmarks)
            ReloadExplorer();
    }

    private void OnSettingsChanged(AppSettings settings)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke((Action)(() =>
            {
                if (IsDisposed) return;
                ApplyTheme();
                if (_webViewReady) ApplyWebSettings(Settings);
            }));
        }
        catch { }
    }

    private void ApplyWebSettings(AppSettings settings)
    {
        foreach (var tab in _host.Tabs)
        {
            if (!tab.HasWebView) continue;
            try
            {
                tab.Core.Settings.AreDevToolsEnabled = settings.EnableDevTools;
                tab.Core.Settings.IsPasswordAutosaveEnabled = settings.SavePasswords;
                tab.Core.Settings.IsGeneralAutofillEnabled = settings.EnableAutofill;
                tab.Core.Profile.PreferredColorScheme = settings.ColorScheme switch
                {
                    "dark" => CoreWebView2PreferredColorScheme.Dark,
                    "light" => CoreWebView2PreferredColorScheme.Light,
                    _ => CoreWebView2PreferredColorScheme.Auto,
                };
            }
            catch { }
        }

        // v5: zoom is deliberately NOT re-applied here. v4 reset every tab to
        // DefaultZoomPercent whenever *any* setting changed, so switching the theme threw
        // away the per-tab zoom the user had set. New tabs pick the default up in
        // TabHost.OpenAsync; existing tabs keep whatever the user chose.
    }

    private void OnFormResize(object sender, EventArgs e)
    {
        _downloadFlyout?.HideFlyout();   // anchor moved with the window

        if (WindowState == FormWindowState.Minimized && Settings.MemorySaver && Settings.SuspendWhenMinimized)
        {
            _ = _host.SuspendAllForMinimizeAsync();
        }
        else if (WindowState != FormWindowState.Minimized && _webViewReady)
        {
            _host.ResumeAfterRestore();
        }

        if (_chrome?.Title != null)
        {
            bool maximized = WindowState == FormWindowState.Maximized;
            if (_chrome.Title.IsMaximized != maximized) _chrome.Title.ApplyTheme(_theme, maximized);
        }

        // v5: only drop the old GPU texture when the *window state* changed (maximise /
        // restore / full screen). Plain drag-resizing is handled by WebViewSurface, which
        // does a shallow bounds sync while dragging and one deep sync 80ms after it stops.
        // v4 deep-synced on every WM_SIZE, rebuilding the composition surface continuously.
        if (WindowState != _lastWindowState)
        {
            _lastWindowState = WindowState;
            _host?.SyncSurfaces(deep: true);
        }

        ApplyChromeVisibility();
        SyncTabStrip();
        _snackbar?.LayoutSelf();
    }

    private void OnFormClosing(object sender, FormClosingEventArgs e)
    {
        if (_closing) return;

        if (Settings.ConfirmOnCloseMultipleTabs && _host != null && _host.Tabs.Count > 2 &&
            e.CloseReason == CloseReason.UserClosing)
        {
            var result = MessageBox.Show(this,
                "确定要关闭这 " + _host.Tabs.Count + " 个标签页吗？",
                AppInfo.Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (result != DialogResult.OK)
            {
                e.Cancel = true;
                return;
            }
        }

        _closing = true;
        try { SaveSession(); } catch { }
        try { _sessionTimer?.Stop(); } catch { }

        try
        {
            var settings = Settings;
            if (!_fullScreen)
            {
                var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                settings.WindowX = bounds.X;
                settings.WindowY = bounds.Y;
                settings.WindowWidth = bounds.Width;
                settings.WindowHeight = bounds.Height;
                settings.WindowMaximized = WindowState == FormWindowState.Maximized;
            }
            _settings.Save(notify: false);
        }
        catch { }

        try { _history.Shutdown(); } catch { }
        try { _downloads.Dispose(); } catch { }
        try { _downloadFlyout?.HideFlyout(); } catch { }
        try { _downloadFlyout?.Dispose(); } catch { }
        try { _host?.Dispose(); } catch { }
        try { if (_themeOwned) _theme?.DisposeFonts(); } catch { }
        try { _appIcon?.Dispose(); } catch { }
    }

    // ------------------------------------------------------------- tab sync

    private void SyncBookmarkBar()
    {
        if (_chrome?.Bookmarks == null) return;
        _chrome.Bookmarks.Items = _bookmarks.BarItems;
        _chrome.Bookmarks.Rebuild();
    }

    private void SetExplorerVisible(bool visible)
    {
        _explorerVisible = visible;
        _explorer.Visible = visible;
        _chrome.Toolbar.SetChecked("bookmarks", visible && _explorer.Mode == ExplorerBar.BarMode.Bookmarks);
        _chrome.Toolbar.SetChecked("history", visible && _explorer.Mode == ExplorerBar.BarMode.History);
        if (visible)
        {
            ReloadExplorer();
            _explorer.BringToFront();
        }
    }

    private void ShowExplorer(ExplorerBar.BarMode mode)
    {
        _explorer.SetMode(mode);
        SetExplorerVisible(true);
    }

    private void ReloadExplorer()
    {
        if (!_explorerVisible) return;
        if (_explorer.Mode == ExplorerBar.BarMode.Bookmarks)
        {
            _explorer.SetItems(_bookmarks.All.Select(b => new SideItem
            {
                Title = b.Title,
                Url = b.Url,
                Id = b.Id,
                Kind = "收藏",
            }));
        }
        else
        {
            _explorer.SetItems(_history.Recent(300).Select(h => new SideItem
            {
                Title = h.Title,
                Url = h.Url,
                Id = h.Url,
                Kind = "历史",
            }));
        }
        _chrome.Toolbar.SetChecked("bookmarks", _explorer.Mode == ExplorerBar.BarMode.Bookmarks);
        _chrome.Toolbar.SetChecked("history", _explorer.Mode == ExplorerBar.BarMode.History);
    }

    private void ToggleFullScreen()
    {
        _fullScreen = !_fullScreen;
        if (_fullScreen)
        {
            _previousState = WindowState;
            _previousBorder = FormBorderStyle;
            _previousBounds = Bounds;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Normal;
            Bounds = Screen.FromControl(this).Bounds;
        }
        else
        {
            FormBorderStyle = _previousBorder;
            Bounds = _previousBounds;
            WindowState = _previousState;
        }
        ApplyChromeVisibility();
        _host?.SyncSurfaces(deep: true);
        if (_fullScreen) SetTransientStatus("按 F11 退出全屏", 3);
    }
}
