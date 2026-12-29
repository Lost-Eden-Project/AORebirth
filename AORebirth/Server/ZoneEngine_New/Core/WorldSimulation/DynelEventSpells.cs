namespace ZoneEngine_New.Core.WorldSimulation
{
    using System;
    using System.Buffers.Binary;
    using System.Collections;
    using System.Collections.Generic;
    using System.Text;

    using AODB.Common.RDBObjects;
    using AODB.Common.Structs;

    using AORebirth.Enums;

    using ZoneEngine_New.Core.Inventory;

    using AodbEventType = AODB.Common.Enums.EventType;
    using AodbFunctionOperator = AODB.Common.Enums.FunctionOperator;
    using AodbFunctionType = AODB.Common.Enums.FunctionType;
    using AodbOperator = AODB.Common.Enums.Operator;

    /// <summary>
    /// Copies dynel events onto an item template. RDB item records for terminals are often empty
    /// shells; Use and vicinity behaviour lives on the playfield dynel.
    /// </summary>
    public static class DynelEventSpells
    {
        /// <summary>
        /// Copies <see cref="EventType.OnUse"/> and <see cref="EventType.OnTargetInVicinity"/> from
        /// the dynel. Grid teleporters keep <see cref="FunctionType.LineTeleport"/> on vicinity,
        /// not on use.
        /// </summary>
        public static ItemTemplate WithOnUseFromDynel(ItemTemplate template, PlayfieldDynel? dynel)
        {
            ArgumentNullException.ThrowIfNull(template);
            if (dynel?.Modifiers == null)
                return template;

            var spellList = new Dictionary<EventType, List<ItemSpell>>(template.SpellList.Count + 2);
            foreach (KeyValuePair<EventType, List<ItemSpell>> existing in template.SpellList)
                spellList[existing.Key] = existing.Value;

            bool added = CopyEvent(dynel, spellList, AodbEventType.OnUse, EventType.OnUse);
            added |= CopyEvent(dynel, spellList, AodbEventType.OnTargetInVicinity, EventType.OnTargetInVicinity);
            // Ordinary portal entry remains owned by the portal resolver. Trigger-bearing entry
            // lists also need their static owner and authored retained actions on the server.
            List<ItemSpell>? walkIn = ReadWalkIn(dynel);
            if (walkIn != null && walkIn.Exists(NeedsEntryPad))
            {
                spellList[EventType.OnEnter] = walkIn;
                added = true;
            }
            if (!added)
                return template;

            return new ItemTemplate
            {
                Id = template.Id,
                Name = template.Name,
                Quality = template.Quality,
                Flags = template.Flags,
                ItemType = template.ItemType,
                DynelType = template.DynelType,
                MultipleCount = template.MultipleCount,
                Stats = template.Stats,
                Attack = template.Attack,
                Defend = template.Defend,
                SpellList = spellList,
                Actions = template.Actions,
                Relations = template.Relations,
                CanCancel = template.CanCancel
            };
        }

        /// <summary>
        /// The functions a dynel runs when a character walks into it (OnEnter, else OnCollide), with their criteria, or
        /// null when it has none. Door portals gate their teleport on these (Condemned Subway: TeleportProxy only below
        /// level 26, Text "Only level 25 characters and below can enter this dungeon." above it).
        /// </summary>
        public static List<ItemSpell>? ReadWalkIn(PlayfieldDynel? dynel)
        {
            if (dynel?.Modifiers == null)
                return null;

            foreach (AodbEventType source in new[] { AodbEventType.OnEnter, AodbEventType.OnCollide })
            {
                var spells = new Dictionary<EventType, List<ItemSpell>>();
                if (CopyEvent(dynel, spells, source, EventType.OnEnter) && spells.TryGetValue(EventType.OnEnter, out List<ItemSpell>? read))
                    return read;
            }

            return null;
        }

        public static bool IsAreaTrigger(ItemSpell spell)
            => spell.Is(FunctionType.AreaTrigger) || spell.Is(FunctionType.RemoteAreaTrigger);

        /// <summary>
        /// A walk-in row only the server can run, so its placed static needs an entry pad: an AreaTrigger, or the Grid's
        /// Exit to Controller (pf 152 C0480098: OnEnter OrganizationGrid on the character stepping in).
        /// </summary>
        public static bool NeedsEntryPad(ItemSpell spell)
            => IsAreaTrigger(spell) || spell.Is(FunctionType.OrganizationGrid);

        /// <summary>
        /// Whether a walk-in list is also checked against NPCs that step into it: a row acting on the entering character
        /// (not the owner) tests its NPCFamily (Unicorn Laser Fence 278035: Set Health 0 and SetFlag NPCFlags on
        /// npcfamily == 220) or a nano it runs (Unstable Rift 302809: Reduce strain 821 if HasRunningNano 302808, which
        /// only Phobettor runs; live capture 2026-12-13, team request #171) or its template hash (Novictum Pool 281467:
        /// CastNano if NpcTemplateHash is one of two; team request #182). Ordinary pads (teleport rings, traps) stay
        /// player-only; a list carrying an AreaTrigger belongs to the player-driven static event scheduler.
        /// </summary>
        public static bool TargetsNpcs(List<ItemSpell> rows)
        {
            ArgumentNullException.ThrowIfNull(rows);
            if (rows.Exists(IsAreaTrigger))
                return false;

            foreach (ItemSpell row in rows)
            {
                if (row.Target == (int)ItemTarget.User || row.Requirements == null)
                    continue;
                foreach (ItemRequirement leaf in row.Requirements)
                {
                    if (leaf.StatNumber == (int)Characters.CharacterStat.NPCFamily
                        || (Operator)leaf.Operator is Operator.HasRunningNano or Operator.HasRunningNanoLine
                            or Operator.NpcTemplateHash)
                        return true;
                }
            }

            return false;
        }

        static bool CopyEvent(
            PlayfieldDynel dynel,
            Dictionary<EventType, List<ItemSpell>> spellList,
            AodbEventType source,
            EventType destination)
        {
            if (!dynel.Modifiers.TryGetValue(source, out Modifier? modifier)
                || modifier?.Modifiers == null
                || modifier.Modifiers.Count == 0)
                return false;

            var spells = new List<ItemSpell>();
            foreach (KeyValuePair<AodbFunctionType, List<Dictionary<AodbFunctionOperator, object>>> pair
                     in modifier.Modifiers)
            {
                List<Dictionary<AodbFunctionOperator, object>>? sets = pair.Value;
                if (sets == null)
                    continue;

                for (int i = 0; i < sets.Count; i++)
                {
                    ItemSpell? spell = TryMapSpell((int)pair.Key, sets[i]);
                    if (spell == null)
                        continue;
                    RestoreHash(spell);
                    if (spell.Is(FunctionType.SpawnMonster2) && spell.Arguments.Count == 3)
                        RestoreSpawnPosition(spell, dynel.Blob, SameSpawnsBefore(spells, spell));
                    spells.Add(spell);
                }
            }

            if (spells.Count == 0)
                return false;

            if (spellList.TryGetValue(destination, out List<ItemSpell>? existing))
            {
                var merged = new List<ItemSpell>(existing.Count + spells.Count);
                merged.AddRange(existing);
                merged.AddRange(spells);
                spellList[destination] = merged;
            }
            else
            {
                spellList[destination] = spells;
            }

            return true;
        }

        static ItemSpell? TryMapSpell(int functionType, Dictionary<AodbFunctionOperator, object>? arguments)
        {
            if (arguments == null)
                return null;

            var spell = new ItemSpell
            {
                FunctionType = functionType,
                Target = ToInt(Get(arguments, AodbFunctionOperator.ApplyOn)),
                TickCount = ToInt(Get(arguments, AodbFunctionOperator.Duration)),
                TickInterval = unchecked((uint)ToInt(Get(arguments, AodbFunctionOperator.Interval))),
                Metadata35 = arguments.TryGetValue(AodbFunctionOperator.TargetList, out object? metadata35)
                    ? ToInt(metadata35) : -1,
                Arguments = MapArguments(Get(arguments, AodbFunctionOperator.Arg1)),
                Requirements = MapCriteria(Get(arguments, AodbFunctionOperator.Criteria))
            };
            return spell;
        }

        /// <summary>
        /// AODB's placed-object parser reverses the four hash characters (the Crypt of Home switch's NECR reads RCEN), so
        /// no spawn hash on a placed object matched a template and its NPCs came up as the AAAA placeholder.
        /// </summary>
        static void RestoreHash(ItemSpell spell)
        {
            if ((FunctionType)spell.FunctionType is not (FunctionType.SpawnMonster2 or FunctionType.SpawnMonsterRot
                    or FunctionType.SpawnItem or FunctionType.RndSpawnItem or FunctionType.DelayedSpawnNpc
                    or FunctionType.SummonPet or FunctionType.SpawnQuest or FunctionType.SolveQuest)
                || !spell.TryReadString(0, out string reversed))
                return;

            char[] hash = reversed.ToCharArray();
            Array.Reverse(hash);
            spell.Arguments[0] = new string(hash);
        }

        /// <summary>How many of <paramref name="spells"/> are the same SpawnMonster2 row but for its position.</summary>
        static int SameSpawnsBefore(List<ItemSpell> spells, ItemSpell spell)
        {
            int count = 0;
            foreach (ItemSpell other in spells)
            {
                if (other.Is(FunctionType.SpawnMonster2) && other.Arguments.Count >= 3 && other.TickCount == spell.TickCount
                    && other.TickInterval == spell.TickInterval && other.Target == spell.Target
                    && Equals(other.Arguments[0], spell.Arguments[0]) && Equals(other.Arguments[1], spell.Arguments[1])
                    && Equals(other.Arguments[2], spell.Arguments[2]))
                    count++;
            }

            return count;
        }

        /// <summary>
        /// AODB keeps SpawnMonster2's hash, level and lifetime and skips the rest of the row. Reads Flags and RelX/Y/Z
        /// back from the dynel's own bytes, so a lever's monster comes up at its authored spot and not on the player who
        /// pulled it (retail capture 2026-12-28: Necromancers at 304,34,225 and 304,34,217). The row is found by its bytes;
        /// <paramref name="skip"/> passes over earlier rows that differ only in position.
        /// </summary>
        static void RestoreSpawnPosition(ItemSpell spell, byte[]? blob, int skip)
        {
            const int KnownBytes = 28;
            const int PositionArguments = 4;
            if (blob == null || !spell.TryReadString(0, out string hash) || hash.Length != 4
                || !spell.TryReadInt(1, out int level) || !spell.TryReadInt(2, out int lifetime))
                return;

            Span<byte> row = stackalloc byte[KnownBytes];
            BinaryPrimitives.WriteInt32BigEndian(row, spell.TickCount);
            BinaryPrimitives.WriteUInt32BigEndian(row[4..], spell.TickInterval);
            BinaryPrimitives.WriteInt32BigEndian(row[8..], spell.Target);
            BinaryPrimitives.WriteInt32BigEndian(row[12..], Math.Max(0, spell.Metadata35));
            Encoding.ASCII.GetBytes(hash, row[16..]);
            BinaryPrimitives.WriteInt32BigEndian(row[20..], level);
            BinaryPrimitives.WriteInt32BigEndian(row[24..], lifetime);

            ReadOnlySpan<byte> rest = blob;
            while (true)
            {
                int at = rest.IndexOf(row);
                if (at < 0)
                    return;
                rest = rest[(at + KnownBytes)..];
                if (skip-- == 0)
                    break;
            }

            if (rest.Length < PositionArguments * sizeof(int))
                return;
            for (int i = 0; i < PositionArguments; i++)
                spell.Arguments.Add(BinaryPrimitives.ReadInt32BigEndian(rest[(i * sizeof(int))..]));
        }

        static List<object> MapArguments(object? raw)
        {
            var result = new List<object>();
            if (raw is string text)
            {
                result.Add(text);
                return result;
            }

            if (raw is not IList list)
                return result;

            for (int i = 0; i < list.Count; i++)
            {
                object? value = list[i];
                if (value is string s)
                    result.Add(s);
                else
                    result.Add(ToInt(value));
            }

            return result;
        }

        static List<ItemRequirement> MapCriteria(object? raw)
        {
            var result = new List<ItemRequirement>();
            if (raw is not IList list)
                return result;

            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is not RequirementCriterion criterion)
                    continue;

                // AODB criteria are postfix: leaves, then the And / Or / Not rows that link them. Leaves carry no
                // ChildOperator, so ItemTemplate.MeetsRequirements reads them as that expression ("Level > 1, Cash > 999,
                // Or" is either, not both).
                result.Add(
                    new ItemRequirement
                    {
                        StatNumber = criterion.Stat,
                        Operator = (int)criterion.Operator,
                        Value = unchecked((int)criterion.Value),
                        ChildOperator = 0,
                        Target = 0
                    });
            }

            return result;
        }

        static object? Get(Dictionary<AodbFunctionOperator, object> arguments, AodbFunctionOperator key)
            => arguments.TryGetValue(key, out object? value) ? value : null;

        static int ToInt(object? raw)
        {
            return raw switch
            {
                int i => i,
                short s => s,
                long l => (int)l,
                byte b => b,
                uint u => unchecked((int)u),
                float f => (int)f,
                AodbOperator op => (int)op,
                _ => 0
            };
        }
    }
}
