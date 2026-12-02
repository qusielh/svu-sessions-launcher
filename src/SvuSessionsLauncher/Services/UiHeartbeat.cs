using System.Diagnostics;
using System.Windows.Threading;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// Measures UI-thread responsiveness while <see cref="StartupTrace"/> is on.
/// A normal-priority timer ticks every 50 ms; a gap well above that means the
/// dispatcher was busy and input, layout, or the window state change could not
/// run. This is the direct evidence for a startup stutter: the fade thread can
/// stay smooth while the window underneath it is still waiting for the UI
/// thread to paint.
/// </summary>
internal static class UiHeartbeat
{
    private const double StallMilliseconds = 150.0;

    private static DispatcherTimer? _timer;
    private static long _last;

    public static void Start()
    {
        if (!StartupTrace.Enabled || _timer is not null)
        {
            return;
        }

        _last = Stopwatch.GetTimestamp();
        _timer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _timer.Tick += (_, _) =>
        {
            long now = Stopwatch.GetTimestamp();
            double gap = Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds;
            _last = now;
            if (gap >= StallMilliseconds)
            {
                StartupTrace.Mark($"ui:stall ms={gap:F0}");
            }
        };
        _timer.Start();
    }
}
