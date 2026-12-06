using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Qinghe.Core;

namespace Qinghe.Shell;

/// <summary>
/// v5 download flyout: an MD3 surface popup anchored under the toolbar download button.
///
/// v4 problems this replaces:
///   · the popup was TopMost, so it floated above every other app;
///   · it never closed when you clicked elsewhere (NOACTIVATE + empty OnDeactivate);
///   · its height used hard-coded pixels while the rows were DPI-scaled, so at 125%/150%
///     the text overflowed and the icons overlapped;
///   · "打开下载文件夹" silently did nothing when the first record had no path.
///
/// v5 computes every dimension through Ui.Px, is not TopMost, hides on deactivate, and
/// opens the configured download folder when there is no record to point at.
/// </summary>
internal sealed class DownloadFlyout : Form
{
    private const int SW_SHOWNOACTIVATE = 4;
    private const int CS_DROPSHADOW = 0x00020000;

    // ---- design constants (96 DPI px, multiples of 4) ---------------------
    // Named WidthPx, not Width: a const called Width would hide Form.Width inside this
    // class, and the paint code would then lay out against 380 *design* pixels while the
    // window itself is 380 *scaled* pixels — which is exactly the DPI bug v4 had.
    private const int WidthPx = 380;
    private const int HeaderHeight = 56;
    private const int RowHeight = 64;
    private const int FooterHeight = 52;
    private const int MaxRows = 5;
    private const int Radius = 16;

    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private readonly DownloadStore _downloads;
    private Theme _theme = Theme.Light;
    private readonly List<Rectangle> _rowRects = new();
    private readonly List<DownloadRecord> _rows = new();
    private readonly List<Rectangle> _stopRects = new();
    private Rectangle _closeRect;
    private Rectangle _folderRect;
    private Rectangle _allRect;
    private int _hoverRow = -1;
    private int _hoverStop = -1;
    private bool _hoverClose, _hoverFolder, _hoverAll;
    /// <summary>v5.5: when the flyout was last opened, for the deactivate grace period.</summary>
    private DateTime _openedAt = DateTime.MinValue;

    public event Action ShowAllRequested;
    /// <summary>v5.6: raised with the record id when the user clicks a row's stop button.</summary>
    public event Action<string> StopRequested;
    /// <summary>v5.6: lets the flyout ask whether a record can still be cancelled.</summary>
    public Func<string, bool> CanStop;

    private readonly Action _onDownloadsChanged;

