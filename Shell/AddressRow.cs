using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Qinghe.Shell;

/// <summary>One row of the address-bar dropdown (history or bookmark match).</summary>
internal sealed class SuggestItem
{
    public string Title;
    public string Url;
    public string Kind;      // "历史" / "收藏" / "网址" / "搜索"
}

/// <summary>
/// v5 suggestion list: an MD3 surface-container popup with 8px corners, 4px item radius
/// and 48px rows. Still borderless and never-activating so typing is never interrupted.
/// </summary>
internal sealed class SuggestPopup : Form
{
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int CS_DROPSHADOW = 0x00020000;

    private readonly ListBox _list;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    public event Action<SuggestItem> Chosen;

    public SuggestPopup()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Padding = Padding.Empty;

        _list = new ListBox
        {
            BorderStyle = BorderStyle.None,
            DrawMode = DrawMode.OwnerDrawFixed,
            IntegralHeight = false,
            TabStop = false,
            Dock = DockStyle.Fill,
        };
        _list.DrawItem += OnDrawItem;
        _list.MouseClick += OnListMouseClick;
        _list.KeyDown += OnListKeyDown;
        Controls.Add(_list);
    }

    public Theme Theme { get; set; } = Theme.Light;
    public bool IsOpen { get; private set; }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE;
            cp.ClassStyle |= CS_DROPSHADOW;
            return cp;
        }
    }

    public void ShowItems(IReadOnlyList<SuggestItem> items, Rectangle anchorScreenRect, Theme theme)
    {
        Theme = theme;
        _list.BackColor = theme.SurfaceContainerLowest;
        _list.ForeColor = theme.OnSurface;
        _list.ItemHeight = Ui.Px(48);
        _list.Items.Clear();
        foreach (var item in items) _list.Items.Add(item);

        int width = anchorScreenRect.Width > 0 ? anchorScreenRect.Width : Ui.Px(400);
        int height = Math.Min(items.Count * _list.ItemHeight + Ui.Px(8), Ui.Px(336));

        _ = Handle;
        Bounds = new Rectangle(anchorScreenRect.Left, anchorScreenRect.Bottom + Ui.Px(4), width, height);
        ShowWindow(Handle, SW_SHOWNOACTIVATE);
        IsOpen = true;
        _list.SelectedIndex = items.Count > 0 ? 0 : -1;
        Invalidate(true);
    }

    public void HidePopup()
    {
        IsOpen = false;
        if (IsHandleCreated) ShowWindow(Handle, 0);
    }

    public void MoveSelection(int delta)
    {
        if (_list.Items.Count == 0) return;
        int index = _list.SelectedIndex + delta;
        if (index < 0) index = _list.Items.Count - 1;
        if (index >= _list.Items.Count) index = 0;
        _list.SelectedIndex = index;
        Invalidate();
    }

    public SuggestItem SelectedItem => _list.SelectedItem as SuggestItem;

    private void Commit()
    {
        if (_list.SelectedItem is SuggestItem item)
        {
            HidePopup();
            Chosen?.Invoke(item);
        }
    }

    private void OnListMouseClick(object sender, MouseEventArgs e)
    {
        int index = _list.IndexFromPoint(e.Location);
        if (index >= 0) { _list.SelectedIndex = index; Commit(); }
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter) { Commit(); e.Handled = true; }
        else if (e.KeyCode == Keys.Escape) { HidePopup(); e.Handled = true; }
    }

    private void OnDrawItem(object sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _list.Items.Count) return;
        if (!(_list.Items[e.Index] is SuggestItem item)) return;

        bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using (var brush = new SolidBrush(Theme.SurfaceContainerLowest))
            g.FillRectangle(brush, e.Bounds);

        if (selected)
        {
            // MD3: the selected row is a secondary-container pill, not a full-bleed band.
            var pill = Rectangle.Inflate(e.Bounds, -Ui.Px(4), -Ui.Px(2));
            ChromeDraw.FillRounded(g, pill, Ui.Px(8), Theme.SecondaryContainer);
        }

        int pad = Ui.Px(16);
        var titleFont = Theme.WithSize(9f);
        var kindFont = Theme.WithSize(8f);
        var kindWidth = TextRenderer.MeasureText(item.Kind ?? "", kindFont).Width + Ui.Px(16);

        var textRect = new Rectangle(e.Bounds.Left + pad, e.Bounds.Top,
            Math.Max(0, e.Bounds.Width - pad * 2 - kindWidth), e.Bounds.Height);
        TextRenderer.DrawText(g, item.Title, titleFont, textRect, Theme.OnSurface,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        TextRenderer.DrawText(g, item.Kind ?? "", kindFont,
            new Rectangle(e.Bounds.Right - kindWidth - pad + Ui.Px(8), e.Bounds.Top, kindWidth, e.Bounds.Height),
            Theme.OnSurfaceVariant,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPrefix);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        HidePopup();
    }
}

