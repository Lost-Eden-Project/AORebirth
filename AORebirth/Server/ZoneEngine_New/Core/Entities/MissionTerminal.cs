namespace ZoneEngine_New.Core.Entities
{
    using System.Collections.Generic;

    using AORebirth.Modules.Missions;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>Playfield mission terminal. Its offers come from the mission roll module (ModuleMissionRolls).</summary>
    public sealed class MissionTerminal : StaticDynel
    {
        public const int LiveIdentityType = 0x0000DAC1;

        public MissionTerminal(Identity identity, ItemTemplate template)
            : base(identity, template)
        {
        }

        /// <summary>
        /// Whom the terminal serves, by its item's OriginatorType (items.dat): 1 and 2 are the Individual and the Team
        /// Mission Terminal anyone uses, 3 and 4 Omni-Tek's, 5 and 6 the Clans'. The training booths carry 0.
        /// </summary>
        public MissionTerminalKind Kind => Template.Stats.GetValueOrDefault(CharacterStat.OriginatorType) switch
        {
            1 or 3 or 5 => MissionTerminalKind.Individual,
            2 or 4 or 6 => MissionTerminalKind.Team,
            _ => MissionTerminalKind.Unknown
        };

        public static bool IsMissionTerminalType(IdentityType type)
            => type == IdentityType.MissionTerminal || (int)type == LiveIdentityType;
    }
}
