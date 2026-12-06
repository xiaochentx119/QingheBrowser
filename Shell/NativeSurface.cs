using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace Qinghe.Shell;

/// <summary>Win32 互操作：脏区刷新、DWM 同步、无边框窗口尺寸约束。</summary>
internal static class NativeSurface
{
    public const int WM_GETMINMAXINFO = 0x0024;
    public const int WM_DPICHANGED = 0x02E0;

    public const uint RDW_INVALIDATE = 0x0001;
    public const uint RDW_ERASE = 0x0004;
    public const uint RDW_FRAME = 0x0400;
    public const uint RDW_ALLCHILDREN = 0x0080;
    public const uint RDW_UPDATENOW = 0x0100;

    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;

    public const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MINMAXINFO
    {
        public POINT Reserved;
        public POINT MaxSize;
        public POINT MaxPosition;
        public POINT MinTrackSize;
        public POINT MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RedrawWindow(IntPtr hWnd, IntPtr rect, IntPtr region, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("dwmapi.dll")]
    public static extern int DwmFlush();

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hWnd);

    /// <summary>整窗（含所有子窗口）失效并立即重绘，用于清掉残留的旧帧。</summary>
    public static void InvalidateWholeWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero,
            RDW_INVALIDATE | RDW_ERASE | RDW_FRAME | RDW_ALLCHILDREN | RDW_UPDATENOW);
    }

    /// <summary>等待 DWM 合成一次，避免"刚改完尺寸就截图/重绘"导致的半帧。</summary>
    public static void FlushCompositor()
    {
        try { DwmFlush(); } catch { /* 无 DWM 的精简系统 */ }
    }

    /// <summary>
    /// 无边框窗口最大化时必须自己给 MONITORINFO 的 rcWork，否则 Windows 会按"带
    /// 1px 边框"的窗口计算，把窗口向上/向外撑出 8px —— 标题栏（标签栏）被裁掉、
    /// 底部多出一条旧帧，正是这个原因。
    /// </summary>
    public static void FixMaxTrackMetrics(IntPtr hwnd, IntPtr lParam, int minWidth, int minHeight)
    {
        if (lParam == IntPtr.Zero) return;
        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);

        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero)
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                // 相对显示器左上角的偏移，这样副屏、任务栏在左/上时也正确。
                mmi.MaxPosition.X = info.rcWork.Left - info.rcMonitor.Left;
                mmi.MaxPosition.Y = info.rcWork.Top - info.rcMonitor.Top;
                mmi.MaxSize.X = info.rcWork.Width;
                mmi.MaxSize.Y = info.rcWork.Height;
            }
        }

        if (minWidth > 0) mmi.MinTrackSize.X = Math.Max(mmi.MinTrackSize.X, minWidth);
        if (minHeight > 0) mmi.MinTrackSize.Y = Math.Max(mmi.MinTrackSize.Y, minHeight);

        Marshal.StructureToPtr(mmi, lParam, true);
    }
}

/// <summary>
/// 一个 WebView2 表面（每个标签一份）的尺寸 / 缩放 / 脏区同步器。
///
/// 处理三类宿主侧渲染残留：
///  1. 尺寸同步：Bounds 一律用宿主客户区的**物理像素**，并配合 BoundsMode=UseRawPixels，
///     避免 DIP 与像素混用在 125%/150%/200% 缩放下产生半像素、错位条带；
///  2. 缩放同步：显式指定 RasterizationScale = 窗口 DPI/96。让内核的 CSS 像素到
///     物理像素映射与 Win32 DPI 完全一致，否则内核按旧缩放渲染、右侧/底部留白；
///  3. 脏区刷新：深度同步时先隐藏再显示控制器（丢弃旧合成纹理），然后整窗
///     RedrawWindow(ALLCHILDREN|ERASE|FRAME|UPDATENOW) + DwmFlush()，保证旧帧被覆盖。
///
/// v5 修正：拖拽改窗口大小时只改 Bounds（浅同步），深度同步推迟到停止拖动 80ms 之后。
/// v4 对每个 WM_SIZE 都做深度同步，等于在拖拽过程中反复重建合成表面，与它自己的
/// 渲染修复说明互相矛盾，也是拖拽缩放卡顿的原因。
/// </summary>
internal sealed class WebViewSurface : IDisposable
{
    private const int ResizeSettleMs = 80;

    private readonly Control _host;
    private readonly Form _form;
    private CoreWebView2Controller _controller;
    private bool _syncQueued;
    private bool _pendingDeep;
    private float _lastScale;
    private Size _lastSize;
    private System.Windows.Forms.Timer _settleTimer;

    public WebViewSurface(Form form, Control host)
    {
        _form = form;
        _host = host;
        _host.Resize += OnHostResize;
        _form.DpiChangedAfterParent += OnDpiChanged;
        _form.DpiChanged += OnDpiChanged;
    }

    public bool IsAttached => _controller != null;

