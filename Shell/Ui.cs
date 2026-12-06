using System;

namespace Qinghe.Shell;

/// <summary>
/// One global DPI factor for every custom-drawn control.
///
/// WinForms only fixes a control's DeviceDpi once its handle exists, which means controls
/// built in the form constructor would measure themselves against the system DPI and end
/// up at the wrong size on a 150%/200% monitor. The shell sets <see cref="Scale"/> once
/// the window handle is created (and again on DPI change) so every row agrees.
///
/// v5 adds the 4px grid helpers: the design spec requires every padding, margin, icon size
/// and corner radius to be a multiple of 4 design pixels, and every element to sit on the
/// grid. <see cref="Grid"/> snaps a design value to the grid *after* DPI scaling, so at
/// 125% (scale 1.25) a 4px step becomes 5 physical pixels and stays uniform across the
/// whole frame instead of drifting by rounding.
/// </summary>
internal static class Ui
{
    /// <summary>1.0 at 96 DPI, 1.25 at 120 DPI, 1.5 at 144 DPI, 2.0 at 192 DPI.</summary>
    public static float Scale { get; set; } = 1f;

    public static int Px(int value) => (int)Math.Round(value * Scale);

    public static int Px(float value) => (int)Math.Round(value * Scale);

    /// <summary>
    /// Snaps a design-pixel value onto the 4px grid at the current DPI.
    /// Use for every size that must align with its neighbours (row heights, hit areas,
    /// gaps, radii) so two elements never differ by a stray rounding pixel.
    /// </summary>
    public static int Grid(int designPixels)
    {
        int step = Math.Max(1, (int)Math.Round(4 * Scale));
        int raw = (int)Math.Round(designPixels * Scale);
        return (int)Math.Round(raw / (double)step) * step;
    }

    /// <summary>Half-grid (2px) snap, for optical centring where a full step is too coarse.</summary>
    public static int Half(int designPixels)
    {
        int step = Math.Max(1, (int)Math.Round(2 * Scale));
        int raw = (int)Math.Round(designPixels * Scale);
        return (int)Math.Round(raw / (double)step) * step;
    }
}
