using System.Net;

namespace AltCtrl.Link
{
    /// <summary>
    /// One datagram handed from the socket thread to the main thread.
    /// <para>
    /// <see cref="Data"/> is always a private copy of exactly <see cref="Length"/> bytes, so the
    /// socket's receive buffer can be reused immediately and the main thread can hold on to the
    /// packet for as long as it likes.
    /// </para>
    /// </summary>
    public struct ReceivedPacket
    {
        /// <summary>Independent copy of the datagram; <c>Data.Length == Length</c>.</summary>
        public byte[] Data;

        /// <summary>Number of valid bytes (always the whole array).</summary>
        public int Length;

        /// <summary>Source endpoint of the datagram — the authoritative device address.</summary>
        public IPEndPoint From;

        /// <summary><see cref="AltCtrlClock.NowSec"/> at the moment the packet was received.</summary>
        public double ArrivalSec;
    }
}
