using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using V12.Core.Diagnostics;
using V12.Core.Networking;
using V12.Voice;

namespace V12.Core.NetworkCable
{
    /// <summary>
    /// LiteNetLib (UDP)-based network host that accepts client connections and routes
    /// messages through NetworkCables. Lifecycle messages travel on a reliable, ordered
    /// channel; continuous state updates travel on an unreliable channel so high-frequency
    /// sync never blocks lifecycle traffic. Dead peers are reaped by LiteNetLib's
    /// DisconnectTimeout (replacing the old TCP heartbeat monitor).
    /// </summary>
    public class NetworkHost : IDisposable, INetEventListener
    {
        private readonly IPAddress _bindAddress;
        private readonly int _port;
        private readonly NetworkCables _cables;
        private NetManager? _net;
        private readonly ConcurrentDictionary<NetPeer, bool> _peers = new ConcurrentDictionary<NetPeer, bool>();
        private readonly ConcurrentDictionary<NetPeer, long> _clientPlayerIds = new ConcurrentDictionary<NetPeer, long>();
        private readonly ConcurrentDictionary<NetPeer, PacedSendQueue> _pacedSends = new ConcurrentDictionary<NetPeer, PacedSendQueue>();
        // Monotonic and never recycled: player ids appear in authority grants,
        // voice packets and client command envelopes that can still be in flight
        // when a peer disconnects. Reusing an id would let a late packet apply to
        // the next peer that happens to get it.
        private long _nextPlayerId = 1000; // Start at 1000 to avoid collision with local IDs
        private CancellationTokenSource? _cts;
        private readonly object _pollLock = new object();
        private bool _pollStarted;
        private int _pollGeneration;

        /// <summary>
        /// Global debug mode flag. Set to true to enable verbose network logging.
        /// </summary>
        public static bool DebugMode { get; set; } = false;

        public bool IsRunning { get; private set; }

        /// <summary>
        /// Rate, in bytes per second, at which reliable app messages are
        /// released per peer. Reliable traffic is a FIFO queue drained by the
        /// poll loop, so a multi-megabyte join snapshot cannot leave as one
        /// burst that overruns the uplink or a router's UDP state (which shows
        /// up as DisconnectReason.Timeout on both ends). Unreliable state is
        /// never paced. Override with the V12_NET_SEND_BPS environment
        /// variable, or set this before StartAsync.
        /// </summary>
        public int ReliableSendBytesPerSecond { get; set; } = EnvInt("V12_NET_SEND_BPS", 256 * 1024);

        /// <summary>
        /// Token bucket depth for <see cref="ReliableSendBytesPerSecond"/>: how
        /// much reliable data may go out instantly before pacing kicks in.
        /// Override with V12_NET_SEND_BURST.
        /// </summary>
        public int ReliableSendBurstBytes { get; set; } = EnvInt("V12_NET_SEND_BURST", 64 * 1024);

        private static int EnvInt(string name, int fallback)
        {
            string? raw = Environment.GetEnvironmentVariable(name);
            return int.TryParse(raw, out int value) && value > 0 ? value : fallback;
        }

        /// <summary>Local address the UDP socket binds to. <see cref="IPAddress.Any"/> is every IPv4 interface.</summary>
        public IPAddress BindAddress => _bindAddress;

        public int Port => _port;

        public int ClientCount
        {
            get
            {
                int count = 0;
                foreach (var kvp in _peers)
                    if (kvp.Key.ConnectionState == ConnectionState.Connected) count++;
                return count;
            }
        }

        /// <summary>
        /// Server-assigned ids of the peers currently connected to this host.
        /// The host's own <see cref="HostPlayerId"/> is not included.
        /// </summary>
        public IReadOnlyCollection<long> ConnectedPlayerIds
        {
            get
            {
                var ids = new List<long>();
                foreach (var pair in _clientPlayerIds)
                    if (pair.Key.ConnectionState == ConnectionState.Connected)
                        ids.Add(pair.Value);
                return ids;
            }
        }

