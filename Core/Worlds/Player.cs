using System;
using System.Globalization;

namespace V12.Core
{
    /// <summary>
    /// A player id as the wire carries it: the host assigns these (starting at
    /// 1000). A distinct type from element ids - both are longs - so the two
    /// cannot be swapped by accident. 0 is the unassigned sentinel.
    /// </summary>
    public readonly record struct PlayerId(long Value)
    {
        public static PlayerId None => default;

        public bool IsNone => Value == 0;

        public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
    }

    public enum PlayerConnectionState
    {
        Connecting,
        Connected,
        Disconnected,
    }

    /// <summary>
    /// One session participant. Identity and presence only: which elements the
    /// player simulates stays in <see cref="EntityAuthorityStore"/>, which this
    /// type only exposes views of (see <c>WorldSession.GetSimulatingPlayer</c>).
    /// <para>
    /// Lives in the session's <see cref="PlayerRegistry"/>, mirrored on every
    /// peer. The host is the source of truth for membership; clients learn the
    /// roster from the welcome and PlayerJoin/PlayerLeave messages.
    /// </para>
    /// </summary>
    public sealed class Player
    {
        public PlayerId Id { get; }
        public string DisplayName { get; internal set; }
        public bool IsHost { get; internal set; }
        public PlayerConnectionState State { get; internal set; } = PlayerConnectionState.Connecting;

        /// <summary>Uid of the avatar element this player drives, or Guid.Empty when none is known.</summary>
        public Guid AvatarUid { get; internal set; }

        /// <summary>
        /// A stable identity across sessions (an account or machine id), when
        /// known. Numeric player ids are per-session, so this is what a
        /// <see cref="PlayerRef"/> falls back to when the player reconnects.
        /// </summary>
        public string? StableId { get; internal set; }

        public DateTime JoinedAt { get; } = DateTime.UtcNow;

        internal Player(PlayerId id, string? displayName, bool isHost)
        {
            Id = id;
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? $"Player {id.Value}" : displayName!;
            IsHost = isHost;
        }

        public override string ToString()
            => $"{DisplayName} ({Id}{(IsHost ? ", host" : "")})";
    }

    /// <summary>
    /// A reference to a player that survives that player not being present yet.
    /// The sync system only carries primitives, so a reference is stored as the
    /// numeric id plus an optional stable id and resolved through the
    /// <see cref="PlayerRegistry"/> - the same id-fallback design FrooxEngine's
    /// UserRef uses. Store it in a <c>[Sync]</c> string field via
    /// <see cref="ToString"/> / <see cref="Parse"/>.
    /// </summary>
    public readonly record struct PlayerRef(PlayerId PlayerId, string? StableId)
    {
        public static PlayerRef None => default;

        public bool IsNone => PlayerId.IsNone && string.IsNullOrEmpty(StableId);

        public static PlayerRef From(Player player) => new(player.Id, player.StableId);

        /// <summary>Resolve against this peer's roster; null when the player is not known (yet).</summary>
        public Player? Resolve(WorldSession session)
        {
            var byId = session.Players.Find(PlayerId);
            if (byId != null) return byId;
            if (string.IsNullOrEmpty(StableId)) return null;

            foreach (var player in session.Players.All)
            {
                if (string.Equals(player.StableId, StableId, StringComparison.Ordinal))
                    return player;
            }

            return null;
        }

        /// <summary>Stable text form for a sync field; <see cref="Parse"/> round-trips it.</summary>
        public override string ToString()
        {
            if (!string.IsNullOrEmpty(StableId)) return StableId!;
            return PlayerId.IsNone ? "" : PlayerId.Value.ToString(CultureInfo.InvariantCulture);
        }

        public static PlayerRef Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return None;
            text = text.Trim();

            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long id)
                ? new PlayerRef(new PlayerId(id), null)
                : new PlayerRef(PlayerId.None, text);
        }
    }
}
