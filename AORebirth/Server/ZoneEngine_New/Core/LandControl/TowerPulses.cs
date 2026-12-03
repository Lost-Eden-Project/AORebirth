namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Linq;
    using System.Text.Json.Serialization;

    using AORebirth.Enums;

    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>
    /// What a pulse turret denies the enemies near it (its item description; the effects are not in the item data, so
    /// each tower class names its own in LandControl.json): the Anti-Aircraft Pulse Turret (TowerType 5) "disables all use
    /// of aircraft", the Uncloak Pulse Turret (6) "all use of invisibility effects", the DNA-Stunning Pulse Turret (3)
    /// "all use of Treatment Kits". The Depredating Pulse Turret's NCU stun is its item's OnEnemyInVicinity.
    /// </summary>
    [Flags]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum TowerPulse
    {
        None = 0,
        AntiAircraft = 1,
        Uncloak = 2,
        Treatment = 4,
    }

    public static class TowerPulses
    {
        /// <summary>
        /// The pulse a tower of <paramref name="towerType"/> gives (its item's TowerType: the Anti-Aircraft Pulse Turret 5,
        /// the Uncloak 6, the DNA-Stunning 3; RDB 203094, 203096, 203098). Every other tower gives none.
        /// </summary>
        public static TowerPulse ForTowerType(int towerType) => towerType switch
        {
            5 => TowerPulse.AntiAircraft,
            6 => TowerPulse.Uncloak,
            3 => TowerPulse.Treatment,
            _ => TowerPulse.None,
        };

        /// <summary>A treatment kit: an item whose use needs Treatment or First Aid (the skills health kits and stims check).</summary>
        public static bool NeedsTreatment(ItemTemplate? template)
        {
            if (template == null)
                return false;
            return template.Actions.Any(a => a.ActionType == (int)ActionType.ToUse
                && a.Requirements.Any(r => r.StatNumber is (int)CharacterStat.Treatment or (int)CharacterStat.FirstAid));
        }

        /// <summary>A plain feedback line to the player.</summary>
        public static void Tell(Player player, string text)
            => player.Session?.Send(new FormatFeedbackMessage
            {
                Identity = player.Identity, Unknown = 1, Unknown1 = 0, Unknown2 = 0,
                Message = ClientFeedback.FormatText(ClientFeedback.PlainText, text)
            });
    }
}