        /// <summary>
        /// Get the server-assigned unique player ID for a given NetPeer.
        /// Returns 0 if the client is not found.
        /// </summary>
        public long GetPlayerIdForClient(NetPeer peer)
        {
            if (peer != null && _clientPlayerIds.TryGetValue(peer, out var playerId))
                return playerId;
            return 0;
        }

        /// <summary>
        /// Globally-unique player ID for the host itself, drawn from the same
        /// server-assigned namespace as clients (starts above any per-process
        /// local element ID, so it can never collide with a peer's local IDs).
        /// </summary>
        public long HostPlayerId { get; private set; }

        /// <summary>
        /// Server-assigned unique player ID for the sender of <paramref name="message"/>.
        /// Returns 0 when the sender is not a known client (e.g. host-originated messages).
        /// </summary>
        public long GetServerAssignedPlayerId(MessageDTO message)
        {
            if (message?.SenderToken is NetPeer peer && _clientPlayerIds.TryGetValue(peer, out var playerId))
                return playerId;
            return 0;
        }

        /// <summary>
        /// Raised on the poll thread when a new client connects.
        /// The argument is the server-assigned player ID for the new client.
        /// </summary>
        public event Action<long>? OnClientConnected;

        /// <summary>
        /// Raised when a client disconnects. The argument is the server-assigned player ID
        /// that was associated with the disconnected client.
        /// </summary>
        public event Action<long>? OnClientDisconnected;

        /// <summary>
        /// Raised when the host fails to bind/listen (e.g. port already in use).
        /// </summary>
        public event Action<Exception>? OnStartFailed;

        /// <summary>
        /// Raised on the network poll thread for every voice frame received from a
        /// client. The host has already relayed it to the other clients by the time
        /// this fires. Handlers must be thread safe and must not block.
        /// </summary>
        public event Action<ReadOnlyMemory<byte>>? VoiceReceived;

        /// <summary>
        /// Create a network host listening on every interface.
        /// </summary>
        /// <param name="port">Port to listen on.</param>
        /// <param name="cables">NetworkCables instance to use. If null, uses NetworkCables.Default.</param>
        public NetworkHost(int port, NetworkCables? cables = null)
            : this(IPAddress.Any, port, cables)
        {
        }

        /// <summary>
        /// Create a network host listening on one local address.
        /// </summary>
        /// <param name="bindAddress">
        /// Address to bind. <see cref="IPAddress.Any"/> (0.0.0.0) is every IPv4
        /// interface; a specific address only accepts traffic arriving on it.
        /// </param>
        /// <param name="port">Port to listen on.</param>
        /// <param name="cables">NetworkCables instance to use. If null, uses NetworkCables.Default.</param>
        public NetworkHost(IPAddress bindAddress, int port, NetworkCables? cables = null)
        {
            _bindAddress = bindAddress ?? IPAddress.Any;
            _port = port;
            _cables = cables ?? NetworkCables.Default;
            // Reserve the first slot of the server namespace for the host itself so the
            // host's PlayerSync can never collide with a client's local element ID.
            HostPlayerId = Interlocked.Increment(ref _nextPlayerId);
        }

        /// <summary>
        /// Resolves a bind address from the launch switches: an IP literal, a
        /// host name, <c>localhost</c>, or <c>any</c>/<c>*</c>/empty for every
        /// interface. Throws when a name cannot be resolved, so a typo fails
        /// loudly instead of silently listening somewhere else.
        /// </summary>
        public static IPAddress ResolveBindAddress(string? value)
        {
            string text = (value ?? string.Empty).Trim().Trim('[', ']');
            if (text.Length == 0 ||
                string.Equals(text, "any", StringComparison.OrdinalIgnoreCase) ||
                text == "*")
                return IPAddress.Any;

            if (string.Equals(text, "localhost", StringComparison.OrdinalIgnoreCase))
                return IPAddress.Loopback;

            if (IPAddress.TryParse(text, out IPAddress? literal))
                return literal;

            IPAddress[] addresses = Dns.GetHostAddresses(text);
            foreach (IPAddress address in addresses)
                if (address.AddressFamily == AddressFamily.InterNetwork)
                    return address;

            if (addresses.Length > 0)
                return addresses[0];

            throw new ArgumentException($"Could not resolve bind address '{value}'.", nameof(value));
        }

