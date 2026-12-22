namespace ZoneEngine_New.Core.Commands
{
    using System;
    using System.Globalization;

    using ZoneEngine_New.Core.Cities;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>
    /// <c>.city</c>: diagnoses and drives the org city controller nearest the GM on its playfield. <c>info</c> shows the
    /// district; <c>raid start|stop</c> runs its alien raid without lowering the cloak; <c>cloak enable|disable</c> sets
    /// its cloak past the toggle cooldown; <c>release</c> takes it from its organization. The work is <see cref="CityService"/>'s (CityService.Gm.cs).
    /// </summary>
    public sealed class CityCommand : IGmConfirmedCommand
    {
        readonly CityService _cities;

        public CityCommand(CityService cities)
        {
            _cities = cities ?? throw new ArgumentNullException(nameof(cities));
        }

        public string Name => "city";

        public string Usage => ".city [info] | .city raid start|stop | .city cloak enable|disable | .city release";

        public GmCommandHelp Help { get; } = new(
            "Diagnoses and debugs the org city controller nearest you on your playfield: its owner, charge, cloak and raid. "
            + "Stand in the city whose controller you mean.",
            [
                new(".city", "Same as .city info."),
                new(".city info", "Owner, charge, cloak and its cooldown, raid state and houses of the nearest controller."),
                new(".city raid start", "Starts the alien raid at the controller now, as lowering the cloak does, but with no cloak, "
                    + "charge or Raid.Enabled check. Its raid group is your look-at player's team, or yours."),
                new(".city raid stop", "Ends the running raid: the director and every raid mob it spawned leave at once, with no loot or XP."),
                new(".city cloak enable", "Raises the cloak now, past the toggle cooldown, and clears the cooldown."),
                new(".city cloak disable", "Lowers the cloak now, past the toggle cooldown, and clears the cooldown. Starts no raid."),
                new(".city release", "Takes the district from its organization and puts it back on sale. Every building on it is gone for good; "
                    + "nothing is refunded. Check .city info first."),
            ],
            [
                new(".city", "Check the district you stand in."),
                new(".city raid start", "Select a player in a team first to scale the waves to that team."),
                new(".city cloak disable", "Drop the cloak without waiting out the cooldown."),
            ],
            "The district must be owned for a raid or a cloak. A raid stopped early leaves its music and ship effects to play "
            + "out on the clients. Waves scale to the raid group's members near the director and its highest level.");

        public bool NeedsConfirmation(GmCommandContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            string[] args = context.Args;
            return args.Length == 1 && string.Equals(args[0], "release", StringComparison.OrdinalIgnoreCase);
        }

        public void Execute(GmCommandContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            string[] args = context.Args;
            Player gm = context.Player;
            if (gm.Playfield is not Playfield playfield)
            {
                GmCommandFeedback.SendError(context.Session, gm, "You are not on a playfield.");
                return;
            }

            if (!_cities.Enabled)
            {
                GmCommandFeedback.SendError(context.Session, gm, "Cities are disabled on this server.");
                return;
            }

            string verb = args.Length == 0 ? "info" : args[0].ToLowerInvariant();
            string? action = args.Length > 1 ? args[1].ToLowerInvariant() : null;
            bool known = verb switch
            {
                "info" => args.Length == 1 || args.Length == 0,
                "release" => args.Length == 1,
                "raid" => args.Length == 2 && action is "start" or "stop",
                "cloak" => args.Length == 2 && action is "enable" or "disable" or "on" or "off" or "up" or "down",
                _ => false
            };
            if (!known)
            {
                context.SendUsage();
                return;
            }

            if (!_cities.TryFindControllerForGm(playfield, gm.Position, out CityControllerDefinition controller, out float distance))
            {
                GmCommandFeedback.SendError(context.Session, gm, "This playfield has no city controller.");
                return;
            }

            switch (verb)
            {
                case "info":
                    GmCommandFeedback.SendLines(context.Session, gm, _cities.DescribeForGm(controller, distance));
                    return;

                case "raid" when action == "start":
                {
                    Player initiator = context.ResolveSubject();
                    Report(context, _cities.GmStartRaid(playfield, controller, initiator.Identity.Instance),
                        string.Format(CultureInfo.InvariantCulture, "Raid started at controller {0}; raid group: {1}'s.",
                            controller.Index, initiator.Name));
                    return;
                }

                case "raid":
                    Report(context, _cities.GmStopRaid(playfield, controller, out int adds),
                        string.Format(CultureInfo.InvariantCulture, "Raid stopped at controller {0}; {1} raid mob(s) despawning.",
                            controller.Index, adds));
                    return;

                case "release":
                {
                    var session = context.Session;
                    string? refused = _cities.GmRelease(gm, playfield, controller, outcome => GmCommandFeedback.Send(session, gm, outcome));
                    if (refused != null)
                        GmCommandFeedback.SendError(context.Session, gm, refused);
                    return;
                }

                default:
                {
                    bool cloaked = action is "enable" or "on" or "up";
                    var session = context.Session;
                    string? refused = _cities.GmSetCloak(gm, controller, cloaked, outcome => GmCommandFeedback.Send(session, gm, outcome));
                    if (refused != null)
                        GmCommandFeedback.SendError(context.Session, gm, refused);
                    return;
                }
            }
        }

        static void Report(GmCommandContext context, string? refused, string done)
        {
            if (refused != null)
                GmCommandFeedback.SendError(context.Session, context.Player, refused);
            else
                GmCommandFeedback.Send(context.Session, context.Player, done);
        }
    }
}
