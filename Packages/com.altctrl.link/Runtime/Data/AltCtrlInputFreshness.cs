namespace AltCtrl.Link
{
    /// <summary>INPUT freshness, independent from session heartbeat health.</summary>
    public enum AltCtrlInputFreshness
    {
        /// <summary>The schema has no inputs, so freshness does not apply.</summary>
        NotApplicable,

        /// <summary>An input-bearing schema is ready, but no valid INPUT has arrived.</summary>
        AwaitingFirstInput,

        /// <summary>A valid INPUT arrived within the schema-derived freshness window.</summary>
        Fresh,

        /// <summary>No valid INPUT arrived within the schema-derived freshness window.</summary>
        Stale
    }

    /// <summary>
    /// Central tuning for INPUT freshness. The timeout is four declared packet periods, never
    /// less than 250 ms. StreamRateHz == 0 means the device sends no INPUT.
    /// </summary>
    public static class AltCtrlInputFreshnessPolicy
    {
        public const double MinimumTimeoutSec = 0.25;
        public const double ExpectedPacketPeriods = 4.0;
        public static double TimeoutFor(DeviceSchema schema)
        {
            if (schema == null || schema.StreamRateHz <= 0)
            {
                return 0.0;
            }

            double cadenceWindow = ExpectedPacketPeriods / schema.StreamRateHz;
            return cadenceWindow > MinimumTimeoutSec ? cadenceWindow : MinimumTimeoutSec;
        }
    }
}