        /// <summary>
        /// Start the host and begin accepting connections.
        /// </summary>
        public Task StartAsync(CancellationToken token = default)
        {
            using var _zone = V12Profiler.BeginZone("NetworkHost.StartAsync", V12Profiler.Colors.Runtime);
            if (IsRunning) return Task.CompletedTask;

            try
            {
                _cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                _net = new NetManager(this)
                {
                    DisconnectTimeout = 15000,
                    MaxConnectAttempts = 5,
                    ChannelsCount = LiteNetWire.ChannelCount,
                    // Match Resonite's battle-tested settings: a 4ms logic tick
                    // instead of 15ms, and accept packets from a peer whose NAT
                    // remapped its source port mid-flow (the default would drop
                    // them as unknown and time the peer out).
                    UpdateTime = 4,
                    AllowPeerAddressChange = true,
                };

                bool started;
                if (_bindAddress.Equals(IPAddress.Any) || _bindAddress.Equals(IPAddress.IPv6Any))
                {
                    // Every interface: LiteNetLib's own default (IPv4 any, plus
                    // its IPv6 socket when enabled on this machine).
                    started = _net.Start(_port);
                }
                else if (_bindAddress.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    _net.IPv6Enabled = true;
                    // LiteNetLib always opens an IPv4 socket too; pin that one to
                    // loopback so an IPv6-only bind does not widen to 0.0.0.0.
                    started = _net.Start(IPAddress.Loopback, _bindAddress, _port);
                }
                else
                {
                    // One IPv4 address only: no IPv6 socket, so nothing else on
                    // this machine answers on the port.
                    _net.IPv6Enabled = false;
                    started = _net.Start(_bindAddress, IPAddress.IPv6Any, _port);
                }

                if (!started)
                {
                    Console.WriteLine($"[NetworkHost] FAILED to start on {_bindAddress}:{_port}: bind failed.");
                    Console.WriteLine($"[NetworkHost] Is another process already using port {_port}? Try: netstat -ano | findstr {_port}");
                    try { OnStartFailed?.Invoke(new InvalidOperationException($"Failed to bind UDP {_bindAddress}:{_port}")); } catch { }
                    return Task.CompletedTask;
                }

                IsRunning = true;
                Console.WriteLine($"[NetworkHost] Listening (UDP/LiteNetLib) on {_bindAddress}:{_port}");

                // Subscribe to outgoing messages
                _cables.OnMessageSending += BroadcastMessage;

                // Single background poll loop; LiteNetLib dispatches all events from here.
                StartPolling();
            }
            catch (Exception ex)
            {
                IsRunning = false;
                Console.WriteLine($"[NetworkHost] FAILED to start on {_bindAddress}:{_port}: {ex.GetType().Name}: {ex.Message}");
                try { OnStartFailed?.Invoke(ex); } catch { }
            }

            return Task.CompletedTask;
        }

