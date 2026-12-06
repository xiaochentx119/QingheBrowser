using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Qinghe.Shell;

/// <summary>
/// v5 context-menu renderer: MD3 surface-container popup, 8px item radius, a
/// secondary-container highlight instead of v4's saturated accent band.
/// </summary>
internal sealed class Md3MenuRenderer : ToolStripProfessionalRenderer
{
    private readonly Theme _theme;

    public Md3MenuRenderer(Theme theme) : base(new Table(theme))
    {
        _theme = theme;
        RoundedEdges = true;
    }

    private sealed class Table : ProfessionalColorTable
    {
        private readonly Theme _theme;
        public Table(Theme theme) => _theme = theme;

        public override Color MenuItemSelected => _theme.SecondaryContainer;
        public override Color MenuItemSelectedGradientBegin => _theme.SecondaryContainer;
        public override Color MenuItemSelectedGradientEnd => _theme.SecondaryContainer;
        public override Color MenuItemBorder => _theme.SecondaryContainer;
        public override Color MenuBorder => _theme.OutlineVariant;
        public override Color ToolStripDropDownBackground => _theme.SurfaceContainerLowest;
        public override Color ImageMarginGradientBegin => _theme.SurfaceContainerLowest;
        public override Color ImageMarginGradientMiddle => _theme.SurfaceContainerLowest;
        public override Color ImageMarginGradientEnd => _theme.SurfaceContainerLowest;
        public override Color MenuStripGradientBegin => _theme.SurfaceContainerLowest;
        public override Color MenuStripGradientEnd => _theme.SurfaceContainerLowest;
        public override Color ToolStripBorder => _theme.OutlineVariant;
        public override Color SeparatorDark => _theme.OutlineVariant;
        public override Color SeparatorLight => _theme.OutlineVariant;
        public override Color CheckBackground => Color.Transparent;
        public override Color CheckSelectedBackground => Color.Transparent;
        public override Color ButtonSelectedHighlight => _theme.SecondaryContainer;
        public override Color ButtonSelectedBorder => _theme.SecondaryContainer;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        e.Graphics.Clear(_theme.SurfaceContainerLowest);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // v5.1: the popup window is clipped to a rounded region (MainForm.ApplyMenuRegion),
        // so the border is drawn on the same rounded path. The old code drew the stroke on
        // a rectangle-sized rounded path while the window stayed square, which left the
        // four corners showing the square window edge outside the stroke.
        var r = new Rectangle(0, 0, e.ToolStrip.Width, e.ToolStrip.Height);
        using var path = ChromeDraw.RoundedRect(r, Ui.Px(12));
        using var pen = new Pen(_theme.OutlineVariant);
        g.DrawPath(pen, path);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var item = e.Item;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (!item.Selected || !item.Enabled)
        {
            using var brush = new SolidBrush(_theme.SurfaceContainerLowest);
            g.FillRectangle(brush, new Rectangle(Point.Empty, item.Size));
            return;
        }

        // MD3: a rounded pill inset by 4px, not a full-bleed band.
        var rect = new Rectangle(Ui.Px(4), Ui.Px(2), item.Width - Ui.Px(8), item.Height - Ui.Px(4));
        ChromeDraw.FillRounded(g, rect, Ui.Px(8), _theme.SecondaryContainer);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        if (e.Item.Enabled)
            e.TextColor = e.Item.Selected ? _theme.OnSecondaryContainer : _theme.OnSurface;
        else
            e.TextColor = _theme.Outline;

        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var g = e.Graphics;
        int y = e.Item.Height / 2;
        using var pen = new Pen(_theme.OutlineVariant);
        g.DrawLine(pen, Ui.Px(12), y, e.Item.Width - Ui.Px(12), y);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = e.Item.Selected ? _theme.OnSecondaryContainer : _theme.OnSurfaceVariant;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(_theme.SurfaceContainerLowest);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = e.ImageRectangle;
        if (rect.Width <= 1) rect = new Rectangle(Ui.Px(4), Ui.Px(3), Ui.Px(16), Ui.Px(16));
        using var pen = new Pen(_theme.Primary, Math.Max(1.6f, Ui.Scale * 2f))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        g.DrawLines(pen, new[]
        {
            new PointF(rect.Left + rect.Width * 0.15f, rect.Top + rect.Height * 0.52f),
            new PointF(rect.Left + rect.Width * 0.42f, rect.Top + rect.Height * 0.78f),
            new PointF(rect.Right - rect.Width * 0.12f, rect.Top + rect.Height * 0.24f),
        });
    }
}
