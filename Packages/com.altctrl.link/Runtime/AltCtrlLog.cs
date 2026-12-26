using System.Collections.Generic;
using UnityEngine;

namespace AltCtrl.Link
{
    /// <summary>
    /// Prefixed logging for the AltCtrl link.
    /// <para>
    /// <b>Main thread only.</b> <c>UnityEngine.Debug</c> must not be called from the socket
    /// thread — stack traces get attributed to the wrong context and the editor console can
    /// deadlock during domain reload. Background code reports problems by writing to a
    /// <c>LastError</c> field that the main thread reads instead.
    /// </para>
    /// </summary>
    public static class AltCtrlLog
    {
        const string Prefix = "[AltCtrl] ";

        // NOTE: this field is deliberately NOT called "Verbose". C# forbids a field and a method
        // with the same name in one type (CS0102), and Verbose(string) below needs that name.
        /// <summary>When false, <see cref="Verbose"/> produces no output at all.</summary>
        public static bool VerboseEnabled;

        static readonly Dictionary<string, double> s_lastWarnSec = new Dictionary<string, double>();

        public static void Info(string msg)
        {
            Debug.Log(Prefix + msg);
        }

        public static void Warn(string msg)
        {
            Debug.LogWarning(Prefix + msg);
        }

        public static void Error(string msg)
        {
            Debug.LogError(Prefix + msg);
        }

        public static void Verbose(string msg)
        {
            if (VerboseEnabled)
            {
                Debug.Log(Prefix + msg);
            }
        }

        /// <summary>
        /// Logs a warning at most once per <paramref name="minIntervalSec"/> for a given
        /// <paramref name="key"/>. Used for "unknown magic / wrong version" packets: a shared LAN
        /// carries plenty of unrelated UDP broadcast traffic and an unthrottled warning would
        /// flood the console.
        /// </summary>
        public static void WarnThrottled(string key, string msg, double minIntervalSec = 5.0)
        {
            double now = AltCtrlClock.NowSec;
            double last;
            if (s_lastWarnSec.TryGetValue(key, out last) && (now - last) < minIntervalSec)
            {
                return;
            }

            s_lastWarnSec[key] = now;
            Debug.LogWarning(Prefix + msg);
        }

        /// <summary>Forgets all throttling state, so the next warning of every key is emitted.</summary>
        public static void ResetThrottles()
        {
            s_lastWarnSec.Clear();
        }
    }
}
