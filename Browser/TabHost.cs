using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Qinghe.Core;

namespace Qinghe.Browser;

/// <summary>
/// Tracks event-handler unsubscription actions so a closed WebView2 never keeps
/// shell delegates (and the tab graphs they capture) alive.
/// </summary>
internal sealed class EventScope : IDisposable
{
    private readonly List<Action> _unsubscribes = new();
    private bool _disposed;

    public void Track(Action unsubscribe)
    {
        if (_disposed) { unsubscribe?.Invoke(); return; }
        _unsubscribes.Add(unsubscribe);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var unsubscribe in _unsubscribes)
        {
            try { unsubscribe?.Invoke(); } catch { }
        }
        _unsubscribes.Clear();
    }
}

/// <summary>One browser tab: its logical identity plus an optional live WebView2.</summary>
internal sealed class BrowserTab : IDisposable
{
    public Guid Id { get; } = Guid.NewGuid();

    public string Title = "新标签页";
    public string Url = "qinghe://home";
    public string InternalPage;               // "home" / "settings" / null for real sites
    public bool IsLoading;
    public bool IsAudio;
    public bool IsPinned;
    public bool IsPrivate;
    public bool IsDiscarded;                  // controller released, URL kept
    public bool IsSuspended;
    public bool IsCrashed;
    public bool IsFullScreen;
    /// <summary>Set while a download started from this tab is still running.</summary>
    public bool HasActiveDownload;
    /// <summary>
    /// v5.6: URI of a navigation that was turned into a download. While this is set, the
    /// aborted navigation must not be reported as an error page.
    /// </summary>
    public string PendingDownloadUri;
    /// <summary>When <see cref="PendingDownloadUri"/> was armed; stale flags are ignored.</summary>
    public DateTime PendingDownloadUtc = DateTime.MinValue;
    /// <summary>When the most recent download started on this tab.</summary>
    public DateTime LastDownloadStartUtc = DateTime.MinValue;
    /// <summary>
    /// Last URL that actually rendered in this tab. Restored after a navigation is
    /// hijacked into a download, so the user stays on the page they clicked from.
    /// </summary>
    public string LastCommittedUrl = "qinghe://home";

    public DateTime LastActiveUtc = DateTime.UtcNow;
    public DateTime LastSuspendUtc = DateTime.MinValue;
    public DateTime CreatedUtc = DateTime.UtcNow;

    public double Zoom = 1.0;
    public double SavedScrollY;

    public Bitmap Favicon;
    public bool FaviconLoaded;

    public Panel Host;
    public CoreWebView2Controller Controller;
    public CoreWebView2 Core;
    public Task CoreTask;
    /// <summary>宿主侧表面同步器（尺寸 / 缩放 / 脏区）。</summary>
    public Qinghe.Shell.WebViewSurface Surface;
    /// <summary>All WebView2 / download event subscriptions for the current controller.</summary>
    public EventScope Events;

    public string DisplayUrl
    {
        get
        {
            if (InternalPage == "error") return Url ?? "";
            if (!string.IsNullOrEmpty(InternalPage)) return "qinghe://" + InternalPage;
            return Url ?? "";
        }
    }

    public bool HasWebView => Core != null && Controller != null;

    public void Dispose()
    {
        CloseWebView();
        try { Surface?.Dispose(); } catch { }
        Surface = null;
        try { Favicon?.Dispose(); } catch { }
        Favicon = null;
        try
        {
            if (Host != null)
            {
                Host.Parent?.Controls.Remove(Host);
                Host.Dispose();
            }
        }
        catch { }
        Host = null;
    }

    public void CloseWebView()
    {
        // Detach the surface FIRST: it holds the last strong reference to the
        // controller via WebViewSurface._controller.  Leaving it attached keeps a
        // closed COM controller (and its GPU surface) alive after tab discard.
        try { Surface?.Detach(); } catch { }

        // Unsubscribe every handler we attached. Lambdas in WireTabEvents capture
        // `tab`, so without this the COM objects retain the whole tab graph.
        try { Events?.Dispose(); } catch { }
        Events = null;

        try { Controller?.Close(); } catch { }
        Controller = null;
        Core = null;
        CoreTask = null;
        IsSuspended = false;
    }
}

/// <summary>Snapshot of a right-click target so the shell can build a native menu.</summary>
internal sealed class PageContext
{
    public string PageUrl;
    public string LinkUrl;
    public string SourceUrl;
    public string SelectionText;
    public bool IsImage;
    public bool IsLink;
}

/// <summary>
/// Tab lifecycle + the memory management engine.
///
/// Memory strategy, in order of impact:
///   1. One shared CoreWebView2Environment for every tab (a single browser process tree).
///   2. Background tabs are hidden, switched to MemoryUsageTargetLevel.Low and suspended
///      with TrySuspendAsync() - a suspended tab costs a few hundred KB of renderer.
///   3. Tabs idle past the discard threshold release their controller entirely and are
///      recreated on demand (Chrome-style tab discarding, but with zero processes).
///   4. The working set is trimmed after discards and on minimise.
/// </summary>
internal sealed class TabHost : IDisposable
{
    private readonly Panel _container;
    private readonly Form _form;
    private readonly SettingsStore _settings;
    private readonly HistoryStore _history;
    private readonly DownloadStore _downloads;
    private readonly BrowserEnvironment _env;
    private readonly List<BrowserTab> _tabs = new();
    private readonly List<string> _closedUrls = new();
    /// <summary>
    /// v5.6: live download operations keyed by record id, so the UI can cancel a running
    /// download. v5 dropped the operation as soon as DownloadStarting returned, which is
    /// why there was no way to stop a download once it began.
    /// </summary>
    private readonly Dictionary<string, CoreWebView2DownloadOperation> _liveDownloads = new();
    private readonly System.Windows.Forms.Timer _memoryTimer;
    private readonly SynchronizationContext _ui;
    private bool _recentDiscard;

    public event Action TabsChanged;
    public event Action<BrowserTab> TabUpdated;
    public event Action<BrowserTab> ActiveChanged;
    public event Action<string> StatusChanged;
    public event Action<BrowserTab> FullScreenChanged;
    public event Action<DownloadRecord> DownloadChanged;
    public event Action<Keys> ShortcutPressed;
    public event Action<BrowserTab, PageContext> ContextMenuRequested;
    public event Action<string, Action<string>> BridgeMessage;   // json, reply

