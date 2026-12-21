namespace ZoneEngine_New.Core.Entities
{
    using LostEden.Protocol.GameData;

    /// <summary>
    /// The flag byte an InfoPacket starts with (<see cref="InfoPacket.Flags"/>), by the shapes the engine sends: which
    /// blocks follow the character's info. The values are the client's flags combined.
    /// </summary>
    public enum InfoPacketType : byte
    {
        /// <summary>A character: the info alone.</summary>
        Character = InfoPacket.Unknown1Flag,

        /// <summary>A character in an organization: the org rank block follows.</summary>
        CharacterOrg = InfoPacket.Unknown1Flag | InfoPacket.ClanFlag,

        /// <summary>
        /// A character in an organization with the towers they planted listed (the items block, as in retail capture 0x47):
        /// the client shows each one's PersonalModifier under "PersonalTowerModifiers" (GUI.dll 0x1003482c).
        /// </summary>
        CharacterOrgTower = CharacterOrg | InfoPacket.ItemsFlag,

        /// <summary>With the org's tower fields.</summary>
        CharacterOrgSite = CharacterOrg | InfoPacket.DestinationsFlag,

        /// <summary>With the org's towers.</summary>
        CharacterOrgSiteTower = CharacterOrgSite | InfoPacket.ItemsFlag,

        /// <summary>An NPC: the info without the PvP block.</summary>
        Monster = InfoPacket.Unknown1Flag | InfoPacket.NoPvpFlag,

        /// <summary>
        /// A sided Shadowlands monster (retail 0x70, sent on target and on info): an NPC with its twelve faction stats
        /// (ClanSentinels to ClanRedeemed) after the info text; level and title level go as 1.
        /// </summary>
        SidedMonster = Monster | InfoPacket.FactionsFlag,

        /// <summary>A land control tower: an NPC with its tower item (Low, High, QL) listed (Gamecode.dll reader 0x10045f12).</summary>
        Tower = Monster | InfoPacket.ItemsFlag,

        /// <summary>A control tower: a tower with its site's gas timer; the client appends "TimeUntilGasChanges" to the info text.</summary>
        ControlTower = Tower | InfoPacket.GasFlag
    }
}
