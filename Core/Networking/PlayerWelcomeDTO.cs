using System.Collections.Generic;

namespace V12.Core.Networking
{
    /// <summary>
    /// Sent by the host to a joining client as the first message of the join
    /// burst. It carries the server-assigned player id, which is what every
    /// client-simulation gate keys off (authority claims, client value-write
    /// permission, delegated-element ticking).
    /// </summary>
    public sealed class PlayerWelcomeDTO
    {
        public long PlayerId { get; set; }
        public System.Guid WorldId { get; set; }

        /// <summary>Roster name for this player; empty from an older host.</summary>
        public string DisplayName { get; set; } = "";

        /// <summary>
        /// Everyone known at join time, including this player. Null from an
        /// older host, in which case the roster fills in from PlayerJoin only.
        /// </summary>
        public List<PlayerInfoDTO>? Players { get; set; }
    }
}
