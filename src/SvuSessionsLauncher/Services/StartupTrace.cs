using System.Diagnostics;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// Opt-in timing for the V-02 first-run investigation. A normal launch writes
/// nothing: the trace is enabled only when <c>SVU_TRACE=1</c> is set in the
/// environment, so a support log keeps its existing lifecycle lines. The clock
/// and the process anchor are created on the first enabled mark, so a normal
/// launch pays only the environment check.
///
/// <para>
/// Every mark carries two clocks. <c>sinceStart</c> is measured from the process
/// start reported by the kernel, which includes host and runtime loading before
/// managed code runs. <c>sinceTrace</c> is measured from the first enabled mark.
/// The pair separates "the runtime took a long time to reach us" from "our
/// startup work is slow".
/// </para>
/// </summary>
internal static class StartupTrace
{
    private static readonly Lazy<(Stopwatch Clock, long ProcessToTraceMs)> State = new(
        static () => (Stopwatch.StartNew(), ReadProcessToTrace()),
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>True when the process was started with <c>SVU_TRACE=1</c>.</summary>
    public static bool Enabled { get; } = string.Equals(
        Environment.GetEnvironmentVariable("SVU_TRACE"),
        "1",
        StringComparison.Ordinal);

    /// <summary>Writes a named point on the startup or transition timeline.</summary>
    public static void Mark(string name)
    {
        if (!Enabled)
        {
            return;
        }

        Write($"event={name}");
    }

    /// <summary>Writes a named duration measured with <see cref="Timestamp"/>.</summary>
    public static void Measure(string name, long started)
    {
        if (!Enabled)
        {
            return;
        }

        Write($"event={name} ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1}");
    }

    /// <summary>
    /// A monotonic timestamp for <see cref="Measure"/>, or zero when tracing is
    /// off so the disabled path does no clock work.
    /// </summary>
    public static long Timestamp() => Enabled ? Stopwatch.GetTimestamp() : 0;

    private static void Write(string detail)
    {
        var state = State.Value;
        long sinceTrace = (long)state.Clock.Elapsed.TotalMilliseconds;
        Log.Write(
            $"trace: pid={Environment.ProcessId}"
            + $" sinceStart={state.ProcessToTraceMs + sinceTrace}ms"
            + $" sinceTrace={sinceTrace}ms"
            + $" {detail}");
    }

    private static long ReadProcessToTrace()
    {
        try
        {
            // StartTime is the kernel's process creation time. The subtraction
            // is wall-clock and only anchors the trace to the launcher's real
            // launch; all durations inside the trace use the monotonic clock.
            return Math.Max(0, (long)(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds);
        }
        catch
        {
            // A restricted process handle must not break startup.
            return 0;
        }
    }
}
