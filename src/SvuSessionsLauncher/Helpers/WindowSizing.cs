using System.Windows;

namespace SvuSessionsLauncher.Helpers;

/// <summary>
/// Keeps a window's design size inside the display work area when Windows is
/// scaled above 100%. WPF sizes windows in device-independent units, so the
/// 980x660 sign-in window needs 1960x1320 physical pixels at 200%; without a
/// clamp its bottom controls can sit outside a 1080p screen. The design size is
/// kept whenever it already fits.
/// </summary>
internal static class WindowSizing
{
    // Leave the window border clear of the work-area edge so the resize grip
    // and the rounded frame stay reachable.
    private const double Margin = 12;

    /// <summary>
    /// The clamped size for a design size and a work area. Kept separate from
    /// <see cref="ClampToWorkArea"/> so the arithmetic can be tested without a
    /// window.
    /// </summary>
    public static (double Width, double Height) Fit(
        double width, double height, Rect work, double minWidth, double minHeight)
    {
        double maxWidth = Math.Max(minWidth, work.Width - (Margin * 2));
        double maxHeight = Math.Max(minHeight, work.Height - (Margin * 2));
        return (Math.Min(width, maxWidth), Math.Min(height, maxHeight));
    }

    /// <summary>
    /// Shrinks <paramref name="window"/> to the primary work area, never below
    /// the supplied minimum. The caller applies this before it computes the
    /// reveal target, so the window is centred at its final size.
    /// </summary>
    /// <remarks>
    /// The work area is the primary monitor's. A window deliberately opened on
    /// a secondary monitor is not clamped to that monitor's work area yet.
    /// </remarks>
    public static void ClampToWorkArea(Window window, double minWidth, double minHeight)
    {
        var (width, height) = Fit(
            window.Width, window.Height, SystemParameters.WorkArea, minWidth, minHeight);
        window.Width = width;
        window.Height = height;
    }
}
