using System;
using UnityEngine;

namespace AltCtrl.Link
{
    /// <summary>
    /// The hidden object that drives discovery, sessions and slots at runtime.
    /// <para>
    /// Created lazily by <c>AltCtrlLink.DeclareSlot</c> / <c>ShowAssignPanel</c> — there is no
    /// <c>[RuntimeInitializeOnLoadMethod]</c>, because a scene that never touches this package
    /// should not get an extra object and an extra socket.
    /// </para>
    /// <para>
    /// <b>This class relies on <see cref="SessionService"/>, <c>HeartbeatPump</c> and
    /// <c>UdpListener</c> being safe to Stop and Start repeatedly</b>, which they are: each
    /// <c>Start()</c> re-binds and creates a fresh thread. That matters when "Reload Domain" is
    /// switched off and the statics survive leaving Play mode.
    /// </para>
    /// <para>
    /// In the editor <c>SessionService.Pump()</c> ends up being called twice per frame (once
    /// here, once from <c>SessionLifecycleHooks</c>). Known, harmless, and deliberately not
    /// suppressed — see the remarks on <c>Pump</c>.
    /// </para>
    /// </summary>
    [DefaultExecutionOrder(-1000)]      // fill the values in before any game script's Update
    public sealed class AltCtrlRuntime : MonoBehaviour
    {
        /// <summary>Do not hammer <c>DiscoveryService.Start()</c> when it keeps failing.</summary>
        const double DiscoveryRetrySec = 1.0;
        const string DiscoveryOwner = "runtime";

        static AltCtrlRuntime s_instance;

        AltCtrlAssignPanel _panel;
        double _lastDiscoveryStartSec = double.NegativeInfinity;
        string _loggedDiscoveryError;

        /// <summary>The live instance, or null.</summary>
        public static AltCtrlRuntime Instance { get { return s_instance; } }

        /// <summary>Creates the driver object if needed. Main thread, play mode only.</summary>
        public static AltCtrlRuntime Ensure()
        {
            // UnityEngine.Object's overloaded != — NOT ReferenceEquals. With "Reload Domain"
            // off, this static can survive Play mode pointing at a destroyed object, and that
            // "fake null" is only recognised by Unity's own comparison.
            if (s_instance != null)
            {
                return s_instance;
            }

            if (!Application.isPlaying)
            {
                // Edit mode has its own drivers (the Device Browser and SessionLifecycleHooks);
                // creating a GameObject there would leak into the open scene.
                return null;
            }

            GameObject go = new GameObject("AltCtrl Runtime");
            // HideInHierarchy only. NOT HideAndDontSave: that implies DontSaveInEditor, whose
            // cleanup timing when leaving Play mode has differed between Unity versions — and
            // this milestone's entire shutdown path (VacateAll + Stop) hangs off OnDestroy.
            go.hideFlags = HideFlags.HideInHierarchy;
            DontDestroyOnLoad(go);
            return go.AddComponent<AltCtrlRuntime>();
        }

        void Awake()
        {
            if (s_instance != null && s_instance != this)
            {
                Destroy(gameObject);
                return;
            }
            s_instance = this;

            // Touching the singleton here is what wires SlotRegistry's SessionChanged /
            // SchemaReceived / SchemaRejected subscriptions — which it makes exactly once, in
            // its constructor. They must NOT be made here: with "Reload Domain" off, an
            // Awake/OnEnable subscription would add one more callback per Play session.
            //
            // The Tick doubles as the invariant sweep for that same case: statics kept from a
            // previous Play session can still hold assigned slots whose sessions are long gone.
            SlotRegistry.Instance.Tick(AltCtrlClock.NowSec);
        }

        void Update()
        {
            double now = AltCtrlClock.NowSec;

            EnsureDiscoveryRunning(now);
            DiscoveryService.Instance.Pump();
            SessionService.Instance.Pump();
            SlotRegistry.Instance.Tick(now);
        }

        /// <summary>
        /// Keeps discovery alive during Play mode, throttled.
        /// <para>
        /// Runtime and editor tooling hold independent discovery ownership leases. This retry
        /// restores the runtime lease after a terminal listener failure without competing with
        /// the Device Browser.
        /// </para>
        /// <para>
        /// It must never be an unconditional per-frame <c>Start()</c>:
        /// <c>DiscoveryService.Start()</c>'s failure branch logs an <b>unthrottled</b>
        /// <c>AltCtrlLog.Error</c>, so a port held by another process, a firewall refusal, or
        /// <c>Tools/altctrl_fake_device.py</c> owning 47600 would produce 60 errors a second.
        /// </para>
        /// </summary>
        void EnsureDiscoveryRunning(double now)
        {
            DiscoveryService discovery = DiscoveryService.Instance;
            if (discovery.IsRunning)
            {
                _loggedDiscoveryError = null;
                return;
            }
            if ((now - _lastDiscoveryStartSec) < DiscoveryRetrySec)
            {
                return;
            }

            _lastDiscoveryStartSec = now;
            if (discovery.Acquire(DiscoveryOwner))
            {
                return;
            }

            // Deduplicated by text, like SessionService.DrainBackgroundErrors: Start() already
            // logs at most once a second, and this adds one line — only when the reason changes
            // — telling the user that it is retrying.
            string error = discovery.LastError;
            if (!string.Equals(error, _loggedDiscoveryError, StringComparison.Ordinal))
            {
                _loggedDiscoveryError = error;
                AltCtrlLog.Warn("Discovery is not listening; retrying every " +
                                DiscoveryRetrySec.ToString("0.0") + " s. " + error);
            }
        }

        internal AltCtrlAssignPanel EnsurePanel()
        {
            if (_panel == null)
            {
                _panel = gameObject.AddComponent<AltCtrlAssignPanel>();
            }
            return _panel;
        }

        void OnDestroy()
        {
            if (s_instance != this)
            {
                return;
            }
            s_instance = null;

            // Order matters: VacateAll releases each assigned device through the session layer,
            // so it has to run BEFORE Stop() clears the session table. Stop() then does its own
            // best-effort RELEASE burst for anything still live.
            try
            {
                SlotRegistry.Instance.VacateAll("quit");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[AltCtrl] Slot shutdown error: " + ex.Message);
            }

            try
            {
                SessionService.Instance.Stop();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[AltCtrl] Session shutdown error: " + ex.Message);
            }

            try
            {
                DiscoveryService.Instance.Release(DiscoveryOwner);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[AltCtrl] Discovery shutdown error: " + ex.Message);
            }
        }
    }
}
