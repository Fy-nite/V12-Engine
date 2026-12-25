using System;
using System.Collections.Generic;
using System.Linq;

namespace V12.Core
{
    /// <summary>
    /// The players known to one <see cref="WorldSession"/>, on every peer.
    /// <para>
    /// The host is the source of truth for membership: it adds a player when the
    /// transport accepts a client and removes it on disconnect, and the roster
    /// reaches clients through the welcome plus PlayerJoin/PlayerLeave messages.
    /// A client mirrors it. Nothing here decides element ownership - that stays
    /// in <see cref="EntityAuthorityStore"/>.
    /// </para>
    /// <para>
    /// Thread-safe: transport callbacks (the poll thread) add and remove while
    /// the game thread reads. Events fire on whichever thread changed the
    /// registry - matching <c>NetworkWorldLink.ClientLeft</c> - so queue before
    /// touching the world.
    /// </para>
    /// </summary>
    public sealed class PlayerRegistry
    {
        private readonly WorldSession _session;
        private readonly object _gate = new();
        private readonly Dictionary<PlayerId, Player> _players = new();

        /// <summary>Raised after a player was added, on the adding thread.</summary>
        public event Action<Player>? Joined;

        /// <summary>Raised after a player was removed, on the removing thread.</summary>
        public event Action<Player>? Left;

        internal PlayerRegistry(WorldSession session)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
        }

        public int Count
        {
            get { lock (_gate) return _players.Count; }
        }

        /// <summary>A snapshot; safe to enumerate while the poll thread mutates.</summary>
        public IReadOnlyCollection<Player> All
        {
            get { lock (_gate) return _players.Values.ToArray(); }
        }

        /// <summary>The player this peer controls, or null before the welcome assigns one.</summary>
        public Player? Local => Find(new PlayerId(_session.LocalPlayerId));

        /// <summary>The host's entry, or null when the roster has not learned it.</summary>
        public Player? Host
        {
            get
            {
                lock (_gate)
                {
                    foreach (var player in _players.Values)
                    {
                        if (player.IsHost) return player;
                    }

                    return null;
                }
            }
        }

        public Player? Find(PlayerId id)
        {
            if (id.IsNone) return null;
            lock (_gate) return _players.TryGetValue(id, out var player) ? player : null;
        }

        /// <summary>
        /// Add the player if absent, otherwise merge the fields that were
        /// supplied. Idempotent, so the same roster entry can arrive from the
        /// welcome and a later PlayerJoin.
        /// </summary>
        public Player GetOrAdd(PlayerId id, string? displayName = null, bool isHost = false)
        {
            if (id.IsNone)
                throw new ArgumentOutOfRangeException(nameof(id), "PlayerId 0 is the unassigned sentinel.");

            Player player;
            bool added;
            lock (_gate)
            {
                added = !_players.TryGetValue(id, out player!);
                if (added)
                {
                    player = new Player(id, displayName, isHost)
                    {
                        State = PlayerConnectionState.Connected,
                    };
                    _players[id] = player;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(displayName)) player.DisplayName = displayName!;
                    if (isHost) player.IsHost = true;
                    player.State = PlayerConnectionState.Connected;
                }
            }

            if (added) Joined?.Invoke(player);
            return player;
        }

        /// <summary>
        /// Point a player at the avatar element it drives. Returns false for an
        /// unknown player or when the value did not change.
        /// </summary>
        public bool SetAvatarUid(PlayerId id, Guid avatarUid)
        {
            lock (_gate)
            {
                if (!_players.TryGetValue(id, out var player)) return false;
                if (player.AvatarUid == avatarUid) return false;
                player.AvatarUid = avatarUid;
                return true;
            }
        }

        /// <summary>Remove a player; the object stays valid but reads as disconnected.</summary>
        public bool Remove(PlayerId id)
        {
            Player player;
            lock (_gate)
            {
                if (!_players.Remove(id, out player!)) return false;
                player.State = PlayerConnectionState.Disconnected;
            }

            Left?.Invoke(player);
            return true;
        }

        /// <summary>Forget everyone (session teardown or a world switch).</summary>
        public void Clear()
        {
            List<Player> removed;
            lock (_gate)
            {
                if (_players.Count == 0) return;
                removed = _players.Values.ToList();
                _players.Clear();
                foreach (var player in removed)
                    player.State = PlayerConnectionState.Disconnected;
            }

            foreach (var player in removed)
                Left?.Invoke(player);
        }
    }
}
