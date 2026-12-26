using System;
using AltCtrl.Link;
using UnityEditor;

namespace AltCtrl.Link.EditorTools
{
    /// <summary>
    /// Drives <see cref="SessionService"/> from the editor loop and tears sessions and the
    /// process-wide discovery listener down cleanly on domain reload and on quit.
    ///
    /// <para>
    /// <b>Why the session is not driven by the Device Browser window.</b> Docking, undocking or
    /// tabbing a window raises <c>OnDisable</c>/<c>OnEnable</c>. If the session hung off the
    /// window's lifetime, dragging the panel would drop the device. Session lifetime is therefore
    /// decoupled from window visibility: closing the browser leaves live sessions running (the
    /// window logs a reminder), and only an explicit Release, a quit, a domain reload or the
    /// device's own 2.5 s timeout ends one.
    /// </para>
    ///
    /// <para>
    /// <c>SessionService</c> binds nothing and starts no thread until the first
    /// <c>Claim()</c>, so registering these hooks on every domain load costs nothing.
    /// </para>
    ///
    /// <para>
    /// <b>Sessions do not survive a domain reload.</b> Editing a script, or entering Play mode
    /// with the default reload settings, sends RELEASE and drops the session — re-claiming is a
    /// manual action, like every claim in this package.
    /// </para>
    /// </summary>
    [InitializeOnLoad]
    static class SessionLifecycleHooks
    {
        static SessionLifecycleHooks()
        {
            EditorApplication.update += Pump;
            AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
            EditorApplication.quitting += Shutdown;
        }

        static void Pump()
        {
            try
            {
                SessionService.Instance.Pump();
            }
            catch (Exception ex)
            {
                // An exception thrown out of EditorApplication.update every frame would make the
                // console unusable, so report once and unhook.
                EditorApplication.update -= Pump;
                AltCtrlLog.Error("Session pump stopped after an unhandled error: " + ex);
            }
        }

        /// <summary>
        /// Idempotent, and it must swallow everything: throwing here would pollute the console
        /// during a domain reload, or interrupt it.
        /// <para>
        /// This also has to genuinely finish — <c>SessionService.Stop()</c> joins the heartbeat
        /// thread. Leaking that thread across a domain reload is the one fatal mistake in this
        /// area: it presents as the device receiving heartbeats from several ghost sessions after
        /// a few recompiles, with the old threads still holding stale static references.
        /// </para>
        /// </summary>
        static void Shutdown()
        {
            try
            {
                SessionService.Instance.Stop();
                DiscoveryService.Instance.Stop();
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning("[AltCtrl] Session shutdown error: " + ex.Message);
            }
        }
    }
}