    public void Attach(CoreWebView2Controller controller)
    {
        _controller = controller;
        _lastScale = 0f;
        _lastSize = Size.Empty;

        try
        {
            // 物理像素语义：不随内核自己的缩放猜测，杜绝 DIP 换算误差。
            _controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
        }
        catch { /* 旧运行时没有该 API，退回默认 */ }

        ApplyRasterizationScale(force: true);
        Sync(deep: true);
    }

    public void Detach()
    {
        _controller = null;
        StopSettleTimer();
    }

    private float DpiScale
    {
        get
        {
            try
            {
                var dpi = NativeSurface.GetDpiForWindow(_form.Handle);
                if (dpi > 0) return dpi / 96f;
            }
            catch { }
            return _form.DeviceDpi / 96f;
        }
    }

    private void ApplyRasterizationScale(bool force)
    {
        if (_controller == null) return;
        var scale = DpiScale;
        if (!force && Math.Abs(scale - _lastScale) < 0.001f) return;
        _lastScale = scale;
        try { _controller.RasterizationScale = scale; } catch { }
    }

    private void OnHostResize(object sender, EventArgs e)
    {
        // 拖拽中只改 Bounds；停止拖动后再做一次深度同步。
        RequestSync(deep: false);
        RestartSettleTimer();
    }

    private void OnDpiChanged(object sender, EventArgs e) => RequestSync(deep: true);

    private void RestartSettleTimer()
    {
        if (_settleTimer == null)
        {
            _settleTimer = new System.Windows.Forms.Timer { Interval = ResizeSettleMs };
            _settleTimer.Tick += (_, __) =>
            {
                StopSettleTimer();
                RequestSync(deep: true);
            };
        }
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    private void StopSettleTimer()
    {
        try { _settleTimer?.Stop(); } catch { }
    }

    /// <summary>合并式请求：同一条消息循环里多次调用只会真正同步一次。</summary>
    public void RequestSync(bool deep)
    {
        if (_controller == null) return;
        _pendingDeep |= deep;
        if (_syncQueued) return;
        _syncQueued = true;

        if (_host.IsHandleCreated)
            _host.BeginInvoke(new Action(() => { _syncQueued = false; Sync(_pendingDeep); _pendingDeep = false; }));
        else
        {
            _syncQueued = false;
            Sync(deep);
        }
    }

    /// <summary>真正执行同步。deep=true 会丢弃旧合成纹理（切换标签/导航/暂停恢复时用）。</summary>
    public void Sync(bool deep)
    {
        if (_controller == null) return;
        if (_host == null || _host.IsDisposed || !_host.IsHandleCreated) return;

        var size = _host.ClientSize;
        if (size.Width <= 0 || size.Height <= 0) return;

        ApplyRasterizationScale(force: deep);

        var rect = new Rectangle(0, 0, size.Width, size.Height);
        bool sizeChanged = size != _lastSize;
        _lastSize = size;

        try
        {
            if (deep)
            {
                // 丢纹理：隐藏 → 换尺寸 → 显示。内核会重建整块 surface，
                // 旧的 GPU 纹理（也就是那道残余色块）随之释放。
                //
                // v5.2: the intermediate Bounds used to be `rect.Width - 1`, which made the
                // renderer rebuild its composition texture one pixel too narrow. The final
                // assignment could not always cover that column, leaving an undrawn white
                // strip down the right-hand side (very visible on the 关于 card). Both
                // assignments now use the same rectangle.
                _controller.IsVisible = false;
                _controller.Bounds = rect;
                _controller.IsVisible = true;
            }
            else
            {
                // 浅同步：只改 Bounds，不重建表面（拖拽缩放时走这条路）。
                _controller.Bounds = rect;
            }
        }
        catch { }

        // 清脏区：先刷宿主和窗体（含所有子窗口），再等一次 DWM 合成。
        if (_host.IsHandleCreated) NativeSurface.InvalidateWholeWindow(_host.Handle);
        if (_form.IsHandleCreated) NativeSurface.InvalidateWholeWindow(_form.Handle);
        if (deep) NativeSurface.FlushCompositor();
        _ = sizeChanged;
    }

    /// <summary>彻底重置（用户按需触发 / 遇到顽固残影时）。</summary>
    public void ResetHard()
    {
        if (_controller == null) return;
        try
        {
            _controller.IsVisible = false;
            _controller.Bounds = Rectangle.Empty;
        }
        catch { }
        _lastSize = Size.Empty;
        _lastScale = 0f;
        Sync(deep: true);
        if (_form.IsHandleCreated) NativeSurface.InvalidateWholeWindow(_form.Handle);
        NativeSurface.FlushCompositor();
    }

    public void Dispose()
    {
        try
        {
            _host.Resize -= OnHostResize;
            _form.DpiChangedAfterParent -= OnDpiChanged;
            _form.DpiChanged -= OnDpiChanged;
        }
        catch { }
        try { _settleTimer?.Dispose(); } catch { }
        _settleTimer = null;
        _controller = null;
    }
}
