namespace V12.Core.Networking
{
    /// <summary>
    /// Transport-agnostic bridge for engine-level senders (RPC dispatch, button
    /// sync) that must not care which networking stack is active.
    ///
    /// The legacy stack registers <c>NetworkHost</c>/<c>NetworkClient</c> on the
    /// process-wide cables; the supported session stack owns per-session cables
    /// and registers no such services. Without this probe, RPCs looked up the
    /// legacy services, found nothing, and silently dropped every message in a
    /// session-link game.
    /// </summary>
    public interface INetworkPeerLink
    {
        /// <summary>True when at least one remote peer can receive a message.</summary>
        bool HasPeers { get; }

        /// <summary>Send a message to the peers (host: broadcast; client: to server).</summary>
        bool Send(MessageDTO message);
    }
}