        private void StartPolling()
        {
            using var _zone = V12Profiler.BeginZone("NetworkHost.StartPolling", V12Profiler.Colors.Runtime);
            // Capture the token for THIS run: reading the mutable _cts field
            // let a stopped loop survive into the next Start and poll the new
            // NetManager from two threads (or never poll it at all). The
            // generation guard closes the remaining hole in the old
            // _pollStarted check: on a fast Stop/Start cycle the new loop saw
            // "already started" and never launched, then the old loop exited,
            // leaving the new NetManager with no poller at all.
            var cts = _cts;
            int generation = Interlocked.Increment(ref _pollGeneration);
            lock (_pollLock) { _pollStarted = true; }
            _ = Task.Run(() =>
            {
                try
                {
                    V12Profiler.SetThreadName("V12 NetHost Poll");
                }
                catch { }
                try
                {
                    while (generation == Volatile.Read(ref _pollGeneration)
                        && cts != null && !cts.IsCancellationRequested)
                    {
                        try
                        {
                            using var _pollZone = V12Profiler.BeginZone("NetworkHost.PollEvents", V12Profiler.Colors.Runtime);
                            _net?.PollEvents();
                            DrainPacedSends();
                        }
                        catch (Exception ex)
                        {
                            if (DebugMode) Console.WriteLine($"[NetworkHost] PollEvents error: {ex.GetType().Name}: {ex.Message}");
                        }
                        Thread.Sleep(5);
                    }
                }
                finally
                {
                    Console.WriteLine(
                        $"[NetworkHost] Poll loop exited (generation={generation}, current={Volatile.Read(ref _pollGeneration)}, cancelled={cts?.IsCancellationRequested == true}).");
                    lock (_pollLock)
                    {
                        if (generation == _pollGeneration) _pollStarted = false;
                    }
                }
            });
        }

        private void BroadcastMessage(MessageDTO message)
        {
            using var _zone = V12Profiler.BeginZone("NetworkHost.BroadcastMessage", V12Profiler.Colors.Runtime, text: message?.MessageType.ToString());
            // No clients connected → nothing to broadcast. Bail out before paying the
            // serialization cost; this keeps the send path quiet when the server is idle
            // or nobody is connected.
            if (_peers.IsEmpty || _net == null)
            {
                if (DebugMode)
                    Console.WriteLine($"[NetworkHost] ⚠ BroadcastMessage called but no clients connected. Message type: {message.MessageType}");
                return;
            }

            byte[] bytes;
            using (V12Profiler.BeginZone("NetworkHost.Serialize", V12Profiler.Colors.Runtime))
                bytes = LiteNetWire.Serialize(message);

            if (DebugMode)
                Console.WriteLine($"[NetworkHost] 📡 Broadcasting {message.MessageType} to {_peers.Count} client(s) ({bytes.Length} bytes)");

            int sentCount = 0;
            int skippedCount = 0;

            foreach (var kvp in _peers)
            {
                var peer = kvp.Key;
                if (peer.ConnectionState != ConnectionState.Connected)
                {
                    if (DebugMode)
                        Console.WriteLine($"[NetworkHost]   ⚠ Client not connected, skipping");
                    continue;
                }

                // Don't echo the message back to the client that sent it.
                if (message.SenderToken != null && ReferenceEquals(peer, message.SenderToken))
                {
                    if (DebugMode)
                        Console.WriteLine($"[NetworkHost]   ⏭ Skipping sender client");
                    skippedCount++;
                    continue;
                }

                try
                {
                    // Per-peer cap: MTU discovery makes each peer's maximum
                    // single packet smaller than the global constant at first.
                    var (method, channel) = LiteNetWire.DeliveryFor(message, bytes.Length, peer);
                    SendToPeer(peer, bytes, channel, method);
                    sentCount++;
                    if (DebugMode)
                        Console.WriteLine($"[NetworkHost]   ✅ Sent to {peer}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[NetworkHost]   ❌ Error sending to client {peer}: {ex.GetType().Name}: {ex.Message}");
                }
            }

            if (DebugMode)
                Console.WriteLine($"[NetworkHost] 📊 Broadcast complete: sent={sentCount}, skipped={skippedCount}");
        }