    public IReadOnlyList<BrowserTab> Tabs => _tabs;
    public BrowserTab Active { get; private set; }
    public BrowserEnvironment Environment => _env;
    public bool AnyLoading => _tabs.Any(t => t.IsLoading);
    public bool IsInitialized { get; private set; }
    public string EnvironmentError { get; private set; }

    public TabHost(Panel container, Form form, SettingsStore settings, HistoryStore history, DownloadStore downloads)
    {
        _container = container;
        _form = form;
        _settings = settings;
        _history = history;
        _downloads = downloads;
        _env = new BrowserEnvironment(() => _settings.Current);
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _memoryTimer = new System.Windows.Forms.Timer { Interval = 4000 };
        _memoryTimer.Tick += (_, __) => MaintainMemory();
    }

    // ------------------------------------------------------------------ setup

    public async Task<bool> InitializeAsync()
    {
        try
        {
            await _env.GetAsync();
            IsInitialized = true;
            _memoryTimer.Start();
            return true;
        }
        catch (Exception ex)
        {
            EnvironmentError = ex.Message;
            Log.Error("WebView2 初始化失败", ex);
            return false;
        }
    }

    private void Post(Action action)
    {
        try
        {
            if (_ui != null) _ui.Post(_ => action(), null);
            else action();
        }
        catch (Exception ex) { Log.Warn("UI 调度失败: " + ex.Message); }
    }

    // ------------------------------------------------------------------- tabs

    public async Task<BrowserTab> OpenAsync(
        string input, bool activate = true, bool privateMode = false)
    {
        var settings = _settings.Current;
        var tab = new BrowserTab
        {
            IsPrivate = privateMode,
            Zoom = Math.Clamp(settings.DefaultZoomPercent / 100.0, 0.25, 5.0),
        };

        CreateHost(tab);
        _tabs.Add(tab);
        TabsChanged?.Invoke();

        if (activate)
            Activate(tab);

        if (!await EnsureCoreAsync(tab))
        {
            tab.Title = "浏览器内核启动失败";
            TabUpdated?.Invoke(tab);
            return tab;
        }

        if (!string.IsNullOrWhiteSpace(input))
            await NavigateAsync(tab, input);
        else
            await NavigateInternalAsync(tab, "qinghe://home");

        return tab;
    }

    private void CreateHost(BrowserTab tab)
    {
        tab.Host = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.White,
            Visible = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        _container.Controls.Add(tab.Host);
        tab.Host.Resize += (_, __) => ResizeController(tab);
    }

    private static void ResizeController(BrowserTab tab)
    {
        if (tab == null || tab.Controller == null || tab.Host == null) return;
        if (tab.Surface != null)
        {
            tab.Surface.RequestSync(deep: false);
            return;
        }
        try
        {
            var size = tab.Host.ClientSize;
            tab.Controller.Bounds = new Rectangle(0, 0, Math.Max(0, size.Width), Math.Max(0, size.Height));
        }
        catch { }
    }

    private async Task<bool> EnsureCoreAsync(BrowserTab tab)
    {
        if (tab.HasWebView) return true;
        tab.CoreTask ??= CreateCoreAsync(tab);
        try
        {
            await tab.CoreTask;
        }
        catch (Exception ex)
        {
            Log.Error("创建标签页内核失败", ex);
            tab.CoreTask = null;
            tab.IsCrashed = true;
            return false;
        }
        return tab.HasWebView;
    }

    private async Task CreateCoreAsync(BrowserTab tab)
    {
        if (tab.Host == null || tab.Host.IsDisposed) return;
        var settings = _settings.Current;
        var env = await _env.GetAsync();

        var options = env.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = tab.IsPrivate;

        var controller = await env.CreateCoreWebView2ControllerAsync(tab.Host.Handle, options);

        // The task only completes once CoreWebView2 is initialized.
        var core = controller.CoreWebView2
                   ?? throw new InvalidOperationException("WebView2 初始化未完成");

        // Serve the built-in pages from the local "web" folder over a virtual host so
        // they behave like normal web pages (relative URLs, fetch, localStorage...).
        core.SetVirtualHostNameToFolderMapping(
            AppInfo.InternalHost, AppPaths.WebDir, CoreWebView2HostResourceAccessKind.Allow);

        tab.Controller = controller;
        tab.Core = core;

        try
        {
            controller.DefaultBackgroundColor = Color.White;
            controller.ZoomFactor = tab.Zoom;
            controller.AllowExternalDrop = true;
            controller.IsVisible = false;
        }
        catch { }

        ConfigureSettings(core, settings);
        WireTabEvents(tab, controller, core);
        ResizeController(tab);

        // A tab opened while already active (Ctrl+T, "open in new tab") creates its
        // WebView2 *after* Activate() ran, so nothing had made it visible. Without this
        // the new tab would render into an invisible surface and look blank.
        if (ReferenceEquals(tab, Active))
        {
            try
            {
                if (tab.Host != null && !tab.Host.Visible) tab.Host.Visible = true;
                controller.IsVisible = true;
                if (tab.Host != null) tab.Host.BringToFront();
            }
            catch { }
        }

        // 首个客户端表面：同步尺寸/缩放并清一次旧纹理。
        tab.Surface ??= new Qinghe.Shell.WebViewSurface(_form, tab.Host);
        tab.Surface.Attach(controller);
    }

    private static void ConfigureSettings(CoreWebView2 core, AppSettings settings)
    {
        var s = core.Settings;
        s.IsStatusBarEnabled = false;                 // we render link targets ourselves
        s.IsBuiltInErrorPageEnabled = false;          // we ship our own error page
        s.AreDefaultScriptDialogsEnabled = true;
        s.AreDevToolsEnabled = settings.EnableDevTools;
        s.AreDefaultContextMenusEnabled = true;       // editable fields keep native menus
        s.IsZoomControlEnabled = true;
        s.IsPinchZoomEnabled = true;
        s.IsSwipeNavigationEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;   // every shortcut routes through the shell
        s.IsPasswordAutosaveEnabled = settings.SavePasswords;
        s.IsGeneralAutofillEnabled = settings.EnableAutofill;
        s.IsWebMessageEnabled = true;
        s.IsScriptEnabled = true;

        try
        {
            core.Profile.PreferredColorScheme = settings.ColorScheme switch
            {
                "dark" => CoreWebView2PreferredColorScheme.Dark,
                "light" => CoreWebView2PreferredColorScheme.Light,
                _ => CoreWebView2PreferredColorScheme.Auto,
            };
        }
        catch { }
    }

