namespace AltCtrl.Link
{
    /// <summary>
    /// Unity-side session state for one device (PROTOCOL.md §10.3, plus the transient
    /// <see cref="Releasing"/> which is local bookkeeping only and has no wire meaning).
    /// <code>
    /// None ──user clicks Claim──▶ Claiming ──ACK ok:true──▶ Claimed ──user clicks Release──▶ Releasing ──ACK──▶ None
    ///   ▲                            │                        │                                 └─gave up──▶ None
    ///   │  BUSY / ACK ok:false /     │                        └─no device traffic for 2.5 s, or the device
    ///   └───── claim timeout ────────┘                          rebooted / changed session ──▶ Lost
    /// Lost ──user clicks Claim──▶ Claiming        (Lost NEVER advances on its own)
    /// </code>
    /// <para>
    /// <b>Claiming is only ever entered by an explicit user action.</b> Nothing in discovery,
    /// in the registry events, in <c>Pump()</c> or in any timer may start a claim — including
    /// after a session is lost, which always waits for the user to click Claim again.
    /// </para>
    /// </summary>
    public enum AltCtrlSessionState
    {
        /// <summary>No session and none being negotiated.</summary>
        None,

        /// <summary>A CLAIM is in flight (first transmission plus up to 5 retries).</summary>
        Claiming,

        /// <summary>The device granted a session; heartbeats are flowing both ways.</summary>
        Claimed,

        /// <summary>A RELEASE is in flight. Heartbeats continue until it completes.</summary>
        Releasing,

        /// <summary>
        /// The session ended without a clean release: the device stopped answering, rebooted, or
        /// handed the session to somebody else. Re-claiming requires another button press.
        /// </summary>
        Lost
    }

    /// <summary>How a RELIABLE control send finished (PROTOCOL.md §4.3, §6.2, §6.4).</summary>
    public enum ControlSendOutcome
    {
        /// <summary>An ACK with <c>ok:true</c> arrived.</summary>
        Acked,

        /// <summary>An ACK with <c>ok:false</c> arrived — e.g. a role mismatch.</summary>
        Rejected,

        /// <summary>A BUSY arrived: the device is already claimed by someone else.</summary>
        Busy,

        /// <summary>No reply after the retransmit budget was exhausted (~1.2 s).</summary>
        GaveUp
    }
}
