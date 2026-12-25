using System;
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
    /// LiteNetLib (UDP)-based network client that connects to a NetworkHost and routes
    /// messages through NetworkCables. Lifecycle messages travel on a reliable, ordered
    /// channel; continuous state updates travel on an unreliable channel. Dead
    /// connections are detected by LiteNetLib's DisconnectTimeout instead of an
    /// application-level heartbeat.
    /// </summary>
    public class NetworkClient : IDisposable, INetEventListener
    {
        private readonly string _host;
        private readonly int _port;
        private readonly NetworkCables _cables;
        private NetManager? _net;
        private NetPeer? _peer;
        private CancellationTokenSource? _cts;
        private readonly object _pollLock = new object();
        private bool _pollStarted;
        private int _pollGeneration;
        private bool _everConnected;
        private bool _disposed;
        private volatile bool _reconnecting;
        private int _reconnectAttempts;
        private int _reconnectGeneration;

        /// <summary>
        /// Re-establish the connection after an established link drops (for
        /// example a DisconnectReason.Timeout on a flaky path). Each reconnect
        /// is a fresh join: the host assigns a new player id and sends a new
        /// snapshot. Disable for one-shot clients.
        /// </summary>
        public bool AutoReconnect { get; set; } = true;

        /// <summary>Maximum consecutive reconnect attempts before giving up.</summary>
        public int MaxReconnectAttempts { get; set; } = 6;

        /// <summary>Delay between reconnect attempts.</summary>
        public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(2);

        public bool IsConnected
        {
            get
            {
                try
                {
                    // _peer may be null or may have been disposed concurrently; guard against exceptions
                    return _peer != null && _peer.ConnectionState == ConnectionState.Connected;
                }
                catch (Exception ex)
                {
                    try { Console.WriteLine($"[NetworkClient] IsConnected check failed: {ex.GetType().Name}: {ex.Message}"); } catch { }
                    return false;
                }
            }
        }
        public string Host => _host;
        public int Port => _port;

        // ── Connection lifecycle events ────────────────────────────────────────
        /// <summary>Raised when the connection is successfully established.</summary>
        public event Action? OnConnected;
        /// <summary>Raised when the connection is closed (gracefully or by server).</summary>
        public event Action? OnDisconnected;
        /// <summary>Raised when an outbound connection attempt fails. Argument is the exception.</summary>
        public event Action<Exception>? OnConnectionFailed;

        /// <summary>
        /// Raised on the network poll thread for every voice frame the server sends.
        /// Handlers must be thread safe and must not block.
        /// </summary>
        public event Action<ReadOnlyMemory<byte>>? VoiceReceived;

        /// <summary>
        /// Create a new network client.
        /// </summary>
        /// <param name="host">Host address to connect to.</param>
        /// <param name="port">Port to connect to.</param>
        /// <param name="cables">NetworkCables instance to use. If null, uses NetworkCables.Default.</param>
        public NetworkClient(string host, int port, NetworkCables? cables = null)
        {
            // Defend against hosts that already carry ":port" and/or trailing
            // dots (env vars / CLI typos like "localhost:7777."): without this
            // the endpoint renders doubled ("localhost:7777.:7777") and DNS
            // fails instantly on every attempt.
            _host = NormalizeHost(host);
            _port = port;
            _cables = cables ?? NetworkCables.Default;
        }

        private static string NormalizeHost(string host)
        {
            var h = (host ?? string.Empty).Trim().TrimEnd('.');
            // Strip an embedded ":port" suffix, keeping the explicit port arg.
            // Bracketed IPv6 ("[::1]:7777") and bare multi-colon hosts are left alone.
            if (!h.StartsWith("[", StringComparison.Ordinal) && h.IndexOf(':') == h.LastIndexOf(':'))
            {
                int sep = h.LastIndexOf(':');
                if (sep > 0 && int.TryParse(h.Substring(sep + 1).TrimEnd('.'), out _))
                    h = h.Substring(0, sep).Trim().TrimEnd('.');
            }
            return h;
        }

        /// <summary>
        /// Connect to the host and start sending/receiving messages.
        /// Uses the host/port provided at construction time.
        /// Connection failures are surfaced via <see cref="OnConnectionFailed"/> instead of
        /// propagating as unobserved task exceptions.
        /// </summary>
        public Task ConnectAsync(CancellationToken token = default)
            => ConnectToAsync(_host, _port, token);

        /// <summary>
        /// Connect to a specific host/port and start sending/receiving messages.
        /// Connection failures are surfaced via <see cref="OnConnectionFailed"/> instead of
        /// propagating as unobserved task exceptions.
        /// </summary>
        public Task ConnectAsync(string host, int port, CancellationToken token = default)
            => ConnectToAsync(host, port, token);

        private Task ConnectToAsync(string host, int port, CancellationToken token)
        {
            using var _zone = V12Profiler.BeginZone("NetworkClient.ConnectToAsync", V12Profiler.Colors.Runtime);
            if (IsConnected) return Task.CompletedTask;

            // Tear down any previous attempt cleanly so each retry starts fresh.
            try { StopTransport(); } catch { }

            _cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            _everConnected = false;

            var net = new NetManager(this)
            {
                DisconnectTimeout = 15000,
                MaxConnectAttempts = 5,
                ChannelsCount = LiteNetWire.ChannelCount,
                // Match Resonite's battle-tested settings: 4ms logic tick and
                // accept a peer whose NAT remapped its source port mid-flow
                // (the default drops those packets as unknown and times out).
                UpdateTime = 4,
                AllowPeerAddressChange = true,
            };
            net.Start();
            _net = net;

            Console.WriteLine($"[NetworkClient] Connecting (UDP/LiteNetLib) to {host}:{port}...");
            try
            {
                _peer = net.Connect(host, port, LiteNetWire.ConnectKey);
            }
            catch (Exception ex)
            {
                _peer = null;
                Console.WriteLine($"[NetworkClient] Failed to connect to {host}:{port}: {ex.GetType().Name}: {ex.Message}");
                try { OnConnectionFailed?.Invoke(ex); } catch { }
                return Task.CompletedTask;
            }

            _cables.OnMessageSending += SendMessage;
            StartPolling();
            return Task.CompletedTask;
        }

        private void StartPolling()
        {
            using var _zone = V12Profiler.BeginZone("NetworkClient.StartPolling", V12Profiler.Colors.Runtime);
            // Bind this loop to its own run (token + generation). The old
            // _pollStarted guard had a hole: on a fast Stop/Start cycle the
            // new loop saw "already started" and never launched, then the
            // old loop exited on its cancelled token, leaving the new
            // NetManager with no poller at all (silent transport death:
            // packets queue inside LiteNetLib, nothing is acked, sent or
            // dispatched, and no disconnect is ever detected locally).
            var cts = _cts;
            int generation = Interlocked.Increment(ref _pollGeneration);
            lock (_pollLock) { _pollStarted = true; }
            _ = Task.Run(() =>
            {
                try
                {
                    V12Profiler.SetThreadName("V12 NetClient Poll");
                }
                catch { }
                try
                {
                    while (generation == Volatile.Read(ref _pollGeneration)
                        && cts != null && !cts.IsCancellationRequested)
                    {
                        try
                        {
                            using var _pollZone = V12Profiler.BeginZone("NetworkClient.PollEvents", V12Profiler.Colors.Runtime);
                            _net?.PollEvents();
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[NetworkClient] PollEvents error: {ex.GetType().Name}: {ex.Message}");
                        }
                        Thread.Sleep(5);
                    }
                }
                finally
                {
                    Console.WriteLine(
                        $"[NetworkClient] Poll loop exited (generation={generation}, current={Volatile.Read(ref _pollGeneration)}, cancelled={cts?.IsCancellationRequested == true}).");
                    lock (_pollLock)
                    {
                        if (generation == _pollGeneration) _pollStarted = false;
                    }
                }
            });
        }

        private void SendMessage(MessageDTO message)
        {
            using var _zone = V12Profiler.BeginZone("NetworkClient.SendMessage", V12Profiler.Colors.Runtime, text: message?.MessageType.ToString());
            var peer = _peer;
            if (_net == null || peer == null || peer.ConnectionState != ConnectionState.Connected) return;

            try
            {
                byte[] bytes;
                using (V12Profiler.BeginZone("NetworkClient.Serialize", V12Profiler.Colors.Runtime))
                    bytes = LiteNetWire.Serialize(message);
                var (method, channel) = LiteNetWire.DeliveryFor(message, bytes.Length, peer);
                using (V12Profiler.BeginZone("NetworkClient.peer.Send", V12Profiler.Colors.Runtime))
                    peer.Send(bytes, channel, method);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NetworkClient] Error sending message: {ex.Message}");
            }
        }

        /// <summary>
        /// Sends one raw voice frame to the server, which relays it to the other
        /// clients. Returns false when the connection is not ready or the frame is
        /// the wrong size.
        /// </summary>
        public bool SendVoice(ReadOnlySpan<byte> packet)
        {
            var peer = _peer;
            if (peer is null || peer.ConnectionState != ConnectionState.Connected)
                return false;

            if (packet.Length == 0 || packet.Length > VoicePacket.HeaderSize + VoicePacket.MaxPayloadSize)
                return false;

            try
            {
                peer.Send(packet, LiteNetWire.VoiceChannel, DeliveryMethod.Sequenced);
                return true;
            }
            catch
            {
                // A dead or malformed connection is not worth logging at 50 frames a second.
                return false;
            }
        }

        // ── INetEventListener ──────────────────────────────────────────────────
        public void OnPeerConnected(NetPeer peer)
        {
            using var _zone = V12Profiler.BeginZone("NetworkClient.OnPeerConnected", V12Profiler.Colors.Runtime);
            _peer = peer;
            _everConnected = true;
            _reconnecting = false;
            _reconnectAttempts = 0;
            Console.WriteLine($"[NetworkClient] Connected to {peer}");
            try { OnConnected?.Invoke(); } catch { }
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            using var _zone = V12Profiler.BeginZone("NetworkClient.OnPeerDisconnected", V12Profiler.Colors.Runtime);
            Console.WriteLine($"[NetworkClient] Disconnected from {_host}:{_port} (reason: {disconnectInfo.Reason}, socketError: {disconnectInfo.SocketErrorCode}, lastPacketAgoMs: {peer?.TimeSinceLastPacket ?? -1})");
            _peer = null;
            _cables.OnMessageSending -= SendMessage;

            if (!_everConnected)
            {
                try { OnConnectionFailed?.Invoke(new Exception($"Connection failed: {disconnectInfo.Reason}")) ; } catch { }
            }
            else
            {
                try { OnDisconnected?.Invoke(); } catch { }
            }

            // A previously established link dropped (timeout, protocol error, ...):
            // try to rejoin instead of leaving the client permanently offline.
            if (_everConnected || _reconnecting)
                ScheduleReconnect();
        }

        private void ScheduleReconnect()
        {
            if (!AutoReconnect || _disposed) return;
            if (Interlocked.Increment(ref _reconnectAttempts) > MaxReconnectAttempts)
            {
                _reconnecting = false;
                Console.WriteLine($"[NetworkClient] Giving up reconnecting to {_host}:{_port} after {MaxReconnectAttempts} attempt(s).");
                return;
            }

            _reconnecting = true;
            int attempt = _reconnectAttempts;
            int generation = Interlocked.Increment(ref _reconnectGeneration);
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(ReconnectDelay).ConfigureAwait(false); } catch { return; }
                if (_disposed || !_reconnecting || generation != Volatile.Read(ref _reconnectGeneration) || IsConnected) return;
                Console.WriteLine($"[NetworkClient] Reconnecting to {_host}:{_port} (attempt {attempt}/{MaxReconnectAttempts})...");
                await ConnectToAsync(_host, _port, CancellationToken.None).ConfigureAwait(false);
            });
        }

        public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            using var _zone = V12Profiler.BeginZone("NetworkClient.OnNetworkError", V12Profiler.Colors.Runtime);
            Console.WriteLine($"[NetworkClient] Network error on {endPoint}: {socketError}");
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
        {
            using var _zone = V12Profiler.BeginZone("NetworkClient.OnNetworkReceive", V12Profiler.Colors.Runtime);

            if (channel == LiteNetWire.VoiceChannel)
            {
                try
                {
                    byte[] data = reader.GetRemainingBytes();
                    if (data.Length > VoicePacket.HeaderSize &&
                        data.Length <= VoicePacket.HeaderSize + VoicePacket.MaxPayloadSize)
                        VoiceReceived?.Invoke(data);
                }
                catch
                {
                    // Drop a malformed frame; never disturb the poll loop.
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
                    _cables.EnqueueIncoming(message);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NetworkClient] Error deserializing message: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                reader.Recycle();
            }
        }

        public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) { }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency) { }

        public void OnConnectionRequest(ConnectionRequest request) { }

        public void Disconnect()
        {
            using var _zone = V12Profiler.BeginZone("NetworkClient.Disconnect", V12Profiler.Colors.Runtime);
            Console.WriteLine($"[NetworkClient] Disconnecting from {_host}:{_port}...");

            // Explicit teardown cancels any pending reconnect attempt.
            _reconnecting = false;
            _reconnectAttempts = 0;
            Interlocked.Increment(ref _reconnectGeneration);
            StopTransport();
        }

        /// <summary>
        /// Tears down the current socket/peer without touching reconnect state,
        /// so an in-flight reconnect attempt can build a fresh NetManager.
        /// </summary>
        private void StopTransport()
        {
            // Tell the host we are leaving instead of vanishing. Without this the
            // server only notices after its disconnect timeout, so the objects
            // this client was simulating stay frozen for 15 seconds.
            try { _peer?.Disconnect(); } catch { }

            try { _cts?.Cancel(); } catch { }
            try { _cables.OnMessageSending -= SendMessage; } catch { }
            try { _net?.Stop(); } catch { }
            _peer = null;
        }

        public void Dispose()
        {
            using var _zone = V12Profiler.BeginZone("NetworkClient.Dispose", V12Profiler.Colors.Runtime);
            _disposed = true;
            Disconnect();
            _cts?.Dispose();
            _cts = null;
            _net = null;
        }
    }
}
