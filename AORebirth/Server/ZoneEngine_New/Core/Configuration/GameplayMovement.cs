namespace ZoneEngine_New.Core.Configuration
{
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json.Serialization;

    /// <summary>Who decides where a player is whose client can send its keys (LostEden.Protocol's MovementMode, same numbers).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<GameplayMovementMode>))]
    public enum GameplayMovementMode
    {
        /// <summary>The client reports positions and the server checks them.</summary>
        Legacy = 0,

        /// <summary>As Legacy, with the server working the client's keys out beside it to measure how far the two differ.</summary>
        Shadow = 1,

        /// <summary>The server, from the client's keys.</summary>
        Authoritative = 2
    }

    /// <summary>
    /// The movement section of Gameplay.json (docs/architecture/MOVEMENT_NETCODE.md). It concerns clients that say they
    /// speak the movement messages; any other client moves as before.
    /// </summary>
    public sealed class GameplayMovement
    {
        /// <summary>The longest look back at a target an attack may be configured to get, in milliseconds.</summary>
        public const int MaxLagCompensationMs = 500;

        public const int MinSnapshotKbitPerSecond = 32;
        public const int MaxSnapshotKbitPerSecond = 2048;

        /// <summary>The mode on every playfield that <see cref="Playfields"/> does not name.</summary>
        public GameplayMovementMode Mode { get; init; } = GameplayMovementMode.Authoritative;

        /// <summary>Playfield id (or the resource an instance copies) to its own mode.</summary>
        public Dictionary<int, GameplayMovementMode> Playfields { get; init; } = new();

        /// <summary>Clients that can are sent the characters around them as snapshots instead of moves.</summary>
        public bool Snapshots { get; init; } = true;

        /// <summary>Snapshot clients that can are sent an NPC's whole path with the time it set out.</summary>
        public bool TimedNpcPaths { get; init; } = true;

        /// <summary>
        /// UDP port movement packets may use beside the TCP connection; 0 for none. The port must be reachable from outside,
        /// and a client that cannot reach it stays on TCP by itself.
        /// </summary>
        public int UdpPort { get; init; }

        /// <summary>The port clients are told, where it differs from <see cref="UdpPort"/> (a forwarded port); 0 for the same.</summary>
        public int UdpAdvertisedPort { get; init; }

        /// <summary>
        /// A player's attack that is out of range or sight now still counts when its target was within reach where the
        /// player's client was drawing it, at most this many milliseconds ago and a few metres away. 0 for never.
        /// </summary>
        public int LagCompensationMs { get; init; } = 300;

        /// <summary>The most a snapshot client is sent, in kilobits a second: past it the far characters come less often.</summary>
        public int SnapshotKbitPerSecond { get; init; } = 128;

        internal bool IsValid => Playfields != null && Playfields.Keys.All(id => id > 0)
            && UdpPort is >= 0 and <= 65535 && UdpAdvertisedPort is >= 0 and <= 65535
            && (UdpPort != 0 || UdpAdvertisedPort == 0)
            && LagCompensationMs is >= 0 and <= MaxLagCompensationMs
            && SnapshotKbitPerSecond is >= MinSnapshotKbitPerSecond and <= MaxSnapshotKbitPerSecond;
    }
}
