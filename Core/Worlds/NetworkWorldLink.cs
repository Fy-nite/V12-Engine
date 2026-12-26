using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using V12.Core.Core.Interfaces;
using V12.Core.NetworkCable;
using V12.Core.Networking;

namespace V12.Core
{
    /// <summary>
    /// One network connection for one <see cref="WorldSession"/>. The host owns a
    /// <see cref="NetworkHost"/> and broadcasts the world snapshot when a client
    /// connects; a client owns a <see cref="NetworkClient"/> and applies the
    /// snapshot and subsequent state. Value-level sync rides the same session
    /// cables through <see cref="SyncNetworkBridge"/>.
    /// </summary>
    public sealed class NetworkWorldLink : IWorldLink, IDisposable
    {
        private readonly WorldSession _session;
        private readonly SyncNetworkBridge _syncBridge;
        private readonly bool _isHost;
        private NetworkHost? _host;
        private NetworkClient? _client;
        private bool _disposed;
        private bool _disconnected;
        private bool _originRequestPending;
        private Action<World, Vector3>? _originRebasedHandler;

        // Chunked join snapshot: "V12S" magic, chunk count, chunk index, then
        // compressed world bytes. Chunking is what lets the transport pace the
        // snapshot instead of blasting the whole world as one reliable burst;
        // a payload without the magic is a legacy full snapshot and applies as-is.
        private static readonly byte[] SnapshotChunkMagic = { (byte)'V', (byte)'1', (byte)'2', (byte)'S' };
        private const int SnapshotChunkHeaderSize = 12;
        private const int SnapshotChunkPayloadSize = 32 * 1024;
        private MemoryStream? _incomingSnapshot;
        private int _incomingSnapshotChunks;
        private int _incomingSnapshotReceived;

        public WorldSession Session => _session;
        public bool IsHost => _isHost;
        public long HostPlayerId => _host?.HostPlayerId ?? 0;

        /// <summary>
        /// Name this peer announces. The host uses it for its own roster entry
        /// at start; a client sends it to the host after the welcome, which
        /// merges it and rebroadcasts the roster. Set before connecting. Empty
        /// falls back to the OS user name on the host and to no announcement on
        /// a client.
        /// </summary>
        public string? LocalPlayerName { get; set; }

        /// <summary>Address this link listens on when hosting; null for a client.</summary>
        public IPAddress? BindAddress => _host?.BindAddress;

        /// <summary>Connected client player ids on a host; empty on a client.</summary>
        public IReadOnlyCollection<long> ConnectedPlayers
            => _host?.ConnectedPlayerIds ?? Array.Empty<long>();

        /// <summary>
        /// When true (the default), the host forwards a client's
        /// <see cref="MessageType.SyncBatch"/> to every other peer, so any peer
        /// can write a <see cref="SyncValue{T}"/> and have the whole session see
        /// it. Conflicts resolve last-write-wins on the packed version stamp.
        /// <para>
        /// This is the transport half of per-entity authority
        /// (<c>docs/PEER_HOSTING_AND_AUTHORITY.md</c> §5): it does not yet ask
        /// whether the sender is allowed to write that value. Until the
        /// <c>CanWrite</c> gate lands, treat this as trusted-session behaviour.
        /// </para>
        /// </summary>
        public bool RelayRemoteValueWrites { get; set; } = true;

        /// <summary>
        /// When true (the default), the join snapshot is sent as bounded
        /// <see cref="SnapshotChunkPayloadSize"/> chunks so the transport can pace
        /// it. The receiving side reassembles transparently and also accepts a
        /// legacy unchunked snapshot. Turn it off only to talk to an older peer.
        /// </summary>
        public bool ChunkWorldSnapshots { get; set; } = true;

        /// <summary>Raised on the network poll thread; queue work onto the game thread.</summary>
        public event Action<long>? ClientJoined;

        /// <summary>Raised on the network poll thread; queue work onto the game thread.</summary>
        public event Action<long>? ClientLeft;

        /// <summary>Host-side command received from a connected player, raised on the game thread.</summary>
        public event Action<long, MessageDTO>? CommandReceived;

        /// <summary>Client-side message outside the built-in world protocol, raised on the game thread.</summary>
        public event Action<MessageDTO>? ServerMessage;

        /// <summary>
        /// Raised on the network poll thread when a client link drops or fails
        /// to connect. Queue onto the game thread before touching the world.
        /// Fires at most once per link; a deliberate <see cref="Dispose"/> does
        /// not raise it.
        /// </summary>
        public event Action? Disconnected;

        /// <summary>
        /// Raised on the network poll thread for every voice frame this peer should
        /// hear. On the host that includes frames relayed from clients; on a client it
        /// includes the host's voice and every other client's relayed voice. The
        /// frame still carries the speaker's server-assigned id in its header.
        /// </summary>
        public event Action<ReadOnlyMemory<byte>>? VoiceFrameReceived;

        public bool IsConnected => _isHost
            ? _host?.ClientCount > 0
            : _client?.IsConnected == true;

        private NetworkWorldLink(WorldSession session, bool isHost)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _isHost = isHost;

            // MessageDTO and V12 component payloads need the V12 BSON conventions
            // before the first snapshot or batch is serialized.
            BsonConfig.Initialize();

            _syncBridge = new SyncNetworkBridge(
                session.Sync,
                session.Cables,
                $"networkcables://world/{session.Descriptor.WorldId:N}/sync",
                isHost
                    ? message => _host?.GetServerAssignedPlayerId(message) ?? 0L
                    : null);

            if (isHost)
            {
                // Client-authored values are only accepted for elements that
                // client simulates. Without this, any peer could write any value.
                session.Sync.AcceptIncomingKey = AcceptValueKeyFrom;
            }

            session.Cables.OnMessageReceived += OnMessageReceived;
            session.Link = this;
        }

        /// <summary>Start a world host listening on <paramref name="port"/> on every interface.</summary>
        public static NetworkWorldLink Host(WorldSession session, int port, string? localPlayerName = null)
            => Host(session, IPAddress.Any, port, localPlayerName);

        /// <summary>
        /// Start a world host listening only on <paramref name="bindAddress"/>.
        /// <see cref="IPAddress.Any"/> is every IPv4 interface.
        /// </summary>
        public static NetworkWorldLink Host(WorldSession session, IPAddress bindAddress, int port,
            string? localPlayerName = null)
        {
            var link = new NetworkWorldLink(session, isHost: true);
            if (!string.IsNullOrWhiteSpace(localPlayerName))
                link.LocalPlayerName = localPlayerName;
            link.StartHost(bindAddress, port);
            return link;
        }

        /// <summary>
        /// Start a world host listening only on <paramref name="bindAddress"/>
        /// (an IP literal, host name, or <c>any</c> for every interface).
        /// See <see cref="NetworkHost.ResolveBindAddress"/>.
        /// </summary>
        public static NetworkWorldLink Host(WorldSession session, string bindAddress, int port,
            string? localPlayerName = null)
            => Host(session, NetworkHost.ResolveBindAddress(bindAddress), port, localPlayerName);

