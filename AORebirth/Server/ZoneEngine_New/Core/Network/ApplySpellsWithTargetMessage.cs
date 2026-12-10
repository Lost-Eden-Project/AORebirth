namespace ZoneEngine_New.Core.Network
{
    using System;

    using LostEden.Protocol;
    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;

    /// <summary>
    /// ApplySpells (0x342C1D1D) as retail writes it (capture 2026-12-10, a planter's personal tower modifier): the spell
    /// list (<see cref="SpellStream"/>), the character the spells apply to, then the Execute byte (1 when the tower was
    /// planted, 0 when it came down). The protocol library's ApplySpellsMessage carries no character and writes only the
    /// 53247 announcement spell, so this one is the engine's.
    /// </summary>
    public sealed class ApplySpellsWithTargetMessage : N3Message
    {
        public ApplySpellsWithTargetMessage()
            : base(N3MessageType.ApplySpells)
        {
        }

        public SpellData[] Spells { get; set; } = Array.Empty<SpellData>();

        /// <summary>The character the spells apply to.</summary>
        public Identity Target { get; set; }

        /// <summary>1 puts the spells on <see cref="Target"/>, 0 takes them off (retail tower modifiers).</summary>
        public byte Execute { get; set; } = 1;

        protected override void ReadBody(ref SpanReader reader)
        {
            Spells = SpellStream.ReadSpellList(ref reader);
            Target = reader.ReadIdentity();
            Execute = reader.ReadByte();
        }

        protected override void WriteBody(PacketWriter writer)
        {
            SpellStream.WriteSpellList(writer, Spells);
            writer.WriteIdentity(Target);
            writer.WriteByte(Execute);
        }
    }
}
