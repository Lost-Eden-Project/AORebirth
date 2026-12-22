namespace ZoneEngine_New.Core.Commands
{
    using System;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.LandControl;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>
    /// <c>.tower</c>: diagnoses and drives Notum Wars land control on the GM's playfield. <c>info</c> shows the site the GM
    /// stands in; <c>list</c> every site of the playfield with its owner and gas; <c>release</c> frees the site (every tower
    /// goes, the owners are timed out as if it was lost). The work is <see cref="LandControlService"/>'s.
    /// </summary>
    public sealed class TowerCommand : IGmConfirmedCommand
    {
        readonly LandControlService _landControl;

        public TowerCommand(LandControlService landControl)
        {
            _landControl = landControl ?? throw new ArgumentNullException(nameof(landControl));
        }

        public string Name => "tower";

        public string Usage => ".tower [info] | .tower list | .tower release";

        public GmCommandHelp Help { get; } = new(
            "Diagnoses Notum Wars land control on your playfield: the tower site you stand in, its owner, controller, gas and towers.",
            [
                new(".tower", "Same as .tower info."),
                new(".tower info", "The site you stand in: owner, controller QL, field type, gas now and its next change, penalty, shield, towers."),
                new(".tower list", "Every tower site of this playfield with its owner and gas."),
                new(".tower release", "Frees the site you stand in: every tower goes, as if its controller fell."),
            ],
            [
                new(".tower", "Check the site you stand in."),
                new(".tower release", "Clear a test site."),
            ],
            "Towers are planted by using a tower item in a land control area, as players do.");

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

            if (!_landControl.Enabled)
            {
                GmCommandFeedback.SendError(context.Session, gm, "Land control is disabled on this server.");
                return;
            }

            string verb = args.Length == 0 ? "info" : args[0].ToLowerInvariant();
            switch (verb)
            {
                case "info" when args.Length <= 1:
                    GmCommandFeedback.Send(context.Session, gm, _landControl.DescribeSiteAt(playfield, gm));
                    break;
                case "list" when args.Length == 1:
                    GmCommandFeedback.Send(context.Session, gm, _landControl.DescribePlayfield(playfield));
                    break;
                case "release" when args.Length == 1:
                    GmCommandFeedback.Send(context.Session, gm, _landControl.GmRelease(playfield, gm));
                    break;
                default:
                    context.SendUsage();
                    break;
            }
        }
    }
}