        /// <summary>Connect a client session to a world host.</summary>
        public static NetworkWorldLink Connect(WorldSession session, string host, int port,
            string? localPlayerName = null)
        {
            var link = new NetworkWorldLink(session, isHost: false);
            if (!string.IsNullOrWhiteSpace(localPlayerName))
                link.LocalPlayerName = localPlayerName;
            link.StartClient(host, port);
            return link;
        }

        private void StartHost(IPAddress bindAddress, int port)
        {
            _session.Authority = WorldAuthority.Hosted;

            _host = new NetworkHost(bindAddress, port, _session.Cables);

            // The host's writer identity is its server-assigned player id, so
            // host writes have a stable stamp that clients can order against.
            // Never let it collapse to 0, which is the "unassigned" sentinel.
            ushort hostWriter = (ushort)(_host.HostPlayerId & 0xFFFF);
            _session.Sync.WriterId = hostWriter == 0 ? (ushort)1 : hostWriter;

            // The host is a player like any other: give it a roster entry so
            // clients learn it from the welcome and local code can resolve it.
            _session.Players.GetOrAdd(
                new PlayerId(_host.HostPlayerId),
                AnnouncedName(),
                isHost: true);

            _host.OnClientConnected += OnClientConnected;
            _host.OnClientDisconnected += OnClientDisconnected;
            _host.VoiceReceived += OnHostVoiceReceived;
            _originRebasedHandler = (_, shift) => BroadcastOriginShift(shift);
            _session.World.OriginRebased += _originRebasedHandler;
            _host.OnStartFailed += ex =>
                GameRoot.Log.Error(ex, "World host '{World}' failed to start", _session.World.WorldName);
            _ = _host.StartAsync();
        }

        private void StartClient(string host, int port)
        {
            _session.Authority = WorldAuthority.Remote;

            _client = new NetworkClient(host, port, _session.Cables);
            _client.OnConnected += () =>
                GameRoot.Log.Information("World link connected to {Host}:{Port}", host, port);
            _client.OnDisconnected += () =>
            {
                GameRoot.Log.Warning("World link disconnected from {Host}:{Port}", host, port);
                RaiseDisconnected();
            };
            _client.OnConnectionFailed += ex =>
            {
                GameRoot.Log.Warning(ex, "World link failed to connect to {Host}:{Port}", host, port);
                RaiseDisconnected();
            };
            _client.VoiceReceived += OnClientVoiceReceived;
            _ = _client.ConnectAsync();
        }

        /// <summary>Raise <see cref="Disconnected"/> at most once, and never after a deliberate dispose.</summary>
        private void RaiseDisconnected()
        {
            if (_disconnected || _disposed) return;
            _disconnected = true;
            Disconnected?.Invoke();
        }

        /// <summary>Name the host roster starts with: the announced one, else the OS user name.</summary>
        private string AnnouncedName()
        {
            if (!string.IsNullOrWhiteSpace(LocalPlayerName)) return LocalPlayerName!.Trim();
            return string.IsNullOrWhiteSpace(Environment.UserName) ? "Host" : Environment.UserName;
        }

        private void OnHostVoiceReceived(ReadOnlyMemory<byte> frame)
            => VoiceFrameReceived?.Invoke(frame);

        private void OnClientVoiceReceived(ReadOnlyMemory<byte> frame)
            => VoiceFrameReceived?.Invoke(frame);

        private void OnClientConnected(long playerId)
        {
            _session.PlayersConnected = _host?.ClientCount ?? 0;
            GameRoot.Log.Information(
                "World '{World}' accepted client {PlayerId} ({Count} connected)",
                _session.World.WorldName, playerId, _session.PlayersConnected);

            // This callback runs on the LiteNetLib poll thread. Compressing the
            // snapshot there walked the world tree while the game thread was
            // mutating it (torn reads, collection-modified throws whose failure
            // was swallowed by the host, leaving a silent half-join). Move the
            // whole join burst onto the game thread, after the current update.
            _session.World.EnqueueAfterUpdate(() => SendJoinBurst(playerId));
        }

        private void SendJoinBurst(long playerId)
        {
            if (_disposed) return;

            // The peer may have left before this deferred burst ran; its
            // disconnect already fired. Re-adding it would leave a ghost.
            if (_host == null || !_host.ConnectedPlayerIds.Contains(playerId)) return;

            try
            {
                // Roster first: the welcome below carries the full list,
                // including this player.
                var player = _session.Players.GetOrAdd(new PlayerId(playerId));

                // The joining client needs its server-assigned id before any
                // authority state is useful; the link applies it on receipt.
                SendWelcome(playerId);

                // Send the snapshot to the joining peer only. Broadcasting it here
                // replaces every existing client's world whenever anyone joins:
                // their local references (own avatar, controller target) point at
                // elements the new snapshot just replaced, so their own body
                // reappears and stops following the rig.
                SendSnapshot(playerId);
                ClientJoined?.Invoke(playerId);

                // Existing peers learn the newcomer. The joiner already has the
                // full roster from its welcome; GetOrAdd makes this idempotent.
                BroadcastPlayerJoin(player);

                // The snapshot carries component state, so a late joiner already
                // has most values. Send one full keyframe anyway: values that are
                // not in the snapshot (explicit SyncValue<T>, or [Sync][BsonIgnore]
                // fields) would otherwise never reach a client that joined after
                // they changed. The client registers keys while applying the
                // snapshot, so this batch arrives after the registry knows them.
                _session.Sync.MarkAllDirty();

                // Tell the new client who simulates what. Without this it would
                // treat every delegated element as host-owned until the next change.
                foreach (var assignment in _session.Authorities.Snapshot())
                    _host?.SendToClient(playerId, CreateAuthorityMessage(assignment));
            }
            catch (Exception ex)
            {
                GameRoot.Log.Error(ex,
                    "Join burst failed for client {PlayerId} on world '{World}'",
                    playerId, _session.World.WorldName);
            }
        }

        private void SendWelcome(long playerId)
        {
            var me = _session.Players.Find(new PlayerId(playerId));
            var welcome = new PlayerWelcomeDTO
            {
                PlayerId = playerId,
                WorldId = _session.World.Id,
                DisplayName = me?.DisplayName ?? "",
                // The full roster, so a late joiner starts knowing everyone
                // instead of waiting for the next join.
                Players = _session.Players.All.Select(p => new PlayerInfoDTO
                {
                    PlayerId = p.Id.Value,
                    DisplayName = p.DisplayName,
                    IsHost = p.IsHost,
                    StableId = p.StableId,
                }).ToList(),
            };
            var bytes = AncientCompressor.Compress(welcome);
            var message = new MessageDTO
            {
                MessageType = MessageType.PlayerWelcome,
                Message = bytes,
            };
            _host?.SendToClient(playerId, message);
        }

