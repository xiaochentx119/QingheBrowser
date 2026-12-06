using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Qinghe.Shell;

/// <summary>
/// v5 MD3 snackbar: the single place transient shell messages go.
///
/// v4 had a status bar that was force-hidden, yet more than twenty call sites still wrote
/// into it — so every "已复制地址" / "已休眠 3 个标签页" message went nowhere. v5 deletes the
/// status bar and routes all of those through this control instead.
///
/// It is an overlay, not a docked row: showing it must never resize the page (a docked bar
/// would reflow the document and shift the WebView2 surface every time a message appeared).
/// </summary>
internal sealed class Snackbar : Control
{
    private const int HeightPx = 48;       // MD3 snackbar height (single line)
    private const int RadiusPx = 8;        // MD3 snackbar corner radius
    private const int PadX = 16;
    private const int MaxWidthPx = 560;
    private const int MarginBottom = 16;

    private readonly System.Windows.Forms.Timer _timer;
    private string _message = "";
    private int _durationMs = 4000;

    public Theme Theme { get; set; } = Theme.Light;

    public Snackbar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TabStop = false;
        Visible = false;
        _timer = new System.Windows.Forms.Timer { Interval = _durationMs };
        _timer.Tick += (_, __) => Hide();
    }

    /// <summary>Shows a message for <paramref name="seconds"/>; a second call replaces the first.</summary>
    public void Show(string message, int seconds = 4)
    {
        if (string.IsNullOrWhiteSpace(message)) { Hide(); return; }

        _message = message.Trim();
        _durationMs = Math.Max(1, seconds) * 1000;
        _timer.Interval = _durationMs;
        _timer.Stop();

        LayoutSelf();
        Visible = true;
        BringToFront();
        Invalidate();
        _timer.Start();
    }

    public new void Hide()
    {
        _timer.Stop();
        if (Visible) Visible = false;
    }

    /// <summary>Call from the host's resize so the overlay stays centred and pinned.</summary>
    public void LayoutSelf()
    {
        var parent = Parent;
        if (parent == null) return;

        var font = Theme.WithSize(9.5f);
        int textWidth = TextRenderer.MeasureText(_message, font).Width;
        int width = Math.Min(Ui.Px(MaxWidthPx), textWidth + Ui.Px(PadX) * 2);
        width = Math.Max(Ui.Grid(160), width);

        int height = Ui.Grid(HeightPx);
        int x = (parent.ClientSize.Width - width) / 2;
        int y = parent.ClientSize.Height - height - Ui.Grid(MarginBottom);

        // Never let it poke outside the host.
        x = Math.Max(Ui.Grid(8), Math.Min(x, parent.ClientSize.Width - width - Ui.Grid(8)));
        y = Math.Max(Ui.Grid(8), y);

        Bounds = new Rectangle(x, y, width, height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        var rect = new Rectangle(0, 0, Width, Height);
        // MD3 inverse surface: the snackbar is the one element allowed to invert.
        using (var path = ChromeDraw.RoundedRect(rect, Ui.Grid(RadiusPx)))
        using (var fill = new SolidBrush(Theme.InverseSurface))
            g.FillPath(fill, path);

        TextRenderer.DrawText(g, _message, Theme.WithSize(9.5f),
            new Rectangle(Ui.Grid(PadX), 0, Width - Ui.Grid(PadX) * 2, Height),
            Theme.InverseOnSurface,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { _timer.Dispose(); } catch { } }
        base.Dispose(disposing);
    }
}
