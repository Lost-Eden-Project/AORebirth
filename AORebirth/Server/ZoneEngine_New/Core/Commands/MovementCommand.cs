namespace ZoneEngine_New.Core.Commands
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.DebugMcp;
    using ZoneEngine_New.Core.Movement.Net;
    using ZoneEngine_New.Core.Playfield;

    using static ZoneEngine_New.Core.Commands.DiagAoml;

    /// <summary>
    /// <c>.movement</c>: the movement netcode (docs/architecture/MOVEMENT_NETCODE.md): how far clients and server are
    /// apart, and who decides where players are.
    /// </summary>
    public sealed class MovementCommand(MovementService movement, Lazy<PlayfieldManager> playfields) : IGmCommand
    {
        const int MostPlayers = 40;

        public string Name => "movement";

        public string Usage => ".movement [here|all | mode <legacy|shadow|authoritative|default> [here|all|pfId] | reset]";

        public GmCommandHelp Help { get; } = new(
            "Movement netcode: figures and mode.",
            [
                new(".movement [here|all]", "How often and how far clients and server differ, and every player with a new client."),
                new(".movement mode <mode> [here|all|pfId]", "Who decides player positions until the zone restarts. Default: here."),
                new(".movement reset", "Sets the counters back to zero."),
            ],
            [
                new(".movement mode authoritative", "The server decides on your playfield."),
                new(".movement mode default here", "Your playfield goes back to the common mode."),
                new(".movement mode legacy all", "Every playfield without a mode of its own goes back to client positions."),
            ],
            "Only clients that speak the new movement messages are affected. shadow: the client decides, and the server only measures the difference.");

        public void Execute(GmCommandContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            switch (context.Args.Length > 0 ? context.Args[0].ToLowerInvariant() : "here")
            {
                case "mode":
                    SetMode(context);
                    break;
                case "reset":
                    movement.Metrics.Reset();
                    GmCommandFeedback.Send(context.Session, context.Player, "Movement counters are zero.");
                    break;
                case "here":
                    Show(context, context.Player.Playfield?.Identity.Instance ?? 0);
                    break;
                case "all":
                    Show(context, 0);
                    break;
                default:
                    context.SendUsage();
                    break;
            }
        }

        void SetMode(GmCommandContext context)
        {
            string where = context.Args.Length > 2 ? context.Args[2].ToLowerInvariant() : "here";
            int playfield = 0;
            if (context.Args.Length < 2 || !MovementDebugTools.TryParseMode(context.Args[1], out MovementMode? mode)
                || (where != "all" && where != "here" && (!int.TryParse(where, NumberStyles.None, CultureInfo.InvariantCulture, out playfield)
                    || playfield <= 0)))
            {
                context.SendUsage();
                return;
            }

            if (where == "here")
                playfield = context.Player.Playfield?.Identity.Instance ?? 0;
            if (where != "all" && playfield == 0)
                return;
            movement.SetMode(playfield, mode);
            GmCommandFeedback.Send(context.Session, context.Player, string.Format(CultureInfo.InvariantCulture,
                "Movement mode of {0}: {1}, until the zone restarts.", playfield == 0 ? "every playfield without its own" : "playfield " + playfield,
                mode?.ToString() ?? "default"));
        }

        void Show(GmCommandContext context, int playfield)
        {
            MovementMetricsReport metrics = movement.Metrics.Read();
            List<MovementPlayerReport> players = MovementReport.Players(playfields.Value, playfield);
            string Count(long value) => Value(value.ToString("N0", CultureInfo.InvariantCulture));
            var rows = new List<string>
            {
                Field("Common mode", Value(movement.DefaultMode.ToString()))
                    + Field("Here", Value(context.Player.Playfield?.Movement.Mode.ToString() ?? "-"))
                    + Field("UDP port", Value(movement.Datagrams?.Port.ToString(CultureInfo.InvariantCulture) ?? "none")),
                Section("Since the last reset")
                    + "<br>" + Field("Commands", Count(metrics.Commands)) + Field("without time", Count(metrics.CommandsWithoutTime))
                    + "<br>" + Field("Compared", Count(metrics.Compared)) + Field("differed", Count(metrics.Missed))
                    + "<br>" + Field("Snapshots", Count(metrics.SnapshotPackets)) + Field("characters", Count(metrics.SnapshotEntries))
                    + Field("KB", Count(metrics.SnapshotBytes / 1024))
                    + "<br>" + Field("Attacks that reached a place already left", Count(metrics.AttacksReachedInThePast)),
                Section("Difference by mode")
                    + (metrics.MissesByMode.Count == 0 ? "<br>" + Muted("none") : string.Concat(metrics.MissesByMode
                        .OrderByDescending(pair => pair.Value.Count)
                        .Select(pair => "<br>" + Field(Safe(pair.Key), Count(pair.Value.Count)) + Field("worst",
                            Value(pair.Value.WorstMeters.ToString("F2", CultureInfo.InvariantCulture) + " m"))))),
                Section("Players with a new client: " + players.Count.ToString(CultureInfo.InvariantCulture))
            };
            rows.AddRange(players.Take(MostPlayers).Select(player => Value(Safe(player.Name)) + " " + Muted(player.Mode + (player.Udp ? " udp" : " tcp"))
                + " " + Field("ping", Value(player.RoundTripMs < 0 ? "-" : player.RoundTripMs.ToString("F0", CultureInfo.InvariantCulture)))
                + Field("corrected", Count(player.Corrections)) + Field("without time", Count(player.Late))));
            GmCommandFeedback.SendLines(context.Session, context.Player, Pages("Movement", null, rows));
        }

        /// <summary><see cref="DiagAoml.Name"/>, which this command's own name hides.</summary>
        static string Value(string text) => DiagAoml.Name(text);
    }
}