        private void OnClientDisconnected(long playerId)
        {
            _session.PlayersConnected = _host?.ClientCount ?? 0;
            GameRoot.Log.Information(
                "World '{World}' lost client {PlayerId} ({Count} connected)",
                _session.World.WorldName, playerId, _session.PlayersConnected);

            // Reclaim everything this player was simulating before the game sees
            // the leave event, so a disconnect cannot leave an element frozen on
            // the remaining peers.
            ReleaseAuthorityForClient(playerId);

            // Tell the remaining peers which player left. Nothing in the engine
            // ever sent PlayerLeave before, so a departed player's avatar stayed
            // frozen on every other client forever and rejoins stacked ghosts.
            try
            {
                var leave = new PlayerLeaveDTO { PlayerId = playerId };
                _session.Cables.SendData(new MessageDTO
                {
                    MessageType = MessageType.PlayerLeave,
                    Message = AncientCompressor.Compress(leave),
                });
            }
            catch (Exception ex)
            {
                GameRoot.Log.Warning(ex, "PlayerLeave broadcast failed for {PlayerId}", playerId);
            }

            // Drop the roster entry on this (poll) thread; the registry is
            // thread-safe and documents that its events fire here. The game's
            // own ClientLeft handling still runs later on the game thread.
            _session.Players.Remove(new PlayerId(playerId));

            ClientLeft?.Invoke(playerId);
        }

        private void ReleaseAuthorityForClient(long playerId)
        {
            var released = _session.Authorities.ReleaseAllFor(playerId);
            if (released.Count == 0) return;

            foreach (var assignment in released)
                BroadcastAuthority(assignment);

            GameRoot.Log.Information(
                "World '{World}' handed {Count} element(s) from player {PlayerId} back to the host",
                _session.World.WorldName, released.Count, playerId);
        }