/// <summary>
/// v5 address bar: one MD3 filled pill (40px tall, full radius) holding the search glyph,
/// the URL and the bookmark star **inside** the pill.
///
/// v4 rendered the star as a separate grey square sitting to the right of the pill, which
/// is exactly what the v5 guide asks to fix. Everything is now vertically centred inside
/// one container with fixed 12px inner padding.
/// </summary>
internal sealed class AddressRow : Control
{
    // ---- design constants (96 DPI px, multiples of 4) ---------------------
    private const int PillHeight = 40;
    private const int PillRadius = 20;     // full radius
    private const int InnerPad = 12;       // left / right padding inside the pill
    private const int GlyphSize = 20;
    private const int StarHit = 32;        // star hit area inside the pill

    private Rectangle _pill;
    private Rectangle _starRect;
    private bool _focused;
    private bool _hoverStar;
    private bool _suppressSuggest;
    private bool _starred;
    private string _lastCommitted = "";

    public TextBox AddressBox { get; }

    public Theme Theme { get; set; } = Theme.Light;
    public Func<string, IReadOnlyList<SuggestItem>> SuggestProvider { get; set; }
    public event Action<string> NavigateRequested;
    public event Action StarClicked;

    private readonly SuggestPopup _popup;

    public AddressRow()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = Ui.Px(48);

        AddressBox = new TextBox
        {
            BorderStyle = BorderStyle.None,
            AutoSize = false,
            HideSelection = false,
        };
        AddressBox.KeyDown += OnAddressKeyDown;
        AddressBox.TextChanged += OnAddressTextChanged;
        AddressBox.GotFocus += (_, __) => { _focused = true; _lastCommitted = AddressBox.Text; Invalidate(); };
        AddressBox.LostFocus += (_, __) => { _focused = false; Invalidate(); };
        AddressBox.MouseDown += (_, __) => HidePopup();

        Controls.Add(AddressBox);

