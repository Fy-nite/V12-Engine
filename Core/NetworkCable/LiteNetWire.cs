using LiteNetLib;
using V12.Core.Diagnostics;
using V12.Core.Networking;

namespace V12.Core.NetworkCable
{
    /// <summary>
    /// Shared wire helpers for the LiteNetLib (UDP)-based transport: message serialization
    /// and per-message-type delivery selection.
    /// </summary>
    internal static class LiteNetWire
    {
        /// <summary>Handshake key required on every connection.</summary>
        public const string ConnectKey = "v12";

        /// <summary>Channel 0: reliable, ordered - lifecycle and imperative messages.</summary>
        public const byte ReliableChannel = 0;

        /// <summary>Channel 1: unreliable/sequenced - continuous, self-correcting state updates.</summary>
        public const byte UnreliableChannel = 1;

        /// <summary>
        /// Channel 2: raw voice frames. These bypass <see cref="MessageDTO"/> entirely:
        /// a 60 byte Opus frame does not deserve BSON, compression, or a queue hop.
        /// Delivery is <see cref="DeliveryMethod.Sequenced"/>, so a late frame is
        /// dropped instead of played into the wrong millisecond.
        /// </summary>
        public const byte VoiceChannel = 2;

        /// <summary>
        /// Channels the NetManager must enable. LiteNetLib 2.x still defaults
        /// <c>ChannelsCount</c> to 1, and any send on a channel at or above the count
        /// indexes past the channel array: reliable/unreliable/voice traffic would be
        /// dropped (and voice throws). Three is the highest channel index plus one.
        /// </summary>
        public const byte ChannelCount = 3;

        /// <summary>
        /// Pick the LiteNetLib delivery method and channel for a message type. Lifecycle
        /// messages (join/leave/archive/sync/delta/removal/rpc) must arrive exactly once
        /// and in order. Continuous state (WorldUpdate, element updates, PlayerSync,
        /// Heartbeat) is self-correcting at the sync rate, so it goes sequenced to keep
        /// it from ever head-of-line blocking the reliable channel; a stale or reordered
        /// state packet is dropped instead of applied late.
        /// </summary>
        public static (DeliveryMethod Method, byte Channel) DeliveryFor(MessageDTO message)
        {
            using var _zone = V12Profiler.BeginZone("LiteNetWire.DeliveryFor", V12Profiler.Colors.Runtime, text: message?.MessageType.ToString());
            switch (message.MessageType)
            {
                case MessageType.WorldSync:
                case MessageType.WorldArchive:
                case MessageType.WorldDelta:
                case MessageType.ComponentRemoved:
                case MessageType.RpcCall:
                case MessageType.PlayerJoin:
                case MessageType.PlayerLeave:
                case MessageType.PlayerBan:
                case MessageType.PlayerKick:
                case MessageType.PlayerAction:
                case MessageType.PlayerWelcome:
                case MessageType.SyncBatch:
                case MessageType.VNodeFileRequest:
                case MessageType.Error:
                case MessageType.Text:
                case MessageType.Binary:
                case MessageType.Command:
                case MessageType.Event:
                case MessageType.EntityAuthority:
                case MessageType.EntityAuthorityRequest:
                case MessageType.PlayerProfile:
                case MessageType.WorldOriginShift:
                case MessageType.WorldOriginRequest:
                    return (DeliveryMethod.ReliableOrdered, ReliableChannel);

                case MessageType.WorldUpdate:
                case MessageType.WorldElementUpdate:
                case MessageType.PlayerSync:
                case MessageType.Heartbeat:
                default:
                    return (DeliveryMethod.Sequenced, UnreliableChannel);
            }
        }

        /// <summary>
        /// Delivery selection aware of the serialized payload size. LiteNetLib
        /// fragments only reliable delivery methods; Unreliable, Sequenced and
        /// ReliableSequenced packets over the peer's MTU throw
        /// <see cref="TooBigPacketException"/> instead of being sent. Any payload
        /// that would exceed the single-packet cap is escalated to
        /// <see cref="DeliveryMethod.ReliableUnordered"/> on the <em>same</em>
        /// channel, where LiteNetLib splits it into MTU-sized fragments and
        /// reassembles on the receiver.
        /// <para>
        /// ReliableUnordered (not ReliableOrdered on the lifecycle channel) is
        /// deliberate: state fragments must not enter the ordered lifecycle
        /// channel, or one large state update would head-of-line block join/RPC
        /// traffic. The unreliable channel accepts reliable-unordered messages
        /// alongside sequenced ones, so the state stream stays contained.
        /// </para>
        /// <para>
        /// <paramref name="payloadSize"/> must be the <em>serialized</em> size, i.e.
        /// after <see cref="AncientCompressor"/>: the codec Brotli-compresses
        /// payloads of 512 B or more, so compressing a large update can keep it
        /// under the cap and on the unreliable channel instead of promoting it to
        /// reliable. Passing the uncompressed size would fire the escalation for
        /// payloads that no longer need it.
        /// </para>
        /// </summary>
        public static (DeliveryMethod Method, byte Channel) DeliveryFor(MessageDTO message, int payloadSize)
            => DeliveryFor(message, payloadSize, NetConstants.MaxUnreliableDataSize);

        /// <summary>
        /// As <see cref="DeliveryFor(MessageDTO, int)"/>, against one peer's
        /// discovered MTU: a peer whose <c>GetMaxSinglePacketSize()</c> is
        /// smaller than the global constant throws
        /// <see cref="TooBigPacketException"/> for payloads the constant
        /// considered safe, so escalation must use the peer's own cap.
        /// </summary>
        public static (DeliveryMethod Method, byte Channel) DeliveryFor(MessageDTO message, int payloadSize, int maxSinglePacketSize)
        {
            using var _zone = V12Profiler.BeginZone("LiteNetWire.DeliveryFor(payloadSize)", V12Profiler.Colors.Runtime);
            var (method, channel) = DeliveryFor(message);
            if (payloadSize > maxSinglePacketSize &&
                (method == DeliveryMethod.Unreliable ||
                 method == DeliveryMethod.Sequenced ||
                 method == DeliveryMethod.ReliableSequenced))
                return (DeliveryMethod.ReliableUnordered, channel);
            return (method, channel);
        }

        /// <summary>
        /// Peer-aware overload: measures against the cap for the delivery method
        /// <see cref="DeliveryFor(MessageDTO)"/> actually picked (Sequenced
        /// carries a larger header than Unreliable, so the caps differ).
        /// </summary>
        public static (DeliveryMethod Method, byte Channel) DeliveryFor(MessageDTO message, int payloadSize, NetPeer peer)
            => DeliveryFor(message, payloadSize, peer.GetMaxSinglePacketSize(DeliveryFor(message).Method));

        public static byte[] Serialize(MessageDTO message)
        {
            using var _zone = V12Profiler.BeginZone("LiteNetWire.Serialize", V12Profiler.Colors.Runtime, text: message?.MessageType.ToString());
            return AncientCompressor.Compress(message);
        }

        /// <summary>
        /// Deserialize a BSON MessageDTO from the wire. Returns null on malformed data.
        /// </summary>
        public static MessageDTO? Deserialize(byte[] data)
        {
            using var _zone = V12Profiler.BeginZone("LiteNetWire.Deserialize", V12Profiler.Colors.Runtime);
            try { return AncientCompressor.Decompress<MessageDTO>(data); }
            catch { return null; }
        }
    }
}
