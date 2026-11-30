using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;

namespace SvuSessionsLauncher.Helpers;

/// <summary>
/// Starts the native resize loop from an in-page edge grip. WebView2 renders
/// in a separate process, so its child HWND cannot be subclassed to let edge
/// clicks fall through to the WindowChrome border. Instead the page reports
/// which edge was grabbed and the host asks Windows to resize exactly as it
/// would from a normal window border.
///
/// <para>
/// The grip message is asynchronous, so by the time it reaches the host the
/// user may already have released the button. The native loop waits for a
/// button-up that will never arrive in that case, and the next mouse movement
/// resizes the window with no button held. A press therefore starts the loop
/// only while the physical primary button is still down, and a watchdog
/// cancels the loop if the release is lost in the remaining race.
/// </para>
/// </summary>
internal static class WindowResizer
{
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmCancelMode = 0x001F;

    private const int VkLButton = 0x01;

    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;

    // Long enough that a real drag has always released or continued normally,
    // short enough that a latched loop cannot visibly follow the cursor.
    private const int ReleasePollMilliseconds = 50;

    public static void Start(Window window, string? edge)
    {
        if (window.WindowState == WindowState.Maximized)
        {
            return;
        }

        // A fade is finished first so the resize starts from the live window;
        // a minimized window cannot be resized.
        if (!WindowAnimator.TryCancelForResize(window))
        {
            return;
        }

        var hit = edge switch
        {
            "left" => HtLeft,
            "right" => HtRight,
            "bottom" => HtBottom,
            "bottom-left" => HtBottomLeft,
            "bottom-right" => HtBottomRight,
            _ => 0
        };

        if (hit == 0)
        {
            return;
        }

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !GetCursorPos(out var point))
        {
            return;
        }

        // A plain click must never start a resize. Checking the physical
        // button makes a click that was already released before its message
        // arrived a no-op, instead of latching the window into a resize.
        if (!IsLeftButtonDown())
        {
            return;
        }

        var lParam = new IntPtr((point.Y << 16) | (point.X & 0xFFFF));
        ReleaseCapture();

        // Covers the race between the check above and the loop taking the
        // mouse capture. SendMessage blocks in the native loop, so the
        // watchdog must post from the thread pool rather than the UI thread.
        var watch = new ReleaseWatch(hwnd);
        _ = WatchReleaseAsync(watch);
        try
        {
            SendMessage(hwnd, WmNcLButtonDown, new IntPtr(hit), lParam);
        }
        finally
        {
            watch.Stop();
        }
    }

    private static bool IsLeftButtonDown() => (GetAsyncKeyState(VkLButton) & 0x8000) != 0;

    private static async Task WatchReleaseAsync(ReleaseWatch watch)
    {
        while (watch.IsActive)
        {
            await Task.Delay(ReleasePollMilliseconds).ConfigureAwait(false);
            if (!watch.IsActive)
            {
                return;
            }

            if (IsLeftButtonDown())
            {
                continue;
            }

            // WM_CANCELMODE ends a native move/size loop that has lost its
            // button-up, so the window returns to normal input handling.
            PostMessage(watch.Hwnd, WmCancelMode, IntPtr.Zero, IntPtr.Zero);
            return;
        }
    }

    /// <summary>
    /// State shared with the release watchdog. The flag is set before the
    /// native loop starts and cleared as soon as it returns, so a late poll
    /// cannot cancel a later, unrelated resize.
    /// </summary>
    private sealed class ReleaseWatch
    {
        private volatile bool _active = true;

        public ReleaseWatch(IntPtr hwnd) => Hwnd = hwnd;

        public IntPtr Hwnd { get; }

        public bool IsActive => _active;

        public void Stop() => _active = false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
}