    public DownloadFlyout(DownloadStore downloads)
    {
        _downloads = downloads;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = false;              // v5.5: only raised while shown, see ShowAt
        Padding = Padding.Empty;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _onDownloadsChanged = () => { if (IsOpen) SafeInvalidate(); };
        _downloads.Changed += _onDownloadsChanged;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= CS_DROPSHADOW;
            return cp;
        }
    }

    public bool IsOpen { get; private set; }

    public void ApplyTheme(Theme theme)
    {
        _theme = theme;
        SafeInvalidate();
    }

    private void SafeInvalidate()
    {
        if (IsHandleCreated && !IsDisposed)
        {
            try { BeginInvoke(new Action(Invalidate)); } catch { }
        }
    }

    /// <summary>Show the flyout anchored below a screen rectangle (the toolbar button).</summary>
    public void ShowAt(Rectangle anchorScreen)
    {
        if (anchorScreen.IsEmpty) return;

        var items = _downloads.All.Take(MaxRows).ToList();
        int rows = Math.Max(1, items.Count);

        int width = Ui.Px(WidthPx);
        int height = Ui.Px(HeaderHeight + rows * RowHeight + FooterHeight);
        int x = anchorScreen.Right - width;
        int y = anchorScreen.Bottom + Ui.Px(4);

        var screen = Screen.FromRectangle(anchorScreen).WorkingArea;
        if (x < screen.Left) x = screen.Left;
        if (x + width > screen.Right) x = screen.Right - width;
        if (y + height > screen.Bottom) y = anchorScreen.Top - height - Ui.Px(4);
        if (y < screen.Top) y = screen.Top;

        Bounds = new Rectangle(x, y, width, height);
        IsOpen = true;
        if (!IsHandleCreated) CreateHandle();
        // v5.6: clip the window itself to the same rounded shape OnPaint fills. v5 only
        // filled a rounded path inside a rectangular window, so all four corners showed
        // the square window edge outside the stroke.
        ApplyRoundedRegion(width, height);
        // v5.5: show it as a normal owned popup. v5 combined WS_EX_NOACTIVATE with an
        // OnDeactivate handler and TopMost=false, so the window never took focus yet still
        // got hidden the moment the main window was active — clicking the download button
        // appeared to do nothing at all.
        ShowWindow(Handle, SW_SHOWNOACTIVATE);
        try { TopMost = true; } catch { }
        // Ignore deactivation for a moment: when the flyout opens because a download just
        // started, the WebView2 still holds focus and would close it again immediately.
        _openedAt = DateTime.UtcNow;
        Invalidate();
    }

    private void ApplyRoundedRegion(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        try
        {
            using var path = ChromeDraw.RoundedRect(
                new Rectangle(0, 0, width, height), Ui.Px(Radius));
            var old = Region;
            Region = new Region(path);
            old?.Dispose();
        }
        catch { }
    }

    public void HideFlyout()
    {
        if (!IsOpen) return;
        IsOpen = false;
        if (IsHandleCreated)
        {
            try { TopMost = false; } catch { }
            try { ShowWindow(Handle, 0); } catch { }
        }
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        // v5: clicking anywhere else closes the flyout, like Edge.
        // v5.5: only when it really lost focus to another window, and not within the grace
        // period right after opening (WebView2 still owns focus at that moment).
        if ((DateTime.UtcNow - _openedAt).TotalMilliseconds < 400) return;
        HideFlyout();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        int w = ClientSize.Width;
        var rect = new Rectangle(0, 0, w, ClientSize.Height);

        int radius = Ui.Px(Radius);
        using (var path = ChromeDraw.RoundedRect(rect, radius))
        using (var bg = new SolidBrush(_theme.SurfaceContainerLowest))
            g.FillPath(bg, path);

        // Header
        int headerH = Ui.Px(HeaderHeight);
        TextRenderer.DrawText(g, "下载内容", _theme.WithSize(11f, bold: true),
            new Rectangle(Ui.Px(20), 0, w - Ui.Px(72), headerH),
            _theme.OnSurface, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);

        int hit = Ui.Px(36);
        _closeRect = new Rectangle(w - Ui.Px(12) - hit, (headerH - hit) / 2, hit, hit);
        if (_hoverClose)
            ChromeDraw.FillRounded(g, _closeRect, hit / 2, _theme.SurfaceContainerHigh);
        int glyph = Ui.Px(20);
        var close = Icons.Get("close", glyph, _theme.OnSurfaceVariant);
        g.DrawImage(close,
            _closeRect.X + (_closeRect.Width - glyph) / 2,
            _closeRect.Y + (_closeRect.Height - glyph) / 2, glyph, glyph);

        // Rows
        _rowRects.Clear();
        _rows.Clear();
        _stopRects.Clear();
        var items = _downloads.All.Take(MaxRows).ToList();
        _rows.AddRange(items);

        int rowH = Ui.Px(RowHeight);
        int y = headerH;
        for (int i = 0; i < items.Count; i++)
        {
            var row = new Rectangle(0, y, w, rowH);
            _rowRects.Add(row);
            if (i == _hoverRow)
                ChromeDraw.FillRounded(g, Rectangle.Inflate(row, -Ui.Px(8), -Ui.Px(4)),
                    Ui.Px(12), _theme.SurfaceContainerHigh);
            DrawRow(g, items[i], row, w, i);
            y += rowH;
        }

        if (items.Count == 0)
        {
            TextRenderer.DrawText(g, "还没有下载", _theme.WithSize(9.5f),
                new Rectangle(0, headerH, w, rowH), _theme.OnSurfaceVariant,
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
            y += rowH;
        }

        // Footer: two MD3 text buttons.
        int footerH = Ui.Px(FooterHeight);
        int footerTop = ClientSize.Height - footerH;
        int btnH = Ui.Px(36);
        int btnY = footerTop + (footerH - btnH) / 2;

        _folderRect = new Rectangle(Ui.Px(12), btnY, Ui.Px(148), btnH);
        _allRect = new Rectangle(w - Ui.Px(12) - Ui.Px(148), btnY, Ui.Px(148), btnH);
        DrawTextButton(g, "打开下载文件夹", _folderRect, _hoverFolder);
        DrawTextButton(g, "查看全部下载", _allRect, _hoverAll);
    }

    private void DrawRow(Graphics g, DownloadRecord item, Rectangle row, int w, int index)
    {
        int tile = Ui.Px(40);
        int ix = row.X + Ui.Px(16);
        int iy = row.Y + (row.Height - tile) / 2;

        // MD3 tonal icon container instead of v4's saturated accent square.
        ChromeDraw.FillRounded(g, new Rectangle(ix, iy, tile, tile), Ui.Px(12), _theme.SecondaryContainer);
        int glyph = Ui.Px(20);
        var dl = Icons.Get("download", glyph, _theme.OnSecondaryContainer);
        g.DrawImage(dl, ix + (tile - glyph) / 2, iy + (tile - glyph) / 2, glyph, glyph);

        // v5.6: a stop button on every row that still has a live download operation.
        bool canStop = (item.State == "running" || item.State == "paused") &&
                       (CanStop == null || CanStop(item.Id));
        int stopHit = Ui.Px(32);
        var stopRect = new Rectangle(row.Right - Ui.Px(12) - stopHit,
            row.Y + (row.Height - stopHit) / 2, stopHit, stopHit);
        _stopRects.Add(canStop ? stopRect : Rectangle.Empty);

        if (canStop)
        {
            if (_hoverStop == index)
                ChromeDraw.FillRounded(g, stopRect, stopHit / 2, _theme.SurfaceContainerHighest);
            int sg = Ui.Px(18);
            var stopIcon = Icons.Get("close", sg, _theme.OnSurfaceVariant);
            g.DrawImage(stopIcon,
                stopRect.X + (stopRect.Width - sg) / 2,
                stopRect.Y + (stopRect.Height - sg) / 2, sg, sg);
        }

        int tx = ix + tile + Ui.Px(12);
        int rightReserve = canStop ? stopHit + Ui.Px(8) : Ui.Px(16);
        int tw = Math.Max(0, w - tx - rightReserve);

        var name = string.IsNullOrWhiteSpace(item.FileName) ? item.Url : item.FileName;
        TextRenderer.DrawText(g, name, _theme.WithSize(9.5f),
            new Rectangle(tx, row.Y + Ui.Px(12), tw, Ui.Px(20)),
            _theme.OnSurface,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        string state = item.State switch
        {
            "completed" => "已完成",
            "interrupted" => "已中断",
            "cancelled" => "已取消",
            "paused" => "已暂停",
            _ => "下载中",
        };
        TextRenderer.DrawText(g, state + " · " + item.DisplaySize, _theme.WithSize(8.5f),
            new Rectangle(tx, row.Y + Ui.Px(32), tw, Ui.Px(16)),
            _theme.OnSurfaceVariant,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        // MD3 linear progress indicator, 4px tall with a full radius.
        if (item.State == "running" || item.State == "paused")
        {
            int barH = Ui.Px(4);
            int barY = row.Bottom - Ui.Px(12);
            var track = new Rectangle(tx, barY, tw, barH);
            ChromeDraw.FillRounded(g, track, barH / 2, _theme.SurfaceContainerHighest);
            int fill = Math.Max(barH, (int)(tw * item.Percent / 100.0));
            ChromeDraw.FillRounded(g, new Rectangle(tx, barY, fill, barH), barH / 2, _theme.Primary);
        }
    }

    private void DrawTextButton(Graphics g, string text, Rectangle r, bool hover)
    {
        if (hover)
            ChromeDraw.FillRounded(g, r, r.Height / 2, _theme.SurfaceContainerHigh);
        TextRenderer.DrawText(g, text, _theme.WithSize(9f), r, _theme.Primary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int row = -1;
        for (int i = 0; i < _rowRects.Count; i++)
            if (_rowRects[i].Contains(e.Location)) { row = i; break; }
        int stop = -1;
        for (int i = 0; i < _stopRects.Count; i++)
            if (!_stopRects[i].IsEmpty && _stopRects[i].Contains(e.Location)) { stop = i; break; }
        bool hc = _closeRect.Contains(e.Location);
        bool hf = _folderRect.Contains(e.Location);
        bool ha = _allRect.Contains(e.Location);
        if (row != _hoverRow || stop != _hoverStop || hc != _hoverClose ||
            hf != _hoverFolder || ha != _hoverAll)
        {
            _hoverRow = row; _hoverStop = stop;
            _hoverClose = hc; _hoverFolder = hf; _hoverAll = ha;
            Cursor = (row >= 0 || stop >= 0 || hc || hf || ha) ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hoverRow = -1; _hoverStop = -1;
        _hoverClose = _hoverFolder = _hoverAll = false;
        Cursor = Cursors.Default;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) { base.OnMouseDown(e); return; }
        if (_closeRect.Contains(e.Location)) { HideFlyout(); return; }
        if (_allRect.Contains(e.Location)) { HideFlyout(); ShowAllRequested?.Invoke(); return; }
        if (_folderRect.Contains(e.Location)) { OpenFolder(); return; }

        // v5.6: stop must win over "open the file", so check it before the row hit test.
        for (int i = 0; i < _stopRects.Count; i++)
        {
            if (!_stopRects[i].IsEmpty && _stopRects[i].Contains(e.Location))
            {
                if (i < _rows.Count) StopRequested?.Invoke(_rows[i].Id);
                return;
            }
        }

        for (int i = 0; i < _rowRects.Count; i++)
        {
            if (_rowRects[i].Contains(e.Location))
            {
                if (i < _rows.Count) OpenItem(_rows[i]);
                return;
            }
        }
        base.OnMouseDown(e);
    }

    private void OpenItem(DownloadRecord item)
    {
        if (item == null || item.State != "completed") return;
        try
        {
            if (File.Exists(item.Path)) OpenInShell(item.Path);
        }
        catch (Exception ex) { Log.Warn("打开下载文件失败: " + ex.Message); }
    }

    /// <summary>
    /// v5: opens the folder that actually holds the downloads. v4 read the first record's
    /// path, returned early when there was none, and did nothing at all when the record
    /// had been moved or deleted — which is why the button looked broken.
    /// </summary>
    private void OpenFolder()
    {
        try
        {
            var folder = _downloads.All
                .Select(d => SafeDirectoryOf(d.Path))
                .FirstOrDefault(d => !string.IsNullOrEmpty(d) && Directory.Exists(d));

            if (string.IsNullOrEmpty(folder))
                folder = AppPaths.DefaultDownloadDir;

            if (Directory.Exists(folder))
                OpenInShell(folder);
            else
                Log.Warn("下载目录不存在: " + folder);
        }
        catch (Exception ex) { Log.Warn("打开下载文件夹失败: " + ex.Message); }
    }

    private static string SafeDirectoryOf(string path)
    {
        try { return string.IsNullOrWhiteSpace(path) ? null : Path.GetDirectoryName(path); }
        catch { return null; }
    }

    /// <summary>Shell-open a file or folder, with explorer.exe as a fallback.</summary>
    private static void OpenInShell(string target)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true,
            });
            return;
        }
        catch { /* fall through to explorer */ }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + target + "\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex) { Log.Warn("打开路径失败: " + ex.Message); }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) HideFlyout();
        base.OnKeyDown(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _downloads.Changed -= _onDownloadsChanged; } catch { }
        }
        base.Dispose(disposing);
    }
}
