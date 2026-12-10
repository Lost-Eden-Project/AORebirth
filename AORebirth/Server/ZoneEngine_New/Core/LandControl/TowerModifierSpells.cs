namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;

    using AORebirth.Enums;

    using LostEden.Protocol;
    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Network;

    /// <summary>
    /// The planter's personal tower modifiers on their client. The client adds a modifier's effects itself (the server
    /// sends base stats), so retail tells it which ones it carries (capture 2026-12-10, Guardian Conductor of Transfer
    /// QL 110: ModifyStat, Duration 1, Interval 0, ApplyOn 2, TargetList 9, Stat 277, Value 32): in the FullCharacter on
    /// every playfield entry, and in an ApplySpells when a tower is planted (Execute 1) or comes down (Execute 0).
    /// Nothing else is sent at a zone-in.
    /// </summary>
    public static class TowerModifierSpells
    {
        /// <summary>
        /// <see cref="SpellPropertyOperator.TargetList"/> of a tower item spell. items.dat does not keep it; every tower item
        /// spell has 9 (RDB 203018 Guardian Conductor of Transfer, 202945 Guardian Conductor of Life), and retail sends 9.
        /// </summary>
        public const int TowerTargetList = 9;

        /// <summary>
        /// The template's PersonalModifier spells the client can be sent: a function the client's spell formats know, with
        /// the arguments that format reads, and no requirements (their criteria layout is not captured). Others still count
        /// on the server.
        /// </summary>
        public static IReadOnlyList<SpellData> Personal(ItemTemplate template)
        {
            ArgumentNullException.ThrowIfNull(template);
            if (!template.SpellList.TryGetValue(EventType.PersonalModifier, out List<ItemSpell>? spells))
                return [];
            var wire = new List<SpellData>(spells.Count);
            foreach (ItemSpell spell in spells)
                if (TryWire(spell, out SpellData? sent))
                    wire.Add(sent);
            return wire;
        }

        static bool TryWire(ItemSpell spell, out SpellData sent)
        {
            sent = null!;
            var function = (SpellFunction)spell.FunctionType;
            SpellArgument[]? format = SpellFormats.GetArguments(function);
            // Texture, Criteria and Expression spells carry more than their format; no tower modifier is one.
            if (spell.Requirements.Count > 0 || format == null || format.Length != spell.ArgumentCount
                || function is SpellFunction.ApplyTexture or SpellFunction.Criteria or SpellFunction.Expression)
                return false;

            var data = new SpellData { Function = function, Unknown1 = 0, Version = SpellFormats.Version };
            data.Properties[SpellPropertyOperator.Duration] = spell.TickCount;
            data.Properties[SpellPropertyOperator.Interval] = unchecked((int)spell.TickInterval);
            data.Properties[SpellPropertyOperator.ApplyOn] = spell.Target;
            data.Properties[SpellPropertyOperator.TargetList] = spell.Metadata35 == -1 ? TowerTargetList : spell.Metadata35;
            for (int i = 0; i < format.Length; i++)
            {
                SpellArgument argument = format[i];
                if (argument.IsString)
                {
                    if (!spell.TryReadString(i, out string text))
                        return false;
                    data.Strings[argument.StringIndex] = text;
                }
                else
                {
                    if (!spell.TryReadInt(i, out int value))
                        return false;
                    data.Properties[argument.Property] = value;
                }
            }

            sent = data;
            return true;
        }

        /// <summary>
        /// The spell as an entry of the FullCharacter list after the team (retail: the spell as <see cref="SpellStream"/>
        /// writes it). The protocol library holds an entry as ten ints, so only a spell of that length fits (no criteria,
        /// two int arguments, as ModifyStat).
        /// </summary>
        public static bool TryFullCharacterEntry(SpellData spell, out FullCharacterMessage.UnknownDataType4 entry)
        {
            entry = null!;
            var writer = new PacketWriter(64);
            SpellStream.WriteSpell(writer, spell);
            ReadOnlySpan<byte> bytes = writer.WrittenSpan;
            if (bytes.Length != 10 * sizeof(int))
                return false;
            var ints = new int[10];
            for (int i = 0; i < ints.Length; i++)
                ints[i] = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(i * sizeof(int)));
            entry = new FullCharacterMessage.UnknownDataType4
            {
                Unknown1 = ints[0], Unknown2 = ints[1], Unknown3 = ints[2], Unknown4 = ints[3], Unknown5 = ints[4],
                Unknown6 = ints[5], Unknown7 = ints[6], Unknown8 = ints[7], Unknown9 = ints[8], Unknown10 = ints[9],
            };
            return true;
        }

        /// <summary>One tower's personal modifiers on (<paramref name="apply"/>) or off the recipient's own character.</summary>
        public static ApplySpellsWithTargetMessage Build(Player recipient, IReadOnlyList<SpellData> spells, bool apply)
            => new()
            {
                Identity = recipient.Identity,
                Spells = [.. spells],
                Target = recipient.Identity,
                Execute = apply ? (byte)1 : (byte)0,
            };
    }
}
