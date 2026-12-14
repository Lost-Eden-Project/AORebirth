namespace ZoneEngine_New.Core.Commands
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Cities;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>
    /// <c>.raidship</c>: drives city raid ships (<see cref="CityRaidShipService"/>) without running a raid. <c>open</c> stands
    /// a ship's door at the GM for a team; <c>speed</c> runs the ships' scripted fights faster; <c>list</c> shows the open ships.
    /// </summary>
    public sealed class RaidShipCommand : IGmCommand
    {
        /// <summary>The mission a won raid opens (CityRaid_Director.json's OpenRaidShip).</summary>
        const string Mission = "cityRaidShip";

        /// <summary>How long a door the GM opens stands.</summary>
        static readonly TimeSpan DoorLifetime = TimeSpan.FromHours(1);

        readonly CityRaidShipService _ships;

        public RaidShipCommand(CityRaidShipService ships)
        {
            _ships = ships ?? throw new ArgumentNullException(nameof(ships));
        }

        public string Name => "raidship";

        public string Usage => ".raidship open [level] | .raidship speed [percent] | .raidship list";

        public GmCommandHelp Help { get; } = new(
            "City raid ships: the alien ship a won city raid leaves a door to (a team of 4 or more), here without the raid.",
            [
                new(".raidship open", "Stands a ship's door where you are, for your look-at player's team (or yours), at that team's level "
                    + "(its average, at least 75% of its highest). Any team size. The door stands an hour."),
                new(".raidship open <level>", "The same at that level (1-300)."),
                new(".raidship speed", "Shows how fast the ships' scripts run."),
                new(".raidship speed <percent>", "Ships' script delays take this percent of their length (100 as written, 10 ten times "
                    + "faster): the boss room's waves and officers come sooner. Live ships change at once."),
                new(".raidship list", "The open ships: dungeon, city, door, level, floors, team size, time left."),
            ],
            [
                new(".raidship open", "Open a ship for your team and walk through its door."),
                new(".raidship speed 10", "Run the boss room's ladder ten times faster."),
            ],
            "Using the door takes a member of the team into the ship; the boss floor is the last lift. A restart closes every ship.");

        public void Execute(GmCommandContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            string[] args = context.Args;
            Player gm = context.Player;
            string verb = args.Length == 0 ? "list" : args[0].ToLowerInvariant();
            switch (verb)
            {
                case "open" when args.Length <= 2:
                {
                    if (gm.Playfield is not Playfield playfield || playfield is AcgDungeonPlayfield)
                    {
                        GmCommandFeedback.SendError(context.Session, gm, "Stand outside, where the door should be.");
                        return;
                    }

                    int? level = null;
                    if (args.Length == 2)
                    {
                        if (!int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed is < 1 or > 300)
                        {
                            context.SendUsage();
                            return;
                        }
                        level = parsed;
                    }

                    Player subject = context.ResolveSubject();
                    var roster = new List<int>();
                    int highest = 0, sum = 0;
                    IEnumerable<int> ids = subject.Playfield?.GetService<Teams.TeamService>()?.GetTeam(subject) is { } team
                        ? team.MemberIds : new[] { subject.Identity.Instance };
                    PlayfieldManager playfields = playfield.GetRequiredService<PlayfieldManager>();
                    foreach (int id in ids)
                    {
                        Player? member = id == subject.Identity.Instance ? subject
                            : playfields.FindPlayer(id, out Player found) ? found : null;
                        if (member == null)
                            continue;
                        roster.Add(id);
                        int memberLevel = member.Stats.GetOrOne(CharacterStat.Level);
                        highest = Math.Max(highest, memberLevel);
                        sum += memberLevel;
                    }
                    if (!roster.Contains(gm.Identity.Instance))
                        roster.Add(gm.Identity.Instance);

                    int teamLevel = Math.Max((int)Math.Round(sum / (double)Math.Max(1, roster.Count), MidpointRounding.AwayFromZero),
                        (int)Math.Round(highest * 0.75, MidpointRounding.AwayFromZero));
                    int shipLevel = level ?? Math.Max(1, teamLevel);
                    string? refused = _ships.Open(playfield, gm.Position, roster, shipLevel, Mission, DoorLifetime);
                    if (refused != null)
                        GmCommandFeedback.SendError(context.Session, gm, refused);
                    else
                        GmCommandFeedback.Send(context.Session, gm, string.Format(CultureInfo.InvariantCulture,
                            "Ship door open here at level {0} for {1} character(s) ({2}'s team, and you); it stands an hour.",
                            shipLevel, roster.Count, subject.Name));
                    return;
                }

                case "speed" when args.Length == 1:
                    GmCommandFeedback.Send(context.Session, gm, "Ship scripts run at " + _ships.TimePercent.ToString(CultureInfo.InvariantCulture)
                        + "% of their written delays.");
                    return;

                case "speed" when args.Length == 2:
                    if (!int.TryParse(args[1].TrimEnd('%'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int percent)
                        || percent is < 1 or > 1000)
                    {
                        context.SendUsage();
                        return;
                    }
                    _ships.TimePercent = percent;
                    GmCommandFeedback.Send(context.Session, gm, "Ship scripts now run at " + percent.ToString(CultureInfo.InvariantCulture)
                        + "% of their written delays, in live ships too.");
                    return;

                case "list" when args.Length <= 1:
                {
                    IReadOnlyList<string> lines = _ships.Describe();
                    if (lines.Count == 0)
                        GmCommandFeedback.Send(context.Session, gm, "No raid ship is open.");
                    else
                        GmCommandFeedback.SendLines(context.Session, gm, lines);
                    return;
                }

                default:
                    context.SendUsage();
                    return;
            }
        }
    }
}
