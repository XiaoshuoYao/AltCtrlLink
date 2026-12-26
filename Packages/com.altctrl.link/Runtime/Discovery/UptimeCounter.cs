namespace AltCtrl.Link
{
    internal enum UptimeObservation
    {
        Forward,
        PendingRestart,
        Restart
    }

    /// <summary>Wrap-aware ordering for the ESP32's uint32 millis() counter.</summary>
    internal static class UptimeCounter
    {
        internal static bool IsRestart(long previous, long current)
        {
            uint before = unchecked((uint)previous);
            uint after = unchecked((uint)current);
            return unchecked((int)(after - before)) < 0;
        }

        /// <summary>
        /// Requires two advancing samples on the new timeline before declaring a restart. This
        /// preserves wrap-aware ordering without treating one reordered UDP ANNOUNCE as a reboot.
        /// </summary>
        internal static UptimeObservation Observe(long accepted, long current,
                                                   ref bool hasCandidate, ref long candidate)
        {
            if (!IsRestart(accepted, current))
            {
                hasCandidate = false;
                return UptimeObservation.Forward;
            }

            if (hasCandidate && current != candidate && !IsRestart(candidate, current))
            {
                hasCandidate = false;
                return UptimeObservation.Restart;
            }

            hasCandidate = true;
            candidate = current;
            return UptimeObservation.PendingRestart;
        }
    }
}
