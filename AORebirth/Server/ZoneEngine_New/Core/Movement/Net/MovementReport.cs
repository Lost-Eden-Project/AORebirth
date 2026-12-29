namespace ZoneEngine_New.Core.Movement.Net
{
    using System.Collections.Generic;
    using System.Linq;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>One player's movement connection, for the staff command and the debug tool.</summary>
    /// <param name="Late">Commands that got no time because the client ran ahead of the clock.</param>
    public sealed record MovementPlayerReport(string Name, int Character, int Playfield, string Mode, string Features,
        bool Udp, double RoundTripMs, long Corrections, long Late, int Waiting);

    internal static class MovementReport
    {
        /// <summary>
        /// Everyone whose client speaks the movement messages. Read from outside their playfields' threads: figures for a
        /// look, a moment old.
        /// </summary>
        internal static List<MovementPlayerReport> Players(PlayfieldManager playfields, int playfield = 0)
        {
            var rows = new List<MovementPlayerReport>();
            foreach (Player player in playfields.SnapshotPlayers())
            {
                if (player.Movement is not { } link || player.Playfield is not { } on
                    || (playfield != 0 && on.Identity.Instance != playfield))
                    continue;
                rows.Add(new MovementPlayerReport(player.Name, player.Identity.Instance, on.Identity.Instance, link.Mode.ToString(),
                    link.Features.ToString(), link.Datagrams?.IsAlive(link.Playfield.NowMs) == true, link.RoundTripMs, link.Corrections,
                    link.Late, link.Waiting));
            }

            return rows.OrderByDescending(row => row.Corrections).ThenBy(row => row.Name, System.StringComparer.Ordinal).ToList();
        }
    }
}
