using System.Diagnostics;

namespace AltCtrl.Link
{
    /// <summary>
    /// Monotonic wall-clock seconds since first use.
    /// <para>
    /// Unlike <c>UnityEngine.Time</c> this works in <b>edit mode</b> as well as play mode, is
    /// unaffected by time scale or pausing, and is safe to read from background threads
    /// (<see cref="Stopwatch.GetTimestamp"/> is a lock-free read of the high-resolution counter).
    /// </para>
    /// <para>
    /// Every timeout in this package is expressed against this clock, never against frame counts:
    /// <c>EditorApplication.update</c> is throttled when the editor loses focus, so frame-based
    /// timing would drift badly.
    /// </para>
    /// </summary>
    public static class AltCtrlClock
    {
        static readonly long s_startTimestamp = Stopwatch.GetTimestamp();
        static readonly double s_ticksPerSecond = Stopwatch.Frequency;

        /// <summary>Seconds elapsed since the first access to this class.</summary>
        public static double NowSec
        {
            get { return (Stopwatch.GetTimestamp() - s_startTimestamp) / s_ticksPerSecond; }
        }
    }
}
