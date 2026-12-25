namespace V12.Core.Networking
{
    /// <summary>
    /// One roster entry, carried by the join welcome (full roster) and by
    /// PlayerJoin (one entry). Deliberately primitive: the display fields are
    /// what a UI needs, and the numeric id is what authority messages key on.
    /// </summary>
    public sealed class PlayerInfoDTO
    {
        public long PlayerId { get; set; }
        public string DisplayName { get; set; } = "";
        public bool IsHost { get; set; }

        /// <summary>Stable cross-session identity when the game supplies one.</summary>
        public string? StableId { get; set; }

        /// <summary>Uid of the avatar element this player drives, when the game has spawned it.</summary>
        public System.Guid AvatarUid { get; set; }
    }

    /// <summary>
    /// Client to host: who this peer is. The host takes the player id from the
    /// peer mapping, merges this into the roster and rebroadcasts it as
    /// PlayerJoin - a client can never rename another player.
    /// </summary>
    public sealed class PlayerProfileDTO
    {
        public string DisplayName { get; set; } = "";
        public string? StableId { get; set; }
    }
}
