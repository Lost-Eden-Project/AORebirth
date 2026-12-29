namespace ZoneEngine_New.Core.DebugMcp
{
    using System;
    using System.Linq;
    using System.Text.Json;

    using LostEden.Protocol.Messages.N3Messages;

    using ModelContextProtocol.Server;

    using ZoneEngine_New.Core.Movement.Net;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>The movement netcode (docs/architecture/MOVEMENT_NETCODE.md): its figures, its players and its mode.</summary>
    [McpServerToolType]
    public sealed class MovementDebugTools(MovementService movement, PlayfieldManager playfields)
    {
        static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        [McpServerTool(Name = "movement_status")]
        [System.ComponentModel.Description("Movement netcode: mode by playfield, how often and how far client and server bodies differ, snapshot traffic, and every player whose client speaks it (round trip, corrections, commands without time). playfield 0: all. Read-only.")]
        public string Status(int playfield = 0)
        {
            MovementMetricsReport metrics = movement.Metrics.Read();
            return JsonSerializer.Serialize(new
            {
                defaultMode = movement.DefaultMode.ToString(),
                playfieldModes = movement.PlayfieldModes.ToDictionary(pair => pair.Key, pair => pair.Value.ToString()),
                udpPort = movement.Datagrams?.Port ?? 0,
                metrics.Commands,
                metrics.CommandsWithoutTime,
                metrics.CommandsFromOldPlacement,
                metrics.UnaskedSteps,
                metrics.Compared,
                metrics.Missed,
                missSizeMeters = MovementMetrics.MissBucketMeters,
                metrics.MissesBySize,
                missesByMode = metrics.MissesByMode.ToDictionary(pair => pair.Key,
                    pair => new { count = pair.Value.Count, worstMeters = Math.Round(pair.Value.WorstMeters, 2) }),
                metrics.SnapshotPackets,
                metrics.SnapshotEntries,
                metrics.SnapshotBytes,
                metrics.AttacksReachedInThePast,
                players = MovementReport.Players(playfields, playfield)
            }, JsonOptions);
        }

        [McpServerTool(Name = "movement_mode")]
        [System.ComponentModel.Description("Changes who decides player positions until the zone restarts, for clients that speak the movement messages; others are not affected. mode: Legacy, Shadow, Authoritative, or default (back to the setting). playfield 0: every playfield without a mode of its own. Live at once, also for players already there.")]
        public string Mode(string mode, int playfield = 0)
        {
            if (!TryParseMode(mode, out MovementMode? parsed))
                return "Unknown mode. Use Legacy, Shadow, Authoritative or default.";
            movement.SetMode(playfield, parsed);
            return Status(playfield);
        }

        [McpServerTool(Name = "movement_reset")]
        [System.ComponentModel.Description("Sets the movement netcode's counters back to zero. Changes diagnostics only.")]
        public string Reset()
        {
            movement.Metrics.Reset();
            return "Movement counters are zero.";
        }

        /// <summary>A mode by name; null for "default".</summary>
        internal static bool TryParseMode(string? text, out MovementMode? mode)
        {
            mode = null;
            text = text?.Trim();
            if (string.Equals(text, "default", StringComparison.OrdinalIgnoreCase))
                return true;
            foreach (MovementMode known in Enum.GetValues<MovementMode>())
            {
                if (!string.Equals(text, known.ToString(), StringComparison.OrdinalIgnoreCase))
                    continue;
                mode = known;
                return true;
            }

            return false;
        }
    }
}
