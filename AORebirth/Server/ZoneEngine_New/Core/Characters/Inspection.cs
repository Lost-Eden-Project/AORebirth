namespace ZoneEngine_New.Core.Characters
{
    using System.Globalization;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;

    /// <summary>
    /// Character Info → Inspect: CharacterAction Inspect (0x105, Target = the inspected character) answered with an
    /// Inspect message of that character's worn Weapons, Armor, Implants and Social slots (retail capture 2026-12-09).
    /// A player whose <see cref="CharacterStat.PrivacyFlags"/> refuse Inspect is not inspected by other players; the
    /// inspector is told so. A GM inspects anyway. Read-only: nothing on either character changes.
    /// </summary>
    public static class Inspection
    {
        public enum Outcome
        {
            /// <summary>The Inspect message went to the inspector.</summary>
            Sent,

            /// <summary>No player by that identity this client can see on the playfield; nothing is sent.</summary>
            NotFound,

            /// <summary>The target refuses Inspect; the inspector gets <see cref="RefusedLine"/> and no gear.</summary>
            Refused
        }

        /// <summary>The inspector's line when the target refuses Inspect; {0} is the target's name.</summary>
        public const string RefusedLine = "{0} does not allow inspection.";

        public static Outcome Inspect(Player viewer, Identity target)
        {
            Playfield? playfield = viewer.Playfield;
            if (playfield == null || target.Instance == 0)
                return Outcome.NotFound;

            if (!playfield.GetRequiredService<DynelRegistry>().TryGet(target, out Dynel? dynel) || dynel is not Player inspected)
                return Outcome.NotFound;

            bool self = ReferenceEquals(inspected, viewer);
            // Only a character this client was actually sent: a guessed identity cannot reveal a hidden player's gear.
            if (!self && !playfield.GetRequiredService<PlayfieldLocality>().IsVisibleTo(inspected, viewer))
                return Outcome.NotFound;

            if (!self && inspected.RefusesInspect && !viewer.IsGm)
            {
                ClientFeedback.SendFormatted(viewer, ClientFeedback.PlainText,
                    string.Format(CultureInfo.InvariantCulture, RefusedLine, inspected.Name));
                return Outcome.Refused;
            }

            viewer.Session?.Send(BuildMessage(viewer.Identity, inspected));
            return Outcome.Sent;
        }

        /// <summary>The Inspect reply for <paramref name="viewer"/>: Unknown 0 and the worn slots, as retail sends it.</summary>
        public static InspectMessage BuildMessage(Identity viewer, Player inspected)
            => new()
            {
                Identity = viewer,
                Unknown = 0,
                Target = inspected.Identity,
                Slot = inspected.Inventory.BuildInspectSlots()
            };
    }
}