        _popup = new SuggestPopup();
        _popup.Chosen += item =>
        {
            if (item == null) return;
            _suppressSuggest = true;
            AddressBox.Text = item.Url;
            _suppressSuggest = false;
            AddressBox.SelectionStart = AddressBox.TextLength;
            NavigateRequested?.Invoke(item.Url);
            FocusAddress();
        };
    }

    public void ApplyTheme(Theme theme)
    {
        Theme = theme;
        AddressBox.Font = theme.WithSize(9.5f);
        AddressBox.BackColor = theme.FieldBack;
        AddressBox.ForeColor = theme.FieldText;
        _popup.Theme = theme;
        PerformLayout();
        Invalidate();
    }

    public void SetAddress(string text)
    {
        if (AddressBox.Focused && AddressBox.Text == text) return;
        _suppressSuggest = true;
        AddressBox.Text = text ?? "";
        AddressBox.SelectionStart = AddressBox.TextLength;
        _suppressSuggest = false;
        AddressBox.Invalidate();
    }

    /// <summary>Reflects whether the current page is already bookmarked.</summary>
    public void SetStarred(bool starred)
    {
        if (_starred == starred) return;
        _starred = starred;
        Invalidate();
    }

    public void FocusAddress(bool selectAll = true)
    {
        AddressBox.Focus();
        if (selectAll) AddressBox.SelectAll();
        else AddressBox.SelectionStart = AddressBox.TextLength;
    }

    public void FocusSearch() => FocusAddress();

    public void HidePopup() => _popup.HidePopup();

    private void CommitAddress()
    {
        var text = AddressBox.Text.Trim();
        if (text.Length == 0) return;
        HidePopup();
        _lastCommitted = text;
        NavigateRequested?.Invoke(text);
    }

    private void OnAddressKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Enter:
                e.SuppressKeyPress = true;
                CommitAddress();
                break;
            case Keys.Escape:
                e.SuppressKeyPress = true;
                if (_popup.IsOpen) { HidePopup(); break; }
                SetAddress(_lastCommitted);
                HidePopup();
                break;
            case Keys.Down:
                e.SuppressKeyPress = true;
                if (_popup.IsOpen) _popup.MoveSelection(1);
                else ShowSuggestions(AddressBox.Text, force: true);
                break;
            case Keys.Up:
                e.SuppressKeyPress = true;
                if (_popup.IsOpen) _popup.MoveSelection(-1);
                break;
            case Keys.Tab:
                if (_popup.IsOpen && _popup.SelectedItem != null)
                {
                    e.SuppressKeyPress = true;
                    var item = _popup.SelectedItem;
                    HidePopup();
                    SetAddress(item.Url);
                }
                break;
        }
    }

    private void OnAddressTextChanged(object sender, EventArgs e)
    {
        if (_suppressSuggest) return;
        ShowSuggestions(AddressBox.Text, false);
    }

    private void ShowSuggestions(string text, bool force)
    {
        if (SuggestProvider == null) return;
        if (!force && (text == null || text.Trim().Length < 2)) { HidePopup(); return; }

        IReadOnlyList<SuggestItem> items;
        try { items = SuggestProvider(text ?? ""); }
        catch { return; }
        if (items == null || items.Count == 0) { HidePopup(); return; }

        var anchor = new Rectangle(PointToScreen(new Point(_pill.Left, _pill.Bottom)),
            new Size(_pill.Width, 0));
        _popup.ShowItems(items, anchor, Theme);
        if (!AddressBox.Focused) AddressBox.Focus();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (AddressBox == null || Width <= 0 || Height <= 0) return;

        int pillH = Ui.Px(PillHeight);
        int marginX = Ui.Px(4);
        _pill = new Rectangle(marginX, (Height - pillH) / 2,
            Math.Max(Ui.Px(120), Width - marginX * 2), pillH);

        int glyph = Ui.Px(GlyphSize);
        int pad = Ui.Px(InnerPad);
        int starHit = Ui.Px(StarHit);

        // The star lives INSIDE the pill, right-aligned with the same inner padding as
        // the search glyph on the left.
        _starRect = new Rectangle(_pill.Right - pad - starHit,
            _pill.Top + (_pill.Height - starHit) / 2, starHit, starHit);

        int textLeft = _pill.Left + pad + glyph + Ui.Px(8);
        int textWidth = Math.Max(Ui.Px(24), _starRect.Left - Ui.Px(4) - textLeft);
        int boxHeight = AddressBox.PreferredHeight;
        AddressBox.Bounds = new Rectangle(textLeft, _pill.Top + (_pill.Height - boxHeight) / 2,
            textWidth, boxHeight);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        OnLayout(null);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var theme = Theme;
        g.Clear(theme.ToolbarBack);

        if (_pill.IsEmpty) return;

        // MD3 filled field: surface-container-high, no border until focused.
        using var path = ChromeDraw.RoundedRect(_pill, Ui.Px(PillRadius));
        using (var fill = new SolidBrush(theme.FieldBack))
            g.FillPath(fill, path);

        if (_focused)
        {
            // MD3 focus indicator: 2px primary outline.
            using var pen = new Pen(theme.Primary, Math.Max(1.5f, Ui.Scale * 2f));
            g.DrawPath(pen, path);
        }

        int iconPx = Ui.Px(GlyphSize);
        var lens = Icons.Get("search", iconPx, theme.OnSurfaceVariant);
        g.DrawImage(lens,
            _pill.Left + Ui.Px(InnerPad),
            _pill.Top + (_pill.Height - iconPx) / 2,
            iconPx, iconPx);

        // Bookmark star, inside the pill. Filled when the page is already bookmarked.
        if (_hoverStar)
            ChromeDraw.FillRounded(g, _starRect, _starRect.Height / 2, theme.SurfaceContainerHighest);

        int starPx = Ui.Px(GlyphSize);
        var star = Icons.Get("star", starPx,
            _starred ? theme.Primary : theme.OnSurfaceVariant, filled: _starred);
        g.DrawImage(star,
            _starRect.X + (_starRect.Width - starPx) / 2,
            _starRect.Y + (_starRect.Height - starPx) / 2,
            starPx, starPx);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        bool hover = _starRect.Contains(e.Location);
        if (hover != _hoverStar)
        {
            _hoverStar = hover;
            Cursor = hover ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (_hoverStar)
        {
            _hoverStar = false;
            Cursor = Cursors.Default;
            Invalidate();
        }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && _starRect.Contains(e.Location))
        {
            StarClicked?.Invoke();
            return;
        }
        base.OnMouseDown(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { _popup.Dispose(); } catch { } }
        base.Dispose(disposing);
    }
}
