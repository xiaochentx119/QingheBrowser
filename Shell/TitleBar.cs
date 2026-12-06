using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Qinghe.Shell;

/// <summary>Minimize / maximize / close button for the custom (borderless) title bar.</summary>
internal sealed class WindowButton : Control
{
    public enum Kind { Minimize, Maximize, Restore, Close }

    private bool _hover;

    public Kind Type { get; set; } = Kind.Minimize;

    public WindowButton()
    {
        // v5.1: Opaque stops WinForms from erasing the control with the parent's background
        // before OnPaint runs. Without it each button repainted a 1px strip of the toolbar
        // surface along its edge, which showed up as a white vertical line between the
        // minimize / maximize / close buttons.
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.Opaque, true);
        Cursor = Cursors.Hand;
        TabStop = false;
    }

    private Theme _theme = Theme.Light;

    public Theme Theme
    {
        get => _theme;
        set { _theme = value; BackColor = value.TabStripBack; }
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    // v5.1: nothing to erase — OnPaint fills the whole client area. Erasing here is what
    // produced the white seams between the window buttons.
    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = ClientRectangle;
        bool close = Type == Kind.Close;

        // MD3: the close button uses the error role on hover, the others a state layer.
        var back = _hover
            ? (close ? Theme.Error : Theme.TabStripHover)
            : Theme.TabStripBack;
        using (var brush = new SolidBrush(back))
            g.FillRectangle(brush, r);

        var ink = _hover && close ? Theme.OnError : Theme.TabStripOn;
        int cx = r.Width / 2, cy = r.Height / 2;
        int s = Ui.Px(5);

        using var pen = new Pen(ink, Math.Max(1f, Ui.Scale * 1.2f))
        { StartCap = LineCap.Round, EndCap = LineCap.Round };
        switch (Type)
        {
            case Kind.Minimize:
                g.DrawLine(pen, cx - s, cy, cx + s, cy);
                break;
            case Kind.Maximize:
                g.DrawRectangle(pen, cx - s, cy - s, s * 2, s * 2);
                break;
            case Kind.Restore:
                g.DrawRectangle(pen, cx - s + 2, cy - s + 2, s * 2 - 4, s * 2 - 4);
                g.DrawLine(pen, cx - s, cy - s + 2, cx - s, cy - s);
                g.DrawLine(pen, cx - s, cy - s, cx + s - 2, cy - s);
                g.DrawLine(pen, cx + s - 2, cy - s, cx + s - 2, cy + s - 2);
                break;
            case Kind.Close:
                g.DrawLine(pen, cx - s, cy - s, cx + s, cy + s);
                g.DrawLine(pen, cx + s, cy - s, cx - s, cy + s);
                break;
        }
    }
}

/// <summary>
/// v5 top band: tab strip plus window controls. 40px tall, no rule line underneath —
/// the toolbar row below uses a different surface, which is what separates them.
///
/// The window is borderless, so this row also supplies dragging and double-click-to-maximize.
/// </summary>
internal sealed class TitleBar : Panel
{
    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 2;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    // ---- design constants (96 DPI px, multiples of 4) ---------------------
    private const int BandHeight = 40;
    private const int WindowButtonWidth = 48;
    private const int ActionsSize = 32;    // "all tabs" chevron hit area

    private readonly WindowButton _minimize;
    private readonly WindowButton _maximize;
    private readonly WindowButton _close;
    private readonly IconButton _tabActions;

    public TabStrip Tabs { get; }
    public Theme Theme { get; set; } = Theme.Light;

    public event Action TabActionsRequested;
    public event Action MinimizeRequested;
    public event Action MaximizeRequested;
    public event Action CloseRequested;

    public bool IsMaximized { get; set; }

    public TitleBar(Theme theme)
    {
        Theme = theme;
        DoubleBuffered = true;
        Height = Ui.Px(BandHeight);

        Tabs = new TabStrip { Theme = theme };

        // The "all tabs" chevron reuses the shared icon button so it is pixel-identical
        // to every other icon button in the chrome.
        _tabActions = new IconButton
        {
            Theme = theme,
            Icon = "chevron-down",
            Tooltip = "所有标签页",
            Surface = theme.TabStripBack,
            HoverSurface = theme.TabStripHover,
        };
        _tabActions.Clicked += () => TabActionsRequested?.Invoke();

        _minimize = new WindowButton { Type = WindowButton.Kind.Minimize, Theme = theme };
        _maximize = new WindowButton { Type = WindowButton.Kind.Maximize, Theme = theme };
        _close = new WindowButton { Type = WindowButton.Kind.Close, Theme = theme };
        _minimize.Click += (_, __) => MinimizeRequested?.Invoke();
        _maximize.Click += (_, __) => MaximizeRequested?.Invoke();
        _close.Click += (_, __) => CloseRequested?.Invoke();

        Controls.Add(Tabs);
        Controls.Add(_tabActions);
        Controls.Add(_minimize);
        Controls.Add(_maximize);
        Controls.Add(_close);

        SetStyle(ControlStyles.ResizeRedraw, true);
    }

    /// <summary>Starts a native window drag (used by the empty part of the tab strip).</summary>
    public void BeginDrag()
    {
        var form = FindForm();
        if (form == null) return;
        ReleaseCapture();
        SendMessage(form.Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (Tabs == null || _minimize == null || _maximize == null || _close == null || _tabActions == null)
            return;

        int w = ClientSize.Width;
        int h = Height;
        int buttonWidth = Ui.Px(WindowButtonWidth);
        int right = w;

        _close.Bounds = new Rectangle(right - buttonWidth, 0, buttonWidth, h);
        right -= buttonWidth;
        _maximize.Bounds = new Rectangle(right - buttonWidth, 0, buttonWidth, h);
        right -= buttonWidth;
        _minimize.Bounds = new Rectangle(right - buttonWidth, 0, buttonWidth, h);
        right -= buttonWidth;

        int actions = Ui.Px(ActionsSize);
        _tabActions.Bounds = new Rectangle(Ui.Px(4), (h - actions) / 2, actions, actions);

        int tabsLeft = _tabActions.Right;
        Tabs.Bounds = new Rectangle(tabsLeft, 0, Math.Max(0, right - tabsLeft), h);
        Tabs.BringToFront();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using var back = new SolidBrush(Theme.TabStripBack);
        e.Graphics.FillRectangle(back, ClientRectangle);
    }

    public void ApplyTheme(Theme theme, bool maximized)
    {
        Theme = theme;
        IsMaximized = maximized;
        Tabs.ApplyTheme(theme);
        _tabActions.Theme = theme;
        _tabActions.Surface = theme.TabStripBack;
        _tabActions.HoverSurface = theme.TabStripHover;
        _minimize.Theme = theme;
        _maximize.Theme = theme;
        _close.Theme = theme;
        _maximize.Type = maximized ? WindowButton.Kind.Restore : WindowButton.Kind.Maximize;
        PerformLayout();
        Invalidate(true);
    }
}