        private void SendSnapshot(long playerId)
        {
            if (_disposed) return;

            GameRoot.Log.Information(
                "World '{World}' sending snapshot to player {PlayerId}: {Roots} root element(s)",
                _session.World.WorldName, playerId, _session.World.Root.Count);

            byte[] payload = AncientCompressor.Compress(_session.World);
            bool sent = true;

            if (!ChunkWorldSnapshots || payload.Length <= SnapshotChunkPayloadSize)
            {
                sent = SendWorldSync(playerId, payload);
            }
            else
            {
                int chunks = (payload.Length + SnapshotChunkPayloadSize - 1) / SnapshotChunkPayloadSize;
                for (int i = 0; i < chunks && sent; i++)
                {
                    int offset = i * SnapshotChunkPayloadSize;
                    int length = Math.Min(SnapshotChunkPayloadSize, payload.Length - offset);

                    var chunk = new byte[SnapshotChunkHeaderSize + length];
                    SnapshotChunkMagic.CopyTo(chunk, 0);
                    BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(4), chunks);
                    BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(8), i);
                    payload.AsSpan(offset, length).CopyTo(chunk.AsSpan(SnapshotChunkHeaderSize));

                    sent = SendWorldSync(playerId, chunk);
                }
            }

            if (!sent)
                GameRoot.Log.Warning(
                    "World '{World}' could not send the join snapshot to player {PlayerId}",
                    _session.World.WorldName, playerId);
        }

        private bool SendWorldSync(long playerId, byte[] payload)
            => _host?.SendToClient(playerId, new MessageDTO
            {
                Sender = new Uri("networkcables://worldhost"),
                MessageType = MessageType.WorldSync,
                Message = payload,
            }) == true;

        /// <summary>Client → host message.</summary>
        public bool SendToServer(MessageDTO message)
        {
            if (_isHost || _disposed || message == null) return false;
            _session.Cables.SendData(message);
            return true;
        }

        /// <summary>
        /// Sends one raw voice frame. A host broadcasts it to every client; a client
        /// sends it to the host, which relays it to the others. Voice is always star
        /// relay for now, which keeps NAT behaviour identical to the rest of netcode.
        /// </summary>
        public bool SendVoice(ReadOnlySpan<byte> packet)
        {
            if (_disposed || packet.Length == 0) return false;

            if (_isHost)
            {
                _host?.BroadcastVoice(packet);
                return _host is not null;
            }

            return _client?.SendVoice(packet) == true;
        }

        /// <summary>Host → one connected player message.</summary>
        public bool SendToClient(long playerId, MessageDTO message)
        {
            if (!_isHost || _disposed || message == null) return false;
            return _host?.SendToClient(playerId, message) == true;
        }

        /// <summary>
        /// Host only: make <paramref name="playerId"/> the simulating user for
        /// <paramref name="element"/>, or pass 0 to hand it back to the host.
        /// The assignment is applied locally and broadcast, so the new owner
        /// starts simulating and every other peer stops.
        /// </summary>
        /// <returns>false when this peer is not the host, or the element has no
        /// stable <c>Uid</c> and therefore cannot be delegated.</returns>
        public bool AssignSimulatingUser(IWorldElement element, long playerId)
        {
            if (!_isHost || _disposed || element is null) return false;
            if (playerId != 0 && element.Uid == Guid.Empty) return false;

            long epoch = _session.Authorities.Assign(_session.World, element, playerId);
            BroadcastAuthority(new EntityAssignment(
                _session.World.Id, element.Uid, playerId, epoch));
            return true;
        }

        /// <summary>
        /// Host: record which avatar element a player drives and rebroadcast the
        /// roster entry, so that peer can bind its body. Returns false when not
        /// hosting or the player is unknown; an unchanged value is a success.
        /// </summary>
        public bool PublishPlayerAvatar(PlayerId playerId, Guid avatarUid)
        {
            if (!_isHost || _disposed) return false;

            var player = _session.Players.Find(playerId);
            if (player == null) return false;

            if (_session.Players.SetAvatarUid(playerId, avatarUid))
                BroadcastPlayerJoin(player);

            return true;
        }

        /// <summary>
        /// Client: ask the host to make this peer the element's simulating user.
        /// The host grants only when the element is unowned or already yours, so
        /// the first grab wins; the grant arrives as an
        /// <see cref="MessageType.EntityAuthority"/> message and is what actually
        /// starts local simulation.
        /// </summary>
        public bool RequestSimulatingUser(IWorldElement element)
            => SendAuthorityRequest(element, release: false);

        /// <summary>Client: tell the host it is done with the element.</summary>
        public bool ReleaseSimulatingUser(IWorldElement element)
            => SendAuthorityRequest(element, release: true);

        private bool SendAuthorityRequest(IWorldElement element, bool release)
        {
            if (_isHost || _disposed || element is null || element.Uid == Guid.Empty)
                return false;

            return SendToServer(new MessageDTO
            {
                Sender = new Uri("networkcables://client"),
                MessageType = MessageType.EntityAuthorityRequest,
                Message = AncientCompressor.Compress(new EntityAuthorityRequestDTO
                {
                    EntityUid = element.Uid,
                    Release = release,
                }),
            });
        }

        private void BroadcastAuthority(EntityAssignment assignment)
        {
            _session.Cables.SendData(CreateAuthorityMessage(assignment));
        }

        private static MessageDTO CreateAuthorityMessage(EntityAssignment assignment)
        {
            return new MessageDTO
            {
                Sender = new Uri("networkcables://worldhost"),
                MessageType = MessageType.EntityAuthority,
                Message = AncientCompressor.Compress(new EntityAuthorityDTO
                {
                    WorldId = assignment.WorldId,
                    EntityUid = assignment.EntityUid,
                    SimulatingPlayerId = assignment.SimulatingPlayerId,
                    Epoch = assignment.Epoch,
                }),
            };
        }

        /// <summary>Host-side dispatch: commands, client value writes, client
        /// poses and authority requests. Callers wrap this in a try/catch, so a
        /// bad payload costs one message instead of the whole simulation step.</summary>
        private void HandleHostMessage(MessageDTO message)
        {
            // The host only accepts commands from clients, never snapshots
            // or state that could overwrite its authoritative world.
            if (message.MessageType == MessageType.Command)
            {
                long playerId = _host?.GetServerAssignedPlayerId(message) ?? 0;
                if (playerId != 0)
                    CommandReceived?.Invoke(playerId, message);
                return;
            }

            // Client-authored value writes. The bridge applies only the keys
            // this peer is allowed to write; forward exactly those to the
            // rest of the session. NetworkHost.BroadcastMessage skips the
            // origin peer via SenderToken, so the writer is not echoed.
            if (RelayRemoteValueWrites && message.MessageType == MessageType.SyncBatch)
            {
                RelayValueBatchFromClient(message);
                return;
            }

            // Client-authored element poses: the simulating user's transform.
            if (message.MessageType == MessageType.WorldElementUpdate)
            {
                RelayElementUpdatesFromClient(message);
                return;
            }

            // A client asking for (or giving back) a simulating user.
            if (message.MessageType == MessageType.EntityAuthorityRequest)
            {
                long playerId = _host?.GetServerAssignedPlayerId(message) ?? 0;
                if (playerId != 0)
                    HandleAuthorityRequest(playerId, message);
                return;
            }

            // A client telling us who it is.
            if (message.MessageType == MessageType.PlayerProfile)
            {
                HandlePlayerProfile(message);
                return;
            }

            // A client asking the host to re-centre the shared floating-origin
            // bubble (its local player crossed the threshold).
            if (message.MessageType == MessageType.WorldOriginRequest)
            {
                long playerId = _host?.GetServerAssignedPlayerId(message) ?? 0;
                if (playerId != 0)
                    HandleOriginRequest(message);
            }
        }

        private void BroadcastOriginShift(Vector3 shift)
        {
            if (!_isHost || _disposed || _host == null) return;
            if (!float.IsFinite(shift.X) || !float.IsFinite(shift.Y) || !float.IsFinite(shift.Z))
                return;
            if (shift.LengthSquared() < 1e-4f) return;

            _session.Cables.SendData(new MessageDTO
            {
                Sender = new Uri("networkcables://worldhost"),
                MessageType = MessageType.WorldOriginShift,
                Message = AncientCompressor.Compress(new WorldOriginShiftDTO
                {
                    X = shift.X,
                    Y = shift.Y,
                    Z = shift.Z,
                }),
            });
        }

        private void HandleOriginRequest(MessageDTO message)
        {
            var dto = AncientCompressor.Decompress<WorldOriginShiftDTO>(message.Message);
            if (dto == null) return;

            var shift = new Vector3(dto.X, dto.Y, dto.Z);
            if (!float.IsFinite(shift.X) || !float.IsFinite(shift.Y) || !float.IsFinite(shift.Z))
                return;
            // A vertical shift would move the ground/player height; only the
            // horizontal bubble recentre is meaningful here. Cap it to the order
            // of the bubble scale so a bad client request cannot throw the world
            // arbitrarily far.
            float horizontal = shift.X * shift.X + shift.Z * shift.Z;
            if (horizontal < 1f || horizontal > 4_000_000f)
                return;

            _session.World.RebaseOrigin(new Vector3(shift.X, 0f, shift.Z));
        }

        private void ApplyOriginShift(MessageDTO message)
        {
            var dto = AncientCompressor.Decompress<WorldOriginShiftDTO>(message.Message);
            if (dto == null) return;

            var shift = new Vector3(dto.X, dto.Y, dto.Z);
            if (!float.IsFinite(shift.X) || !float.IsFinite(shift.Y) || !float.IsFinite(shift.Z))
                return;

            _originRequestPending = false;
            if (_session.World.RebaseOrigin(new Vector3(shift.X, 0f, shift.Z)))
                GameRoot.Log?.Information(
                    "World '{World}' applied host origin shift ({X:F1}, {Z:F1}); origin now ({OX:F1}, {OZ:F1}).",
                    _session.World.WorldName, shift.X, shift.Z,
                    _session.World.Origin.X, _session.World.Origin.Z);
        }

        /// <summary>
        /// Client: ask the host to re-centre the shared floating-origin bubble by
        /// <paramref name="shift"/> (the local player's horizontal position).
        /// The host applies it and broadcasts the authoritative shift back; the
        /// client's bubble component waits for that message instead of rebasing
        /// on its own, so every peer stays in one coordinate frame.
        /// </summary>
        public bool RequestOriginRebase(Vector3 shift)
        {
            if (_isHost || _disposed || _originRequestPending) return false;
            if (!float.IsFinite(shift.X) || !float.IsFinite(shift.Y) || !float.IsFinite(shift.Z))
                return false;
            float horizontal = shift.X * shift.X + shift.Z * shift.Z;
            if (horizontal < 1f) return false;

            bool sent = SendToServer(new MessageDTO
            {
                Sender = new Uri("networkcables://client"),
                MessageType = MessageType.WorldOriginRequest,
                Message = AncientCompressor.Compress(new WorldOriginShiftDTO
                {
                    X = shift.X,
                    Y = shift.Y,
                    Z = shift.Z,
                }),
            });
            if (sent) _originRequestPending = true;
            return sent;
        }

        private void OnMessageReceived(MessageDTO message)
        {
            if (_disposed || message?.Message == null) return;

            if (_isHost)
            {
                // A malformed packet from any peer must never escape into the
                // session's replication pump: one throw here aborts the host's
                // fixed step (the client branch below has always been guarded).
                try
                {
                    HandleHostMessage(message);
                }
                catch (Exception ex)
                {
                    GameRoot.Log?.Warning(ex,
                        "V12 NetworkWorldLink: dropped a malformed host-side '{Type}' message from a peer",
                        message.MessageType);
                }

                return;
            }

            try
            {
                if (message.MessageType == MessageType.WorldSync && TryConsumeSnapshotChunk(message))
                    return;

                // Keep the roster current without consuming the message: the
                // PlayerJoin/PlayerLeave cases still fall through to
                // ServerMessage for game handlers (the legacy player path
                // listens for PlayerLeave there).
                if (message.MessageType == MessageType.PlayerJoin)
                    ApplyPlayerJoin(message);
                else if (message.MessageType == MessageType.PlayerLeave)
                    ApplyPlayerLeave(message);

                switch (message.MessageType)
                {
                    case MessageType.WorldSync:
                        ApplyWorldSync(message);
                        break;
                    case MessageType.WorldElementUpdate:
                        ApplyElementUpdates(message);
                        break;
                    case MessageType.WorldDelta:
                        ApplyWorldDelta(message);
                        break;
                    case MessageType.ComponentRemoved:
                        ApplyComponentRemovals(message);
                        break;
                    case MessageType.WorldUpdate:
                        ApplyComponentBatch(message);
                        break;
                    case MessageType.EntityAuthority:
                        ApplyEntityAuthority(message);
                        break;
                    case MessageType.WorldOriginShift:
                        ApplyOriginShift(message);
                        break;
                    case MessageType.PlayerWelcome:
                        // The link is the only place that knows the server's
                        // assignment, and every client-simulation gate keys off
                        // LocalPlayerId (authority claims, value-write permission,
                        // delegated element ticking). Samples used to set it by
                        // hand after handling the message; doing it here makes a
                        // plain engine link usable on its own.
                        ApplyPlayerWelcome(message);
                        ServerMessage?.Invoke(message);
                        break;
                    default:
                        ServerMessage?.Invoke(message);
                        break;
                }
            }
            catch (Exception ex)
            {
                GameRoot.Log.Error(ex, "World link failed to apply {Type}", message.MessageType);
            }
        }

        /// <summary>Adopt the server-assigned player id carried by PlayerWelcome.</summary>
        private void ApplyPlayerWelcome(MessageDTO message)
        {
            // Games receive this same MessageType through ServerMessage and
            // historically piggybacked their own welcome payload on it (e.g.
            // the samples' JSON PlayerWelcome). A payload that is not shaped
            // like one of ours is theirs, not a malformed engine welcome:
            // leave it to the ServerMessage subscribers without warning.
            if (!LooksLikeEngineWelcome(message.Message))
            {
                GameRoot.Log?.Debug(
                    "World link ignoring a non-engine PlayerWelcome payload ({Bytes} bytes); it belongs to a ServerMessage subscriber",
                    message.Message?.Length ?? 0);
                return;
            }

            try
            {
                var welcome = AncientCompressor.Decompress<PlayerWelcomeDTO>(message.Message);
                if (welcome == null) return;

                _session.LocalPlayerId = welcome.PlayerId;

                // Mirror the host's roster: self first (the welcome is also how
                // this peer learns its own name), then everyone sent with it.
                if (welcome.PlayerId != 0)
                    _session.Players.GetOrAdd(new PlayerId(welcome.PlayerId), welcome.DisplayName);

                if (welcome.Players != null)
                {
                    foreach (var info in welcome.Players)
                    {
                        if (info == null || info.PlayerId == 0) continue;
                        MergePlayerInfo(info);
                    }
                }

                // Announce ourselves: the host may only have a placeholder name
                // for this peer. It merges the profile and rebroadcasts.
                if (welcome.PlayerId != 0 && !string.IsNullOrWhiteSpace(LocalPlayerName))
                {
                    var self = _session.Players.GetOrAdd(
                        new PlayerId(welcome.PlayerId), LocalPlayerName);
                    SendToServer(new MessageDTO
                    {
                        Sender = new Uri("networkcables://client"),
                        MessageType = MessageType.PlayerProfile,
                        Message = AncientCompressor.Compress(new PlayerProfileDTO
                        {
                            DisplayName = self.DisplayName,
                            StableId = self.StableId,
                        }),
                    });
                }

                GameRoot.Log.Information(
                    "World '{World}' joined as player {PlayerId}",
                    _session.World.WorldName, welcome.PlayerId);
            }
            catch (Exception ex)
            {
                GameRoot.Log.Warning(ex, "World link could not parse PlayerWelcome");
            }
        }

        /// <summary>
        /// Host: a client told us who it is. The sender id comes from the peer
        /// mapping, never from the payload, so a client cannot rename another.
        /// </summary>
        private void HandlePlayerProfile(MessageDTO message)
        {
            long playerId = _host?.GetServerAssignedPlayerId(message) ?? 0;
            if (playerId == 0) return;

            var profile = AncientCompressor.Decompress<PlayerProfileDTO>(message.Message);
            if (profile == null) return;

            var player = _session.Players.GetOrAdd(new PlayerId(playerId), profile.DisplayName);
            if (!string.IsNullOrWhiteSpace(profile.StableId))
                player.StableId = profile.StableId;

            // Same message as a join: clients merge by id, so it doubles as an
            // update (the sender already holds the value and ignores it).
            BroadcastPlayerJoin(player);
        }

        /// <summary>Host: tell every peer about a newcomer.</summary>
        private void BroadcastPlayerJoin(Player player)
        {
            _session.Cables.SendData(new MessageDTO
            {
                Sender = new Uri("networkcables://worldhost"),
                MessageType = MessageType.PlayerJoin,
                Message = AncientCompressor.Compress(new PlayerInfoDTO
                {
                    PlayerId = player.Id.Value,
                    DisplayName = player.DisplayName,
                    IsHost = player.IsHost,
                    StableId = player.StableId,
                    AvatarUid = player.AvatarUid,
                }),
            });
        }

        /// <summary>Client: one roster entry arrived (the message still reaches ServerMessage).</summary>
        private void ApplyPlayerJoin(MessageDTO message)
        {
            var info = AncientCompressor.Decompress<PlayerInfoDTO>(message.Message);
            if (info == null || info.PlayerId == 0) return;
            MergePlayerInfo(info);
        }

        /// <summary>Merge a roster entry: add, or update the fields that were sent.</summary>
        private Player MergePlayerInfo(PlayerInfoDTO info)
        {
            var player = _session.Players.GetOrAdd(
                new PlayerId(info.PlayerId), info.DisplayName, info.IsHost);
            if (info.AvatarUid != Guid.Empty)
                _session.Players.SetAvatarUid(player.Id, info.AvatarUid);
            return player;
        }

        /// <summary>Client: a player left; drop the roster entry.</summary>
        private void ApplyPlayerLeave(MessageDTO message)
        {
            var dto = AncientCompressor.Decompress<PlayerLeaveDTO>(message.Message);
            if (dto == null || dto.PlayerId == 0) return;
            _session.Players.Remove(new PlayerId(dto.PlayerId));
        }

        /// <summary>
        /// True when the payload is shaped like an engine welcome: either
        /// Brotli-wrapped BSON (<c>V12C</c> magic) or a raw BSON document
        /// (self-describing int32 length covering the whole payload and a
        /// trailing terminator). JSON game payloads fail both checks.
        /// </summary>
        private static bool LooksLikeEngineWelcome(byte[]? data)
        {
            if (data is null || data.Length < 5)
                return false;

            if (data.Length >= 4 && data[0] == 0x56 && data[1] == 0x31 && data[2] == 0x32 && data[3] == 0x43)
                return true; // "V12C"

            return BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0, 4)) == data.Length
                && data[data.Length - 1] == 0;
        }

        /// <summary>
        /// Consumes one chunk of a chunked join snapshot. Returns true while the
        /// snapshot is still incomplete; false when the message is not a chunk
        /// (legacy full snapshot) or when the last chunk was just reassembled
        /// into <c>message.Message</c>. Chunks travel ReliableOrdered on one
        /// channel, so they arrive in order; the index check only restarts on a
        /// genuinely new or broken sequence.
        /// </summary>
        private bool TryConsumeSnapshotChunk(MessageDTO message)
        {
            byte[]? data = message.Message;
            if (data == null || data.Length < SnapshotChunkHeaderSize) return false;
            if (data[0] != SnapshotChunkMagic[0] || data[1] != SnapshotChunkMagic[1] ||
                data[2] != SnapshotChunkMagic[2] || data[3] != SnapshotChunkMagic[3])
                return false;

            int total = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
            int index = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8));
            if (total <= 0 || index < 0 || index >= total) return false;

            if (index == 0 || _incomingSnapshot == null ||
                _incomingSnapshotChunks != total || _incomingSnapshotReceived != index)
            {
                _incomingSnapshot?.Dispose();
                _incomingSnapshot = new MemoryStream();
                _incomingSnapshotChunks = total;
                _incomingSnapshotReceived = 0;
            }

            _incomingSnapshot.Write(data, SnapshotChunkHeaderSize, data.Length - SnapshotChunkHeaderSize);
            _incomingSnapshotReceived++;

            if (_incomingSnapshotReceived < _incomingSnapshotChunks)
                return true;

            message.Message = _incomingSnapshot.ToArray();
            _incomingSnapshot.Dispose();
            _incomingSnapshot = null;
            _incomingSnapshotChunks = 0;
            _incomingSnapshotReceived = 0;
            return false;
        }

        private void ApplyWorldSync(MessageDTO message)
        {
            // A full snapshot supersedes any partially received chunked one.
            _incomingSnapshot?.Dispose();
            _incomingSnapshot = null;
            _incomingSnapshotChunks = 0;
            _incomingSnapshotReceived = 0;

            var incoming = AncientCompressor.Decompress<World>(message.Message);
            if (incoming == null) return;

            GameRoot.Instance?.WorldManager.RebindWorldId(_session, incoming.Id);

            // Local-only subtrees (the local player rig, editor helpers) are
            // marked NonPersistent and are deliberately absent from the host
            // snapshot. Keep them across a snapshot replacement, under the same
            // parent path they had before.
            var localOnly = new List<PreservedElement>();
            foreach (var root in _session.World.Root)
                CollectLocalOnly(root, new List<string>(), localOnly);

            GameRoot.Log.Information(
                "World '{World}' applying snapshot: {Incoming} incoming root(s), {Local} local-only subtree(s)",
                _session.World.WorldName, incoming.Root.Count, localOnly.Count);

            // Unsubscribe from the old tree before replacing it, otherwise the
            // dirty tracker keeps handlers on elements that are no longer in the world.
            _session.Dirty.UntrackWorld(_session.World);

            // Take preserved subtrees out of the old tree first so the teardown
            // below only touches elements the snapshot discards.
            foreach (var preserved in localOnly)
            {
                if (preserved.Element.Parent != null)
                    preserved.Element.Parent.RemoveChild(preserved.Element);
                else
                    _session.World.RemoveElement(preserved.Element);
            }

            // Discarded old elements own components, physics bodies and sync
            // values; tear them down before ReplaceFrom drops the tree.
            _session.World.DetachAll();

            _session.World.ReplaceFrom(incoming);
            // ReplaceFrom copies only the element tree; carry the host's
            // double-precision floating-origin bubble across too.
            _session.World.RestoreOrigin(incoming.Origin, incoming.OriginRebaseCount);

            // Peer-local preserved elements carry this peer's sequential ids,
            // which overlap the host's numeric id space. Renumber any that
            // collide with an incoming id (identity is the uid) or the world
            // id index silently shadows the replicated element.
            var incomingIds = new HashSet<long>();
            foreach (var root in _session.World.Root)
                CollectElementIds(root, incomingIds);

            foreach (var preserved in localOnly)
            {
                var parent = ResolveParent(_session.World, preserved.ParentPath);
                if (parent != null)
                    parent.AddChild(preserved.Element);
                else
                    _session.World.AddElement(preserved.Element);
            }

            foreach (var preserved in localOnly)
                RenumberCollidingSubtree(preserved.Element, incomingIds);

            _session.World.SpawnPosition = incoming.SpawnPosition;
            _session.Sync.Refresh();
            _session.Dirty.TrackWorld(_session.World);
            _session.Revision++;

            GameRoot.Log.Information(
                "World '{World}' received snapshot: {Roots} root element(s), revision {Revision}",
                _session.World.WorldName, _session.World.Root.Count, _session.Revision);
        }

        /// <summary>
        /// Host: grant or drop a client's claim on an element. First claim wins;
        /// the host can still take an element back with
        /// <see cref="AssignSimulatingUser"/>. A denied claim is simply not
        /// answered, so the client keeps treating the element as a replica.
        /// </summary>
        private void HandleAuthorityRequest(long playerId, MessageDTO message)
        {
            var dto = AncientCompressor.Decompress<EntityAuthorityRequestDTO>(message.Message);
            if (dto is null || dto.EntityUid == Guid.Empty) return;

            var element = V12.Core.References.ReferenceResolver.FindElementByUid(
                _session.World, dto.EntityUid);
            if (element is null) return;

            long current = _session.Authorities.GetSimulatingPlayer(_session.World, element);

            if (dto.Release)
            {
                if (current == playerId)
                    AssignSimulatingUser(element, 0);
                return;
            }

            if (current != 0 && current != playerId) return; // already someone else's
            AssignSimulatingUser(element, playerId);
        }

        /// <summary>
        /// Host: a client-authored value write is accepted only for an element
        /// that client currently simulates. Host-originated batches carry player
        /// id 0 and always pass.
        /// </summary>
        private bool AcceptValueKeyFrom(string key, long writerPlayerId)
        {
            if (writerPlayerId == 0L) return true;
            if (!SyncKey.TryParseElement(key, out var worldId, out var elementUid)) return false;
            if (worldId != _session.World.Id) return false;

            var element = V12.Core.References.ReferenceResolver.FindElementByUid(
                _session.World, elementUid);
            return element is not null
                && _session.Authorities.CanWrite(_session.World, element, writerPlayerId, isHost: false);
        }

        /// <summary>
        /// Host: forward the subset of a client's value batch that survived the
        /// authority check. The bridge already applied the same subset locally, so
        /// the host and the other peers converge on one set.
        /// </summary>
        private void RelayValueBatchFromClient(MessageDTO message)
        {
            long playerId = _host?.GetServerAssignedPlayerId(message) ?? 0L;

            var allowed = new List<(string Key, ReadOnlyMemory<byte> Payload)>();
            foreach (var entry in SyncBatchBuilder.EnumerateBatch(message.Message))
            {
                if (AcceptValueKeyFrom(entry.key, playerId))
                    allowed.Add(entry);
            }

            if (allowed.Count == 0) return;

            _session.Cables.SendData(new MessageDTO
            {
                Sender = message.Sender,
                MessageType = MessageType.SyncBatch,
                Message = SyncBatchBuilder.BuildBatch(allowed),
                SenderToken = message.SenderToken,
            });
        }

        /// <summary>Host: accept a client's element pose updates for the elements that
        /// client simulates, apply them, and forward them to the other peers.
        /// Only the pose is trusted; name, description, parent and uid stay
        /// host-authoritative, so a client cannot rename or reparent through this
        /// path.
        /// </summary>
        private void RelayElementUpdatesFromClient(MessageDTO message)
        {
            long playerId = _host?.GetServerAssignedPlayerId(message) ?? 0;
            if (playerId == 0) return;

            var incoming = AncientCompressor.Decompress<ElementUpdateBatchDTO>(message.Message);
            if (incoming is null) return;

            var allowed = new ElementUpdateBatchDTO { Timestamp = incoming.Timestamp };
            foreach (var update in incoming.Elements)
            {
                var element = _session.World.FindElementById(update.Id);
                if (element is null) continue;
                if (!_session.Authorities.CanWrite(_session.World, element, playerId, isHost: false))
                    continue;

                allowed.Elements.Add(new ElementUpdateDTO
                {
                    Id = update.Id,
                    WorldId = update.WorldId,
                    // Uid (like Name/Description) is host-authoritative:
                    // relay the pose only. A client-supplied identity here
                    // would rewrite the element's key in the authority map.
                    Position = update.Position,
                    Rotation = update.Rotation,
                    Scale = update.Scale,
                    Timestamp = update.Timestamp,
                });
            }

            if (allowed.Elements.Count == 0) return;

            var outgoing = new MessageDTO
            {
                Sender = message.Sender,
                MessageType = MessageType.WorldElementUpdate,
                Message = AncientCompressor.Compress(allowed),
                // Keep the origin so BroadcastMessage does not echo it back.
                SenderToken = message.SenderToken,
            };

            ApplyElementUpdates(outgoing);
            _session.Cables.SendData(outgoing);
        }

        private void ApplyElementUpdates(MessageDTO message)
        {
            var batch = AncientCompressor.Decompress<ElementUpdateBatchDTO>(message.Message);
            if (batch == null) return;
            if (batch == null) return;

            _session.Dirty.WithCaptureSuppressed(() =>
            {
                foreach (var update in batch.Elements)
                {
                    var element = _session.World.FindElementById(update.Id);
                    if (element == null) continue;

                    if (update.Name != null) element.Name = update.Name;
                    if (update.Description != null) element.Description = update.Description;
                    // Fill a missing identity, never rewrite an existing one:
                    // authority is keyed by Uid, so an update must not be able
                    // to re-key an element.
                    if (update.Uid != Guid.Empty && element.Uid == Guid.Empty)
                        element.Uid = update.Uid;

                    var transform = element.LocalTransform;
                    transform.Position = update.Position;
                    transform.Rotation = update.Rotation;
                    transform.Scale = update.Scale;
                    element.LocalTransform = transform;
                }
            });
        }

        private void ApplyWorldDelta(MessageDTO message)
        {
            var delta = AncientCompressor.Decompress<WorldDeltaDTO>(message.Message);
            if (delta == null) return;

            _session.Dirty.WithCaptureSuppressed(() =>
            {
                foreach (var create in delta.Creates)
                {
                    if (create?.Element == null) continue;

                    var parent = create.ParentId != 0
                        ? _session.World.FindElementById(create.ParentId)
                        : null;

                    // A create for an element we already have is a REPARENT, not
                    // a duplicate: AddChild on the host queues remove+create and
                    // the create cancels the pending delete, so without this the
                    // element silently stayed under its old parent with a
                    // transform meant for the new one. Identity is the uid: a
                    // peer-local element (preserved rig, locally generated
                    // chunks) shares the host's numeric id space, so an id
                    // match alone can be an unrelated squatter. Descendants are
                    // matched by the same rule: a fresh parent can carry an
                    // already-replicated child in its subtree payload, and that
                    // live child must be moved rather than duplicated.
                    var existing = ResolveExistingElementForCreate(create.Element);
                    if (existing == null &&
                        create.Element.Id != 0 &&
                        _session.World.FindElementById(create.Element.Id) is { } squatter)
                    {
                        var incomingIds = new HashSet<long>();
                        CollectDtoIds(create.Element, incomingIds);
                        RenumberCollidingSubtree(squatter, incomingIds);
                    }

                    var element = AncientCompressor.DecompressElement(
                        create.Element, ResolveExistingElementForCreate);
                    if (element == null) continue;

                    if (parent != null)
                    {
                        if (!ReferenceEquals(element.Parent, parent))
                            parent.AddChild(element);
                    }
                    else if (element.Parent != null || !_session.World.Root.Contains(element))
                    {
                        _session.World.AddElement(element);
                    }
                }

                foreach (var deleteId in delta.Deletes)
                {
                    var element = _session.World.FindElementById(deleteId);
                    if (element == null) continue;

                    _session.World.DestroyElement(element);
                }
            });
        }

        private IWorldElement? ResolveExistingElementForCreate(ElementSyncDTO dto)
        {
            if (dto == null) return null;
            if (dto.Uid != Guid.Empty)
                return V12.Core.References.ReferenceResolver.FindElementByUid(_session.World, dto.Uid);
            if (dto.Id != 0)
                return _session.World.FindElementById(dto.Id);
            return null;
        }

        private void ApplyEntityAuthority(MessageDTO message)
        {
            var dto = AncientCompressor.Decompress<EntityAuthorityDTO>(message.Message);
            if (dto == null) return;

            _session.Authorities.Apply(new EntityAssignment(
                dto.WorldId, dto.EntityUid, dto.SimulatingPlayerId, dto.Epoch));
        }

        private void ApplyComponentRemovals(MessageDTO message)
        {
            var dto = AncientCompressor.Decompress<ComponentRemovalDTO>(message.Message);
            if (dto == null) return;

            var element = _session.World.FindElementById(dto.ElementId);
            if (element == null) return;

            _session.Dirty.WithCaptureSuppressed(() =>
            {
                foreach (var componentId in dto.ComponentIds)
                {
                    var component = element.Components.FirstOrDefault(c => c.Id == componentId);
                    if (component != null)
                        element.RemoveComponent(component);
                }
            });
        }

        private void ApplyComponentBatch(MessageDTO message)
        {
            var batch = AncientCompressor.Decompress<ComponentBatchDTO>(message.Message);
            if (batch == null) return;

            _session.Dirty.WithCaptureSuppressed(() =>
            {
                foreach (var snapshot in batch.Components)
                {
                    if (snapshot.Payload == null || snapshot.Payload.Length == 0) continue;

                    var componentDto = AncientCompressor.Decompress<ComponentSyncDTO>(snapshot.Payload);
                    var incoming = AncientCompressor.DecompressComponent(componentDto);
                    if (incoming == null) continue;

                    var element = _session.World.FindElementById(snapshot.ElementId);
                    if (element == null) continue;

                    var existing = componentDto != null
                        ? element.Components.FirstOrDefault(c => c.Id == incoming.Id)
                        : null;
                    if (existing != null && TryCopyComponentState(incoming, existing))
                    {
                        // Update the live component in place. Replacing the instance
                        // orphans every reference held elsewhere: SyncFieldBinder
                        // registrations, [Sync] value bindings, and components that
                        // cache sibling components (sun light -> clock, rigs -> body,
                        // renderers -> mesh/material) would all point at a detached
                        // copy that stops receiving updates.
                        existing.RaiseDirty();
                        continue;
                    }

                    if (existing != null)
                        element.RemoveComponent(existing);

                    element.AddComponent(incoming);
                }
            });
        }

        /// <summary>
        /// Copy the serialized state of <paramref name="source"/> onto the live
        /// <paramref name="target"/> instance when both are the same concrete
        /// component type. Uses the BSON class map so exactly the members the
        /// snapshot carries (public properties, public fields, BsonElement
        /// members) are copied; live-only members (delegates, SyncValue
        /// handles, owner/identity) are skipped. Returns false when the types
        /// differ, in which case the caller falls back to replacing.
        /// </summary>
        private static bool TryCopyComponentState(IComponent source, IComponent target)
        {
            if (source == null || target == null) return false;
            var type = target.GetType();
            if (type != source.GetType()) return false;

            MongoDB.Bson.Serialization.BsonClassMap classMap;
            try
            {
                // Make sure the class map exists before looking it up.
                _ = MongoDB.Bson.Serialization.BsonSerializer.LookupSerializer(type);
                classMap = MongoDB.Bson.Serialization.BsonClassMap.LookupClassMap(type);
            }
            catch
            {
                return false;
            }
            if (classMap == null) return false;

            bool any = false;
            foreach (var memberMap in classMap.AllMemberMaps)
            {
                var member = memberMap.MemberInfo;
                if (member == null) continue;
                if (member.Name is "Id" or "Owner" or "EntityId") continue;

                try
                {
                    if (member is System.Reflection.PropertyInfo property)
                    {
                        var getter = property.GetMethod;
                        var setter = property.SetMethod;
                        if (getter == null || setter == null) continue;
                        var propertyType = property.PropertyType;
                        if (typeof(MulticastDelegate).IsAssignableFrom(propertyType)) continue;
                        if (typeof(ISyncValue).IsAssignableFrom(propertyType)) continue;

                        var value = getter.Invoke(source, null);
                        setter.Invoke(target, new[] { value });
                        any = true;
                    }
                    else if (member is System.Reflection.FieldInfo field)
                    {
                        if (field.IsStatic || field.IsInitOnly || field.IsLiteral) continue;
                        var fieldType = field.FieldType;
                        if (typeof(MulticastDelegate).IsAssignableFrom(fieldType)) continue;
                        if (typeof(ISyncValue).IsAssignableFrom(fieldType)) continue;

                        field.SetValue(target, field.GetValue(source));
                        any = true;
                    }
                }
                catch
                {
                    // A single unconvertible or side-effecting member must not
                    // lose the rest of the update.
                }
            }

            if (any)
            {
                if (target is V12.Components.ComponentBase { AffectsUi: true })
                    GameRoot.Instance?.MarkUiDirty();
                GameRoot.Instance?.MarkRenderDirty();
            }
            return any;
        }

        private sealed class PreservedElement
        {
            public IWorldElement Element { get; }
            public string[] ParentPath { get; }

            public PreservedElement(IWorldElement element, string[] parentPath)
            {
                Element = element;
                ParentPath = parentPath;
            }
        }

        private static void CollectLocalOnly(
            IWorldElement element,
            List<string> path,
            List<PreservedElement> output)
        {
            if (V12.Components.LocalOnlyComponent.IsExcludedFromSync(element))
            {
                output.Add(new PreservedElement(element, path.ToArray()));
                return;
            }

            path.Add(element.Name ?? "");
            foreach (var child in element.Children)
                CollectLocalOnly(child, path, output);
            path.RemoveAt(path.Count - 1);
        }

        private static void CollectElementIds(IWorldElement element, HashSet<long> ids)
        {
            if (element == null) return;
            ids.Add(element.Id);
            if (element.Children == null) return;
            foreach (var child in element.Children)
                CollectElementIds(child, ids);
        }

        private static void CollectDtoIds(ElementSyncDTO dto, HashSet<long> ids)
        {
            if (dto == null) return;
            ids.Add(dto.Id);
            if (dto.Children == null) return;
            foreach (var child in dto.Children)
                CollectDtoIds(child, ids);
        }

        /// <summary>
        /// Renumber every element in <paramref name="subtree"/> whose id
        /// collides with <paramref name="takenIds"/>. Peer-local elements
        /// (preserved rig, locally generated chunks) share the host's numeric
        /// id space, so a host id arriving here can already be held by an
        /// unrelated local element; left alone, the world id index shadows
        /// the replicated element and id-keyed updates miss or misapply.
        /// Detach/renumber/reattach keeps the index consistent.
        /// </summary>
        private void RenumberCollidingSubtree(IWorldElement subtree, HashSet<long> takenIds)
        {
            var edits = new List<(IWorldElement Element, IWorldElement? Parent)>();
            var stack = new Stack<(IWorldElement Element, IWorldElement? Parent)>();
            stack.Push((subtree, subtree.Parent));
            while (stack.Count > 0)
            {
                var (el, parent) = stack.Pop();
                edits.Add((el, parent));
                if (el.Children == null) continue;
                foreach (var child in el.Children)
                    stack.Push((child, el));
            }

            foreach (var (el, parent) in edits)
            {
                if (!takenIds.Contains(el.Id)) continue;

                if (parent != null) parent.RemoveChild(el);
                else _session.World.RemoveElement(el);

                el.Id = Element.AllocateElementId();
                takenIds.Add(el.Id);

                if (parent != null) parent.AddChild(el);
                else _session.World.AddElement(el);
            }
        }

        private static IWorldElement? ResolveParent(World world, string[] parentPath)
        {
            IWorldElement? current = null;
            foreach (var segment in parentPath)
            {
                var siblings = current?.Children ?? world.Root;
                current = siblings.FirstOrDefault(e =>
                    string.Equals(e.Name, segment, StringComparison.OrdinalIgnoreCase));
                if (current == null) return null;
            }
            return current;
        }

        public void Subscribe(WorldSession session) { }
        public void Unsubscribe(WorldSession session) { }

        public void RequestSnapshot(WorldSession session, long sinceRevision)
        {
            // The host sends a snapshot on connect. A future protocol version can
            // request a delta from the current Revision instead.
        }

        public void Close(WorldSession session, WorldCloseMode mode)
        {
            // Disposing the link also tears down the sync bridge and the session's
            // receive subscription. WorldManager.Close removes the session next.
            Dispose();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _incomingSnapshot?.Dispose();
            _incomingSnapshot = null;

            _session.Cables.OnMessageReceived -= OnMessageReceived;
            _syncBridge.Dispose();

            if (_originRebasedHandler != null)
            {
                _session.World.OriginRebased -= _originRebasedHandler;
                _originRebasedHandler = null;
            }

            if (_host != null)
            {
                _host.OnClientConnected -= OnClientConnected;
                _host.OnClientDisconnected -= OnClientDisconnected;
                _host.VoiceReceived -= OnHostVoiceReceived;
                _host.Dispose();
                _host = null;
            }

            if (_client != null)
            {
                _client.VoiceReceived -= OnClientVoiceReceived;
                _client.Dispose();
                _client = null;
            }
        }
    }
}
