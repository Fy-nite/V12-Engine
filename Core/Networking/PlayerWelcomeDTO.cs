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
    }
}