        // ── INetEventListener ──────────────────────────────────────────────────
        /// <summary>
        /// Sends one raw voice frame to every connected client except
        /// <paramref name="excludePlayerId"/> (0 excludes nobody). Called by the host
        /// for its own microphone and as the relay for a client's frames.
        /// </summary>
        public void BroadcastVoice(ReadOnlySpan<byte> packet, long excludePlayerId = 0)
        {
            if (_net is null || packet.Length == 0 || packet.Length > VoicePacket.HeaderSize + VoicePacket.MaxPayloadSize)
                return;

            foreach (var kvp in _peers)
            {
                var peer = kvp.Key;
                if (peer.ConnectionState != ConnectionState.Connected)
                    continue;

                if (excludePlayerId != 0 &&
                    _clientPlayerIds.TryGetValue(peer, out long playerId) &&
                    playerId == excludePlayerId)
                    continue;

                try
                {
                    peer.Send(packet, LiteNetWire.VoiceChannel, DeliveryMethod.Sequenced);
                }
                catch
                {
                    // A peer that vanished mid-frame is not worth logging at voice rates.
                }
            }
        }

        /// <summary>Sends one raw voice frame to a single client.</summary>
        public bool SendVoiceTo(long playerId, ReadOnlySpan<byte> packet)
        {
            if (_net is null || packet.Length == 0 || packet.Length > VoicePacket.HeaderSize + VoicePacket.MaxPayloadSize)
                return false;

            foreach (var pair in _clientPlayerIds)
            {
                if (pair.Value != playerId)
                    continue;

                var target = pair.Key;
                if (target.ConnectionState != ConnectionState.Connected)
                    return false;

                try
                {
                    target.Send(packet, LiteNetWire.VoiceChannel, DeliveryMethod.Sequenced);
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            return false;
        }

        /// <summary>
        /// Send one message to a specific server-assigned player. Returns false
        /// when that player is not connected.
        /// </summary>
        public bool SendToClient(long playerId, MessageDTO message)
        {
            using var _zone = V12Profiler.BeginZone("NetworkHost.SendToClient", V12Profiler.Colors.Runtime);
            if (message == null || _net == null)
                return false;

            NetPeer? target = null;
            foreach (var pair in _clientPlayerIds)
            {
                if (pair.Value != playerId) continue;
                target = pair.Key;
                break;
            }

            if (target == null || target.ConnectionState != ConnectionState.Connected)
                return false;

            try
            {
                byte[] bytes = LiteNetWire.Serialize(message);
                var (method, channel) = LiteNetWire.DeliveryFor(message, bytes.Length, target);
                SendToPeer(target, bytes, channel, method);
                return true;
            }
            catch (Exception ex)
            {
                if (DebugMode)
                    Console.WriteLine($"[NetworkHost] SendToClient({playerId}) failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Unreliable state goes straight to LiteNetLib (it is self-correcting
        /// and must never queue behind old data); everything reliable is paced
        /// per peer so a join snapshot or keyframe cannot leave as one burst.
        /// </summary>
        private void SendToPeer(NetPeer peer, byte[] bytes, byte channel, DeliveryMethod method)
        {
            if (method == DeliveryMethod.Unreliable)
            {
                peer.Send(bytes, channel, method);
                return;
            }

            var queue = _pacedSends.GetOrAdd(peer, _ => new PacedSendQueue(ReliableSendBurstBytes));
            queue.Enqueue(bytes, channel, method);
        }

        private void DrainPacedSends()
        {
            if (_pacedSends.IsEmpty) return;

            foreach (var pair in _pacedSends)
            {
                if (pair.Key.ConnectionState != ConnectionState.Connected) continue;
                try
                {
                    pair.Value.Drain(pair.Key, ReliableSendBytesPerSecond, ReliableSendBurstBytes);
                }
                catch (Exception ex)
                {
                    if (DebugMode) Console.WriteLine($"[NetworkHost] Paced send error: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        public void OnPeerConnected(NetPeer peer)
        {
            using var _zone = V12Profiler.BeginZone("NetworkHost.OnPeerConnected", V12Profiler.Colors.Runtime);
            _peers[peer] = true;

            // Assign a unique player ID to this client
            var playerId = Interlocked.Increment(ref _nextPlayerId);
            _clientPlayerIds[peer] = playerId;

            Console.WriteLine($"[NetworkHost] Client connected from {peer}. Total clients: {_peers.Count}, assigned PlayerId: {playerId}");
            try { OnClientConnected?.Invoke(playerId); } catch { }
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            using var _zone = V12Profiler.BeginZone("NetworkHost.OnPeerDisconnected", V12Profiler.Colors.Runtime);
            long playerId = 0;
            _clientPlayerIds.TryRemove(peer, out playerId);
            _peers.TryRemove(peer, out _);
            _pacedSends.TryRemove(peer, out _);

            Console.WriteLine($"[NetworkHost] Client disconnected from {peer} (PlayerId: {playerId}, reason: {disconnectInfo.Reason}, socketError: {disconnectInfo.SocketErrorCode}, lastPacketAgoMs: {peer.TimeSinceLastPacket}). Total clients: {ClientCount}");
            try { OnClientDisconnected?.Invoke(playerId); } catch { }
        }

        public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            using var _zone = V12Profiler.BeginZone("NetworkHost.OnNetworkError", V12Profiler.Colors.Runtime);
            Console.WriteLine($"[NetworkHost] Network error on {endPoint}: {socketError}");
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
        {
            using var _zone = V12Profiler.BeginZone("NetworkHost.OnNetworkReceive", V12Profiler.Colors.Runtime);

            // Voice frames are their own raw stream on their own channel. They never
            // touch MessageDTO, BSON, or the incoming queue: the poll thread parses,
            // authenticates the speaker, relays, and hands the bytes to the game.
            if (channel == LiteNetWire.VoiceChannel)
            {
                try
                {
                    byte[] data = reader.GetRemainingBytes();
                    if (data.Length > VoicePacket.HeaderSize &&
                        data.Length <= VoicePacket.HeaderSize + VoicePacket.MaxPayloadSize)
                    {
                        long senderId = GetPlayerIdForClient(peer);

                        // Never trust the claimed id: stamp the connection's id so a
                        // client cannot speak as somebody else.
                        if (senderId != 0)
                        {
                            VoicePacket.TryRewriteSpeakerId(data, (uint)senderId);
                            BroadcastVoice(data, senderId);
                        }

                        VoiceReceived?.Invoke(data);
                    }
                }
                catch
                {
                    // A malformed voice frame is dropped; it must never kill the poll loop.
                }
                finally
                {
                    reader.Recycle();
                }

                return;
            }

            try
            {
                var message = LiteNetWire.Deserialize(reader.GetRemainingBytes());
                if (message != null)
                {
                    // Tag the message with the originating NetPeer so BroadcastMessage
                    // can skip echoing it back to the sender.
                    message.SenderToken = peer;
                    _cables.EnqueueIncoming(message);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NetworkHost] Error deserializing message: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                reader.Recycle();
            }
        }

        public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) { }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency) { }

        public void OnConnectionRequest(ConnectionRequest request)
        {
            request.AcceptIfKey(LiteNetWire.ConnectKey);
        }

        public void Stop()
        {
            using var _zone = V12Profiler.BeginZone("NetworkHost.Stop", V12Profiler.Colors.Runtime);
            if (!IsRunning && _net == null) return;

            Console.WriteLine($"[NetworkHost] Stopping...");
            _cts?.Cancel();
            _cables.OnMessageSending -= BroadcastMessage;

            _net?.Stop();
            _peers.Clear();
            _clientPlayerIds.Clear();
            _pacedSends.Clear();
            IsRunning = false;
            Console.WriteLine($"[NetworkHost] Stopped.");
        }

        public void Dispose()
        {
            using var _zone = V12Profiler.BeginZone("NetworkHost.Dispose", V12Profiler.Colors.Runtime);
            Stop();
            _cts?.Dispose();
            _cts = null;
            _net = null;
        }
    }
}