    private void WireTabEvents(BrowserTab tab, CoreWebView2Controller controller, CoreWebView2 core)
    {
        // Every handler is kept in an EventScope so CloseWebView() can detach it.
        // Anonymous lambdas would otherwise make the COM objects retain `tab`.
        tab.Events?.Dispose();
        var scope = new EventScope();
        tab.Events = scope;

        EventHandler<CoreWebView2NavigationStartingEventArgs> onNavigationStarting = (_, e) =>
        {
            if (InternalPages.IsInternal(e.Uri))
            {
                e.Cancel = true;
                Post(() => _ = NavigateInternalFromUrlAsync(tab, e.Uri));
                return;
            }

            tab.IsLoading = true;
            tab.IsCrashed = false;
            if (tab.InternalPage == "error") tab.InternalPage = null;
            Refresh(tab);
        };
        core.NavigationStarting += onNavigationStarting;
        scope.Track(() => core.NavigationStarting -= onNavigationStarting);

        EventHandler<CoreWebView2NavigationCompletedEventArgs> onNavigationCompleted = (_, e) =>
        {
            tab.IsLoading = false;

            // v5.6: a navigation that turned into a download fails with ConnectionAborted.
            // That is not an error the user should ever see — the file is downloading fine.
            //
            // Earlier attempts matched core.Source against the download URI, which is
            // unreliable: by the time the abort is reported Source may already have moved
            // on, and tab.Url was already overwritten with the download URI by
            // SourceChanged, so there was no way back to the page the user came from.
            // The pairing is now purely temporal: DownloadStarting arms the flag, the very
            // next NavigationCompleted consumes it.
            bool downloadNavigation =
                (tab.PendingDownloadUri != null &&
                 (DateTime.UtcNow - tab.PendingDownloadUtc).TotalSeconds < 10) ||
                (tab.LastDownloadStartUtc != DateTime.MinValue &&
                 (DateTime.UtcNow - tab.LastDownloadStartUtc).TotalSeconds < 3);

            if (downloadNavigation)
            {
                tab.PendingDownloadUri = null;
                tab.PendingDownloadUtc = DateTime.MinValue;
                tab.LastDownloadStartUtc = DateTime.MinValue;

                if (!e.IsSuccess)
                {
                    string back = tab.LastCommittedUrl;
                    if (string.IsNullOrWhiteSpace(back)) back = "qinghe://home";

                    // If the tab is still showing the page the user clicked from, leave it
                    // alone. Otherwise the abort left it on the download URI (blank) and we
                    // put it back.
                    if (!string.Equals(core.Source, back, StringComparison.OrdinalIgnoreCase))
                    {
                        Post(() => { try { _ = NavigateAsync(tab, back); } catch { } });
                    }
                    Refresh(tab);
                    if (ReferenceEquals(tab, Active)) StatusChanged?.Invoke("");
                    return;
                }
                // Succeeded anyway (rare) — fall through to the normal path below.
            }

            if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            {
                if (tab.InternalPage != "error")
                    ShowErrorPage(tab, e.WebErrorStatus);
                Refresh(tab);
                if (ReferenceEquals(tab, Active)) StatusChanged?.Invoke("");
                return;
            }

            if (e.IsSuccess && tab.InternalPage != "error")
            {
                // Remember the last page that really rendered — this is what we restore to
                // after a download hijacks the next navigation.
                if (!string.IsNullOrWhiteSpace(tab.Url)) tab.LastCommittedUrl = tab.Url;

                var settings = _settings.Current;
                // v5: record the visit exactly once. v4 recorded here *and* again in
                // DocumentTitleChanged, so every page open counted as two visits and the
                // "frequently used" ranking was doubled.
                if (settings.SaveHistory && !tab.IsPrivate && !UrlHelper.IsInternal(tab.Url))
                    _history.Record(tab.Url, tab.Title);
                RestoreScroll(tab);
            }
            Refresh(tab);
            if (ReferenceEquals(tab, Active)) StatusChanged?.Invoke("");
            tab.Surface?.RequestSync(deep: true);
        };
        core.NavigationCompleted += onNavigationCompleted;
        scope.Track(() => core.NavigationCompleted -= onNavigationCompleted);

        EventHandler<CoreWebView2SourceChangedEventArgs> onSourceChanged = (_, __) =>
        {
            var uri = core.Source;
            var page = InternalPages.FromVirtualUrl(uri);
            if (page != null)
            {
                tab.InternalPage = page;
                if (page != "error")
                {
                    tab.Url = "qinghe://" + page;
                    if (string.IsNullOrWhiteSpace(tab.Title) || tab.Title == "新标签页" ||
                        tab.Title.StartsWith("轻和", StringComparison.Ordinal))
                        tab.Title = InternalPages.DisplayName(page);
                }
            }
            else
            {
                tab.InternalPage = null;
                tab.Url = uri;
            }
            Refresh(tab);
        };
        core.SourceChanged += onSourceChanged;
        scope.Track(() => core.SourceChanged -= onSourceChanged);

        EventHandler<object> onTitleChanged = (_, __) =>
        {
            var title = core.DocumentTitle;
            if (tab.InternalPage == "error") { Refresh(tab); return; }

            if (!string.IsNullOrWhiteSpace(title) && title != AppInfo.InternalHost)
                tab.Title = title.Trim();
            else if (!string.IsNullOrEmpty(tab.InternalPage))
                tab.Title = InternalPages.DisplayName(tab.InternalPage);

            // v5: only update the title of an existing history entry here; the visit
            // itself was already counted in NavigationCompleted.
            if (_settings.Current.SaveHistory && !tab.IsPrivate && !UrlHelper.IsInternal(tab.Url))
                _history.Record(tab.Url, tab.Title, countVisit: false);

            Refresh(tab);
        };
        core.DocumentTitleChanged += onTitleChanged;
        scope.Track(() => core.DocumentTitleChanged -= onTitleChanged);

        EventHandler<object> onFavicon = (_, __) => LoadFavicon(tab, core);
        core.FaviconChanged += onFavicon;
        scope.Track(() => core.FaviconChanged -= onFavicon);

        EventHandler<object> onHistory = (_, __) => Refresh(tab);
        core.HistoryChanged += onHistory;
        scope.Track(() => core.HistoryChanged -= onHistory);

        EventHandler<object> onStatus = (_, __) =>
        {
            if (ReferenceEquals(tab, Active))
            {
                try { StatusChanged?.Invoke(core.StatusBarText ?? ""); } catch { }
            }
        };
        core.StatusBarTextChanged += onStatus;
        scope.Track(() => core.StatusBarTextChanged -= onStatus);

        EventHandler<CoreWebView2NewWindowRequestedEventArgs> onNewWindow = (_, e) =>
        {
            e.Handled = true;
            var uri = string.IsNullOrWhiteSpace(e.Uri) ? "qinghe://home" : e.Uri;
            Post(() => _ = OpenAsync(uri, true));
        };
        core.NewWindowRequested += onNewWindow;
        scope.Track(() => core.NewWindowRequested -= onNewWindow);

        EventHandler<object> onWindowClose = (_, __) => Post(() => Close(tab));
        core.WindowCloseRequested += onWindowClose;
        scope.Track(() => core.WindowCloseRequested -= onWindowClose);

        EventHandler<CoreWebView2WebMessageReceivedEventArgs> onWebMessage = (_, e) =>
        {
            // v5 SECURITY: window.chrome.webview.postMessage is injected into *every*
            // page, including third-party iframes. v4 forwarded anything it received to
            // the shell bridge, so any website could rewrite settings, launch arbitrary
            // programs through openFolder, or quit the browser. Only our own virtual
            // host may talk to the bridge; everything else is dropped silently.
            string source = null;
            try { source = e.Source; } catch { }
            if (!InternalPages.IsTrustedSource(source))
            {
                Log.Warn("已拒绝来自非内置页面的桥接消息: " + source);
                return;
            }

            string json = null;
            try { json = e.WebMessageAsJson; } catch { }
            if (string.IsNullOrEmpty(json)) return;

            var captured = tab;
            Post(() => BridgeMessage?.Invoke(json, reply =>
            {
                try
                {
                    if (captured.HasWebView) captured.Core.PostWebMessageAsJson(reply);
                }
                catch { }
            }));
        };
        core.WebMessageReceived += onWebMessage;
        scope.Track(() => core.WebMessageReceived -= onWebMessage);

        EventHandler<CoreWebView2DownloadStartingEventArgs> onDownload = (_, e) => OnDownloadStarting(tab, e, scope);
        core.DownloadStarting += onDownload;
        scope.Track(() => core.DownloadStarting -= onDownload);

        EventHandler<CoreWebView2ContextMenuRequestedEventArgs> onContextMenu = (_, e) =>
        {
            var target = e.ContextMenuTarget;
            if (target.Kind == CoreWebView2ContextMenuTargetKind.Page ||
                target.Kind == CoreWebView2ContextMenuTargetKind.Image ||
                target.Kind == CoreWebView2ContextMenuTargetKind.SelectedText)
            {
                var context = new PageContext
                {
                    PageUrl = target.PageUri,
                    LinkUrl = target.LinkUri,
                    SourceUrl = target.SourceUri,
                    SelectionText = target.SelectionText,
                    IsImage = target.Kind == CoreWebView2ContextMenuTargetKind.Image,
                    IsLink = !string.IsNullOrEmpty(target.LinkUri),
                };
                e.Handled = true;
                Post(() => ContextMenuRequested?.Invoke(tab, context));
            }
        };
        core.ContextMenuRequested += onContextMenu;
        scope.Track(() => core.ContextMenuRequested -= onContextMenu);

        EventHandler<object> onFullScreen = (_, __) =>
        {
            tab.IsFullScreen = core.ContainsFullScreenElement;
            FullScreenChanged?.Invoke(tab);
        };
        core.ContainsFullScreenElementChanged += onFullScreen;
        scope.Track(() => core.ContainsFullScreenElementChanged -= onFullScreen);

        EventHandler<object> onAudio = (_, __) =>
        {
            try { tab.IsAudio = core.IsDocumentPlayingAudio; } catch { }
            Refresh(tab);
        };
        core.IsDocumentPlayingAudioChanged += onAudio;
        scope.Track(() => core.IsDocumentPlayingAudioChanged -= onAudio);

        EventHandler<CoreWebView2ProcessFailedEventArgs> onProcessFailed = (_, e) =>
        {
            Log.Error("渲染进程失败: " + e.ProcessFailedKind);
            Post(() =>
            {
                if (tab.Core == null) return;
                tab.IsCrashed = true;
                tab.IsLoading = false;
                ShowCrashPage(tab, e.ProcessFailedKind);
                Refresh(tab);
            });
        };
        core.ProcessFailed += onProcessFailed;
        scope.Track(() => core.ProcessFailed -= onProcessFailed);

        EventHandler<CoreWebView2AcceleratorKeyPressedEventArgs> onAccelerator = (_, e) =>
        {
            if (e.KeyEventKind != CoreWebView2KeyEventKind.KeyDown &&
                e.KeyEventKind != CoreWebView2KeyEventKind.SystemKeyDown)
                return;

            var keys = (Keys)e.VirtualKey | RealModifiers();
            ShortcutPressed?.Invoke(keys);
        };
        controller.AcceleratorKeyPressed += onAccelerator;
        scope.Track(() => controller.AcceleratorKeyPressed -= onAccelerator);
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    /// <summary>
    /// Real-time modifier state. Control.ModifierKeys reads the *calling thread's* key
    /// state, which is empty while the WebView2 child process owns the keyboard, so
    /// shortcuts pressed inside the page would otherwise lose their Ctrl/Alt.
    /// </summary>
    private static Keys RealModifiers()
    {
        var keys = Keys.None;
        if ((GetAsyncKeyState(0x11) & 0x8000) != 0) keys |= Keys.Control;
        if ((GetAsyncKeyState(0x10) & 0x8000) != 0) keys |= Keys.Shift;
        if ((GetAsyncKeyState(0x12) & 0x8000) != 0) keys |= Keys.Alt;
        return keys;
    }

    private void ShowErrorPage(BrowserTab tab, CoreWebView2WebErrorStatus status)
    {
        if (tab.Core == null) return;
        var target = tab.Url;
        tab.InternalPage = "error";
        tab.Title = "无法访问此页面";
        try
        {
            tab.Core.Navigate("https://" + AppInfo.InternalHost + "/" +
                InternalPages.ErrorUrl(target, status.ToString(), DescribeError(status)));
        }
        catch (Exception ex) { Log.Warn("错误页打开失败: " + ex.Message); }
    }

    private static string DescribeError(CoreWebView2WebErrorStatus status) => status switch
    {
        CoreWebView2WebErrorStatus.HostNameNotResolved => "找不到服务器地址，请检查网址拼写或网络连接。",
        CoreWebView2WebErrorStatus.CannotConnect => "无法连接到服务器，对方可能已关闭或拒绝连接。",
        CoreWebView2WebErrorStatus.Timeout => "连接超时，服务器响应时间过长。",
        CoreWebView2WebErrorStatus.ConnectionAborted => "连接被中断。",
        CoreWebView2WebErrorStatus.ConnectionReset => "连接被重置，请稍后重试。",
        CoreWebView2WebErrorStatus.Disconnected => "网络连接已断开。",
        CoreWebView2WebErrorStatus.ServerUnreachable => "无法访问该服务器。",
        CoreWebView2WebErrorStatus.CertificateExpired => "网站安全证书已过期。",
        CoreWebView2WebErrorStatus.CertificateIsInvalid => "网站安全证书无效。",
        CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect => "网站安全证书与域名不匹配。",
        CoreWebView2WebErrorStatus.CertificateRevoked => "网站安全证书已被吊销。",
        CoreWebView2WebErrorStatus.ClientCertificateContainsErrors => "客户端证书有误。",
        CoreWebView2WebErrorStatus.RedirectFailed => "重定向失败。",
        CoreWebView2WebErrorStatus.ValidAuthenticationCredentialsRequired => "需要身份验证。",
        CoreWebView2WebErrorStatus.OperationCanceled => "加载已取消。",
        _ => "页面无法访问，请稍后重试。",
    };

    private void ShowCrashPage(BrowserTab tab, CoreWebView2ProcessFailedKind kind)
    {
        if (tab.Core == null) return;
        tab.InternalPage = "error";
        tab.Title = "页面已崩溃";
        try
        {
            tab.Core.Navigate("https://" + AppInfo.InternalHost + "/error.html?code=CRASH" +
                "&status=" + Uri.EscapeDataString("页面进程异常退出（" + kind + "），地址已保留，点刷新可重试。") +
                "&url=" + Uri.EscapeDataString(tab.Url ?? ""));
        }
        catch { }
    }

    private void LoadFavicon(BrowserTab tab, CoreWebView2 core)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var stream = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
                if (stream == null) return;
                using var image = Image.FromStream(stream);
                var bmp = new Bitmap(16, 16);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(image, 0, 0, 16, 16);
                }
                Post(() =>
                {
                    try { tab.Favicon?.Dispose(); } catch { }
                    tab.Favicon = bmp;
                    tab.FaviconLoaded = true;
                    TabUpdated?.Invoke(tab);
                });
            }
            catch { }
        });
    }

    private void RestoreScroll(BrowserTab tab)
    {
        if (tab.SavedScrollY <= 0 || !tab.HasWebView) return;
        var y = (int)tab.SavedScrollY;
        tab.SavedScrollY = 0;
        try { _ = tab.Core.ExecuteScriptAsync("window.scrollTo(0," + y + ")"); } catch { }
    }

    private void Refresh(BrowserTab tab)
    {
        if (tab == null) return;
        TabUpdated?.Invoke(tab);
    }

    // ------------------------------------------------------------- navigation

    public Task NavigateAsync(BrowserTab tab, string input)
    {
        if (tab == null) return Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(input))
            return NavigateInternalAsync(tab, "qinghe://home");

        var text = input.Trim();

        if (InternalPages.IsInternal(text))
            return NavigateInternalFromUrlAsync(tab, text);

        if (text.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
        {
            var tail = text.Substring(6).Split('/')[0].ToLowerInvariant();
            var mapped = tail switch
            {
                "" or "home" or "newtab" or "blank" => "home",
                "settings" => "settings",
                "history" => "history",
                "bookmarks" or "favorites" => "bookmarks",
                "downloads" => "downloads",
                "about" => "about",
                _ => null,
            };
            if (mapped != null) return NavigateInternalAsync(tab, "qinghe://" + mapped);
        }

        var engine = SearchEngineCatalog.Resolve(_settings.Current, _settings.Current.SearchEngineId);
        var url = UrlHelper.Resolve(text, engine, out var wasSearch);
        if (wasSearch) StatusChanged?.Invoke("正在搜索：" + text);
        return NavigateUrlAsync(tab, url, wasSearch);
    }

    public async Task NavigateUrlAsync(BrowserTab tab, string url, bool searchKind = false)
    {
        if (tab == null) return;
        if (string.IsNullOrWhiteSpace(url)) url = "qinghe://home";

        if (InternalPages.IsInternal(url))
        {
            await NavigateInternalFromUrlAsync(tab, url);
            return;
        }

        if (!await EnsureCoreAsync(tab)) return;

        tab.InternalPage = null;
        tab.Url = url;
        tab.IsCrashed = false;
        tab.IsLoading = true;
        try
        {
            tab.Core.Navigate(url);
        }
        catch (Exception ex)
        {
            Log.Error("导航失败 " + url, ex);
            tab.IsLoading = false;
        }
        Refresh(tab);
        if (ReferenceEquals(tab, Active) && !searchKind)
            StatusChanged?.Invoke("正在打开 " + UrlHelper.Display(url) + " ...");
    }

    public Task NavigateInternalAsync(BrowserTab tab, string page, string query = "") =>
        NavigateInternalFromUrlAsync(tab, "qinghe://" + page + (query ?? ""));

    private async Task NavigateInternalFromUrlAsync(BrowserTab tab, string qingheUrl)
    {
        if (tab == null) return;
        if (!InternalPages.TryParse(qingheUrl, out var page, out var query))
        {
            page = "home";
            query = "";
        }

        tab.InternalPage = page;
        tab.Url = "qinghe://" + page;
        tab.Title = InternalPages.DisplayName(page);

        if (!await EnsureCoreAsync(tab)) return;

        // v5: the query *and* the fragment travel with the navigation, so
        // qinghe://settings#memory actually lands on the memory section (v4 dropped it).
        var virtualUrl = "https://" + AppInfo.InternalHost + "/" + FileForPage(page) + query;
        try
        {
            // Navigating to the URL we are already on fires no navigation at all, which
            // used to leave the settings page "unopenable" until another tab switched.
            if (string.Equals(tab.Core.Source, virtualUrl, StringComparison.OrdinalIgnoreCase))
                tab.Core.Reload();
            else
                tab.Core.Navigate(virtualUrl);
        }
        catch (Exception ex)
        {
            Log.Error("打开内置页面失败 " + page, ex);
        }
        Refresh(tab);
    }

    private static string FileForPage(string page) => page switch
    {
        "settings" => "settings.html",
        "welcome" => "welcome.html",
        "history" => "history.html",
        "bookmarks" => "bookmarks.html",
        "downloads" => "downloads.html",
        "about" => "about.html",
        "error" => "error.html",
        _ => "home.html",
    };

    public void GoBack(BrowserTab tab)
    {
        try { if (tab != null && tab.Core != null && tab.Core.CanGoBack) tab.Core.GoBack(); } catch { }
    }

    public void GoForward(BrowserTab tab)
    {
        try { if (tab != null && tab.Core != null && tab.Core.CanGoForward) tab.Core.GoForward(); } catch { }
    }

    public void Reload(BrowserTab tab)
    {
        if (tab == null) return;
        if (tab.IsDiscarded)
        {
            _ = RestoreDiscardedAsync(tab);
            return;
        }
        if (tab.Core == null)
        {
            _ = NavigateUrlAsync(tab, tab.Url);
            return;
        }
        try
        {
            if (tab.InternalPage == "error") { _ = NavigateUrlAsync(tab, tab.Url); return; }
            tab.Core.Reload();
        }
        catch { }
    }

    public void Stop(BrowserTab tab)
    {
        try { if (tab != null && tab.Core != null) tab.Core.Stop(); } catch { }
        if (tab != null)
        {
            tab.IsLoading = false;
            Refresh(tab);
        }
    }

    public void GoHome(BrowserTab tab)
    {
        var settings = _settings.Current;
        var home = string.IsNullOrWhiteSpace(settings.HomePage) ? "qinghe://home" : settings.HomePage;
        _ = NavigateUrlAsync(tab, home);
    }

    public void SetZoom(BrowserTab tab, double factor)
    {
        if (tab == null) return;
        tab.Zoom = Math.Clamp(factor, 0.25, 5.0);
        try { if (tab.Controller != null) tab.Controller.ZoomFactor = tab.Zoom; } catch { }
        TabUpdated?.Invoke(tab);
    }

    /// <summary>Re-applies the WebView2 surface size (after DPI changes / window resize).</summary>
    public void RefreshBounds()
    {
        foreach (var tab in _tabs)
        {
            if (tab.HasWebView) tab.Surface?.RequestSync(deep: true);
        }
    }

    /// <summary>切换标签/导航/全屏切换后：丢弃旧 GPU 纹理并整窗重绘。</summary>
    public void SyncSurfaces(bool deep)
    {
        foreach (var tab in _tabs)
        {
            if (tab.HasWebView) tab.Surface?.RequestSync(deep);
        }
    }

    /// <summary>用户按需彻底重置渲染表面（顽固残影时使用）。</summary>
    public void ResetSurfaces()
    {
        foreach (var tab in _tabs)
        {
            tab.Surface?.ResetHard();
        }
        Log.Info("已重置全部渲染表面");
    }

    // ------------------------------------------------------------ activation

    public void Activate(BrowserTab tab)
    {
        if (tab == null || !_tabs.Contains(tab)) return;
        if (ReferenceEquals(Active, tab))
        {
            SyncHostVisibility();
            return;
        }

        Active = tab;
        tab.LastActiveUtc = DateTime.UtcNow;
        SyncHostVisibility();

        if (tab.IsDiscarded)
        {
            _ = RestoreDiscardedAsync(tab);
        }
        else if (tab.HasWebView)
        {
            try
            {
                if (tab.IsSuspended)
                {
                    tab.Core.Resume();
                    tab.IsSuspended = false;
                }
                tab.Core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                tab.Controller.IsVisible = true;
            }
            catch { }
            ResizeController(tab);
        }

        ActiveChanged?.Invoke(tab);
        // 切换标签：丢弃旧纹理，避免上一页的画面残留在新标签上。
        tab.Surface?.RequestSync(deep: true);
    }

    private void SyncHostVisibility()
    {
        foreach (var t in _tabs)
        {
            bool active = ReferenceEquals(t, Active);
            if (t.Host != null && t.Host.Visible != active)
                t.Host.Visible = active;
            try
            {
                if (t.Controller != null && t.Controller.IsVisible != active)
                    t.Controller.IsVisible = active;
            }
            catch { }
        }

        if (Active != null && Active.Host != null) Active.Host.BringToFront();
    }

    private async Task RestoreDiscardedAsync(BrowserTab tab)
    {
        var url = tab.Url;
        tab.IsDiscarded = false;

        if (!await EnsureCoreAsync(tab)) return;
        if (!ReferenceEquals(Active, tab)) return;

        try
        {
            tab.Controller.IsVisible = true;
            tab.Controller.ZoomFactor = tab.Zoom;
        }
        catch { }
        ResizeController(tab);
        await NavigateUrlAsync(tab, url);
        StatusChanged?.Invoke("已从休眠恢复");
    }

    public bool Close(BrowserTab tab)
    {
        if (tab == null) return false;
        var index = _tabs.IndexOf(tab);
        if (index < 0) return false;

        RecordClosed(tab);
        _tabs.Remove(tab);
        tab.Dispose();

        if (ReferenceEquals(Active, tab))
        {
            Active = null;
            if (_tabs.Count > 0)
                Activate(_tabs[Math.Clamp(index, 0, _tabs.Count - 1)]);
            else
                ActiveChanged?.Invoke(null);
        }

        TabsChanged?.Invoke();
        return true;
    }

    public List<BrowserTab> CloseAll()
    {
        var closed = _tabs.ToList();
        _tabs.Clear();
        Active = null;
        foreach (var t in closed) t.Dispose();
        TabsChanged?.Invoke();
        return closed;
    }

    // -------------------------------------------------------- memory engine

    private void MaintainMemory()
    {
        if (!IsInitialized) return;
        var settings = _settings.Current;

        if (settings.MemorySaver)
        {
            var now = DateTime.UtcNow;
            foreach (var tab in _tabs.ToList())
            {
                // v5: never suspend or discard a tab that is playing audio or that has a
                // download in flight. v4 only checked IsAudio in the suspend path and
                // ignored downloads entirely, so a background download was killed.
                if (!tab.HasWebView || ReferenceEquals(tab, Active)) continue;
                if (tab.IsAudio || tab.HasActiveDownload) continue;

                var idle = (now - tab.LastActiveUtc).TotalSeconds;

                if (settings.DiscardDelayMinutes > 0 && idle > settings.DiscardDelayMinutes * 60)
                {
                    _ = DiscardAsync(tab);
                    continue;
                }

                if (idle > Math.Max(3, settings.SuspendDelaySeconds) && !tab.IsSuspended)
                    _ = SuspendAsync(tab);
            }
        }

        if (_recentDiscard)
        {
            _recentDiscard = false;
            TrimWorkingSet();
            MemoryMeter.Invalidate();
        }
    }

    private async Task SuspendAsync(BrowserTab tab)
    {
        if (tab == null || tab.Core == null || ReferenceEquals(tab, Active)) return;
        if (tab.IsAudio || tab.HasActiveDownload) return;
        try
        {
            tab.Core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            if (tab.Controller != null) tab.Controller.IsVisible = false;
            var ok = await tab.Core.TrySuspendAsync();
            tab.IsSuspended = ok;
            tab.LastSuspendUtc = DateTime.UtcNow;
            if (ok) TabUpdated?.Invoke(tab);
        }
        catch (Exception ex)
        {
            Log.Warn("挂起标签页失败: " + ex.Message);
        }
    }

    public async Task DiscardAsync(BrowserTab tab)
    {
        if (tab == null || !tab.HasWebView) return;
        if (ReferenceEquals(tab, Active) || tab.IsPrivate) return;
        if (tab.IsAudio || tab.HasActiveDownload) return;

        try
        {
            var y = await tab.Core.ExecuteScriptAsync("window.scrollY");
            if (double.TryParse((y ?? "").Trim(), out var parsed) && parsed > 0)
                tab.SavedScrollY = parsed;
        }
        catch { }

        var title = string.IsNullOrWhiteSpace(tab.Title) ? UrlHelper.Display(tab.Url) : tab.Title;
        tab.CloseWebView();
        tab.IsDiscarded = true;
        tab.IsLoading = false;
        tab.Title = title;
        _recentDiscard = true;
        TabUpdated?.Invoke(tab);
        Log.Info("标签页已休眠: " + tab.Url);
    }

    public async Task SuspendAllForMinimizeAsync()
    {
        if (!_settings.Current.MemorySaver || !_settings.Current.SuspendWhenMinimized) return;
        foreach (var tab in _tabs.ToList())
        {
            if (!tab.HasWebView || tab.IsAudio || tab.HasActiveDownload) continue;
            if (ReferenceEquals(tab, Active))
            {
                try { tab.Core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low; } catch { }
                continue;
            }
            await SuspendAsync(tab);
        }
        TrimWorkingSet();
    }

    public void ResumeAfterRestore()
    {
        foreach (var tab in _tabs)
        {
            if (!tab.HasWebView || !tab.IsSuspended) continue;
            try { tab.Core.Resume(); tab.IsSuspended = false; } catch { }
        }
        if (Active != null && Active.Controller != null)
        {
            try { Active.Controller.IsVisible = true; } catch { }
        }
        if (Active != null && Active.Core != null)
        {
            try { Active.Core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal; } catch { }
        }
    }

    [DllImport("psapi.dll")]
    private static extern int EmptyWorkingSet(IntPtr process);

    private DateTime _lastTrimUtc = DateTime.MinValue;

    public void TrimWorkingSet(bool force = false)
    {
        // Full GC + EmptyWorkingSet is expensive and can cause paging thrash.
        // Throttle to at most once per 30 seconds unless explicitly forced.
        if (!force && (DateTime.UtcNow - _lastTrimUtc).TotalSeconds < 30) return;
        _lastTrimUtc = DateTime.UtcNow;

        try
        {
            GC.Collect(2, GCCollectionMode.Optimized, false);
            EmptyWorkingSet(System.Diagnostics.Process.GetCurrentProcess().Handle);
            MemoryMeter.Invalidate();
        }
        catch { }
    }

    // ------------------------------------------------------------- downloads

    private void OnDownloadStarting(BrowserTab tab, CoreWebView2DownloadStartingEventArgs e, EventScope scope)
    {
        var settings = _settings.Current;
        var operation = e.DownloadOperation;

        string suggested;
        try { suggested = Path.GetFileName(operation.ResultFilePath); }
        catch { suggested = null; }
        if (string.IsNullOrWhiteSpace(suggested)) suggested = "下载文件";

        var folder = settings.EffectiveDownloadFolder;
        string targetPath;

        if (settings.AskDownloadLocation)
        {
            string chosen = null;
            var ok = false;
            void Ask()
            {
                using var dialog = new SaveFileDialog
                {
                    FileName = suggested,
                    Filter = "所有文件 (*.*)|*.*",
                    InitialDirectory = Directory.Exists(folder) ? folder : AppPaths.DefaultDownloadDir,
                    Title = "另存为",
                    RestoreDirectory = true,
                };
                if (dialog.ShowDialog(_container) == DialogResult.OK)
                {
                    chosen = dialog.FileName;
                    ok = true;
                }
            }

            if (_container.InvokeRequired)
                _container.Invoke((Action)Ask);
            else
                Ask();

            if (!ok || string.IsNullOrWhiteSpace(chosen))
            {
                e.Cancel = true;
                return;
            }
            targetPath = chosen;
        }
        else
        {
            targetPath = MakeUniquePath(folder, suggested);
        }

        try
        {
            e.ResultFilePath = targetPath;
            e.Handled = true;   // suppress WebView2's own download UI, we draw our own
        }
        catch (Exception ex)
        {
            Log.Warn("下载初始化失败: " + ex.Message);
            return;
        }

        var record = _downloads.Add(operation.Uri, Path.GetFileName(targetPath), targetPath);
        tab.HasActiveDownload = true;
        _liveDownloads[record.Id] = operation;

        // v5.6: a download link is still a navigation as far as the renderer is concerned.
        // When the response turns out to be a file, WebView2 aborts that navigation, which
        // arrives as NavigationCompleted(ConnectionAborted) and used to replace the page
        // with "无法访问此页面 / 连接被中断" even though the file was downloading fine.
        //
        // Only arm the flag here. The tab's own NavigationCompleted handler consumes it and
        // puts the tab back on LastCommittedUrl — no URI matching, no separate handler that
        // could lose the race with the generic one.
        tab.PendingDownloadUri = operation.Uri;
        tab.PendingDownloadUtc = DateTime.UtcNow;
        tab.LastDownloadStartUtc = DateTime.UtcNow;

        // Safety net for the inverted event order (the abort reported *before*
        // DownloadStarting): the tab already got the error page for this very download —
        // ShowErrorPage stamps it with tab.Url, which SourceChanged had already set to the
        // download URI. Undo it now.
        if (tab.InternalPage == "error" &&
            string.Equals(tab.Url, operation.Uri, StringComparison.OrdinalIgnoreCase))
        {
            string back = tab.LastCommittedUrl;
            if (!string.IsNullOrWhiteSpace(back) &&
                !string.Equals(back, operation.Uri, StringComparison.OrdinalIgnoreCase))
            {
                Post(() => { try { _ = NavigateAsync(tab, back); } catch { } });
            }
        }

        EventHandler<object> onBytes = (_, __) => UpdateDownload(record, operation, false);
        EventHandler<object> onState = (_, __) => UpdateDownload(record, operation, true);
        operation.BytesReceivedChanged += onBytes;
        operation.StateChanged += onState;
        scope?.Track(() => operation.BytesReceivedChanged -= onBytes);
        scope?.Track(() => operation.StateChanged -= onState);
        UpdateDownload(record, operation, true);
        DownloadChanged?.Invoke(record);
    }

    /// <summary>
    /// v5.6: cancel a running download. Returns false when there is no live operation for
    /// that record (already finished, or started in a previous run).
    /// </summary>
    public bool CancelDownload(string recordId)
    {
        if (string.IsNullOrWhiteSpace(recordId)) return false;
        if (!_liveDownloads.TryGetValue(recordId, out var operation)) return false;
        try
        {
            operation.Cancel();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("取消下载失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>v5.6: true while the record still has a cancellable operation.</summary>
    public bool CanCancelDownload(string recordId) =>
        !string.IsNullOrWhiteSpace(recordId) && _liveDownloads.ContainsKey(recordId);

    private void UpdateDownload(DownloadRecord record, CoreWebView2DownloadOperation operation, bool stateChanged)
    {
        if (record == null) return;
        try
        {
            record.Received = operation.BytesReceived;
            record.Total = (long)(operation.TotalBytesToReceive ?? 0);

            bool finished = false;
            if (stateChanged)
            {
                record.State = operation.State switch
                {
                    CoreWebView2DownloadState.InProgress => "running",
                    CoreWebView2DownloadState.Completed => "completed",
                    CoreWebView2DownloadState.Interrupted => "interrupted",
                    _ => record.State,
                };
                if (record.State == "completed")
                    record.Finished = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                finished = record.State != "running" && record.State != "paused";
            }

            if (finished)
            {
                // State transition: persist immediately.
                _downloads.Commit(record.Id, r =>
                {
                    r.Received = record.Received;
                    r.Total = record.Total;
                    r.State = record.State;
                    r.Finished = record.Finished;
                });
                foreach (var tab in _tabs) tab.HasActiveDownload = false;
                // v5.6: the operation is dead now, drop the handle so it cannot be cancelled
                // twice and does not keep the download alive.
                _liveDownloads.Remove(record.Id);
            }
            else
            {
                // Progress only: memory + throttled flush.
                _downloads.Update(record.Id, r =>
                {
                    r.Received = record.Received;
                    r.Total = record.Total;
                    r.State = record.State;
                    r.Finished = record.Finished;
                });
            }
            DownloadChanged?.Invoke(record);
        }
        catch { }
    }

    private static string MakeUniquePath(string folder, string fileName)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, fileName);
            if (!File.Exists(path)) return path;
            var stem = Path.GetFileNameWithoutExtension(fileName);
            var ext = Path.GetExtension(fileName);
            for (int i = 1; i < 1000; i++)
            {
                path = Path.Combine(folder, stem + " (" + i + ")" + ext);
                if (!File.Exists(path)) return path;
            }
            return Path.Combine(folder, Guid.NewGuid().ToString("N") + ext);
        }
        catch
        {
            return Path.Combine(folder, fileName);
        }
    }

    // ------------------------------------------------------------ utilities

    public bool CanReopenClosed => _closedUrls.Count > 0;

    private void RecordClosed(BrowserTab tab)
    {
        if (tab == null || string.IsNullOrWhiteSpace(tab.Url) || tab.IsPrivate) return;
        if (UrlHelper.IsInternal(tab.Url)) return;
        _closedUrls.Add(tab.Url);
        if (_closedUrls.Count > 20) _closedUrls.RemoveAt(0);
    }

    public string TakeReopenUrl()
    {
        if (_closedUrls.Count == 0) return null;
        var url = _closedUrls[_closedUrls.Count - 1];
        _closedUrls.RemoveAt(_closedUrls.Count - 1);
        return url;
    }

    public BrowserTab FindByUrl(string url)
    {
        var key = UrlHelper.NormalizeForCompare(url);
        return _tabs.FirstOrDefault(t => UrlHelper.NormalizeForCompare(t.Url) == key);
    }

    public void Dispose()
    {
        try { _memoryTimer.Stop(); _memoryTimer.Dispose(); } catch { }
        foreach (var tab in _tabs.ToList()) tab.Dispose();
        _tabs.Clear();
    }
}
