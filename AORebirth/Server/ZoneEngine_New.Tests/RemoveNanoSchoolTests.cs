namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Nanos;

    /// <summary>
    /// "Remove &lt;school&gt; nanos &lt;= N NCU M times" (RemoveNanoEffects 53105, catalog [NCU limit, school, count]):
    /// Machine/ 273194, NCU Crash 263261 and NCU Overload 245485 land on a player and take the most recently cast
    /// nanos of that school at or under the limit out of its NCU (team request #77).
    /// </summary>
    [TestClass]
    public sealed class RemoveNanoSchoolTests
    {
        const int Combat = 1;
        const int Protection = 3;
        const int Psionic = 4;
        const int Space = 5;

        const int MachineId = 273194;
        const int OverloadProtectionId = 245485;

        const int OneHandBlunt = 40001;
        const int OneHandEdged = 40002;
        const int TwoHandBlunt = 40003;
        const int TwoHandEdged = 40004;
        const int BigPsionic = 40005;
        const int ProtectionBuff = 40006;
        const int SpaceBuff = 40007;
        const int CombatBuff = 40008;

        [TestMethod]
        public void MachineRemovesTheThreeMostRecentlyCastPsionicNanosAndLeavesTheOldest()
        {
            StubItemBuilder items = Catalog();
            Player boss = TestWorld.CreatePlayer(2);
            Player player = Ready(1);

            // The request's live example: 1h Blunt, 1h Edged, 2h Blunt, 2h Edged, in that order.
            Cast(player, items, OneHandBlunt, OneHandEdged, TwoHandBlunt, TwoHandEdged, BigPsionic, CombatBuff);

            Assert.IsTrue(Land(boss, player, items, MachineId));

            Assert.IsTrue(player.TryGetBuff(OneHandBlunt, out _), "the oldest Psionic nano stays");
            Assert.IsFalse(player.TryGetBuff(OneHandEdged, out _));
            Assert.IsFalse(player.TryGetBuff(TwoHandBlunt, out _));
            Assert.IsFalse(player.TryGetBuff(TwoHandEdged, out _));
            Assert.IsTrue(player.TryGetBuff(BigPsionic, out _), "a Psionic nano above 65 NCU is skipped and does not count");
            Assert.IsTrue(player.TryGetBuff(CombatBuff, out _), "a school Machine/ has no line for is not touched");
            Assert.AreEqual(20 + 80 + 20, player.UsedNcu, "NCU is freed for what was removed");
        }

        [TestMethod]
        public void FewerMatchingNanosThanTheCountAreAllRemoved()
        {
            StubItemBuilder items = Catalog();
            Player boss = TestWorld.CreatePlayer(2);
            Player player = Ready(1);
            Cast(player, items, OneHandBlunt, SpaceBuff);

            Assert.IsTrue(Land(boss, player, items, MachineId));

            Assert.IsFalse(player.TryGetBuff(OneHandBlunt, out _));
            Assert.IsFalse(player.TryGetBuff(SpaceBuff, out _));
            Assert.AreEqual(0, player.Buffs.Count);

            // Nothing left to remove: the nano still lands.
            Assert.IsTrue(Land(boss, player, items, MachineId));
        }

        [TestMethod]
        public void ARecastNanoCountsAsTheMostRecentlyCast()
        {
            StubItemBuilder items = Catalog();
            Player player = Ready(1);
            Cast(player, items, OneHandBlunt, OneHandEdged, TwoHandBlunt, TwoHandEdged);
            Cast(player, items, OneHandBlunt);

            Assert.IsTrue(NanoRuntime.StripNanoSchool(player, Psionic, maxNcu: 65, count: 1));

            Assert.IsFalse(player.TryGetBuff(OneHandBlunt, out _), "the refreshed nano is the newest");
            Assert.AreEqual(3, player.Buffs.Count);
        }

        [TestMethod]
        public void CastOrderSurvivesARelogWhateverOrderTheNanosComeBackIn()
        {
            StubItemBuilder items = Catalog();
            Player player = Ready(1);
            DateTime expires = DateTime.UtcNow.AddMinutes(10);

            // Stored rows come back newest first: the NCU entry ids, not the list order, say what was cast last.
            player.TryRestoreBuff(Spell(items, TwoHandEdged), player.Identity, nanoInstance: 4, expires);
            player.TryRestoreBuff(Spell(items, TwoHandBlunt), player.Identity, nanoInstance: 3, expires);
            player.TryRestoreBuff(Spell(items, OneHandEdged), player.Identity, nanoInstance: 2, expires);
            player.TryRestoreBuff(Spell(items, OneHandBlunt), player.Identity, nanoInstance: 1, expires);

            Assert.IsTrue(NanoRuntime.StripNanoSchool(player, Psionic, maxNcu: 65, count: 3));

            Assert.AreEqual(1, player.Buffs.Count);
            Assert.IsTrue(player.TryGetBuff(OneHandBlunt, out _));
        }

        [TestMethod]
        public void NcuOverloadLineOnlyHitsTheProfessionsItNames()
        {
            StubItemBuilder items = Catalog();
            Player boss = TestWorld.CreatePlayer(3);

            Player soldier = Ready(1);
            soldier.Stats.Set(CharacterStat.Profession, 1);
            Cast(soldier, items, ProtectionBuff);

            Player doctor = Ready(2);
            doctor.Stats.Set(CharacterStat.Profession, 10);
            Cast(doctor, items, ProtectionBuff);

            Land(boss, soldier, items, OverloadProtectionId);
            Land(boss, doctor, items, OverloadProtectionId);

            Assert.IsFalse(soldier.TryGetBuff(ProtectionBuff, out _), "Soldier is one of Soldier, Engineer or Martial Artist");
            Assert.IsTrue(doctor.TryGetBuff(ProtectionBuff, out _), "Doctor is not on the Protection line");
        }

        [TestMethod]
        public void HostileEntriesAndMalformedArgumentsAreLeftAlone()
        {
            StubItemBuilder items = Catalog();
            Player player = Ready(1);
            items.Add(Nano(40010, Psionic, ncu: 10, strain: 900, flags: NanoFlags.IsHostile));
            Cast(player, items, OneHandBlunt);
            Assert.IsTrue(NanoRuntime.TryApplyImmediate(player, player, 40010, items, new NullInventory(), DateTime.UtcNow,
                gmApply: true));

            Assert.IsFalse(NanoRuntime.StripNanoSchool(player, 0, maxNcu: 65, count: 3));
            Assert.IsFalse(NanoRuntime.StripNanoSchool(player, Psionic, maxNcu: 65, count: 0));
            Assert.AreEqual(2, player.Buffs.Count);

            Assert.IsTrue(NanoRuntime.StripNanoSchool(player, Psionic, maxNcu: 65, count: 3));
            Assert.IsFalse(player.TryGetBuff(OneHandBlunt, out _));
            Assert.IsTrue(player.TryGetBuff(40010, out _), "a debuff takes no NCU and is not removed");
        }

        static Player Ready(int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Stats.Set(CharacterStat.MaxNCU, 500);
            return player;
        }

        static void Cast(Player player, StubItemBuilder items, params int[] nanoIds)
        {
            foreach (int nanoId in nanoIds)
                Assert.IsTrue(NanoRuntime.TryApplyImmediate(player, player, nanoId, items, new NullInventory(), DateTime.UtcNow),
                    "nano " + nanoId + " lands");
        }

        static bool Land(Character source, Character target, StubItemBuilder items, int nanoId)
            => NanoRuntime.TryApplyImmediate(source, target, nanoId, items, new NullInventory(), DateTime.UtcNow, gmApply: true);

        static NanoSpell Spell(StubItemBuilder items, int nanoId)
            => NanoSpell.From(items.CreateTemplate(nanoId, nanoId, quality: 1));

        static StubItemBuilder Catalog()
        {
            // Machine/ 273194 as the database has it: four lines, no conditions.
            var machine = Remover(MachineId,
                Line(65, Psionic, 3), Line(65, Protection, 3), Line(65, 2, 3), Line(65, Space, 3));

            // NCU Overload 245485's Protection line: [Profession = Soldier, Profession = Engineer, Or,
            // Profession = Martial Artist, Or] in the database's postfix order.
            var protectionLine = Line(300, Protection, 1);
            protectionLine.Requirements.AddRange(
            [
                Leaf(CharacterStat.Profession, 1), Leaf(CharacterStat.Profession, 3), Link(Operator.Or),
                Leaf(CharacterStat.Profession, 2), Link(Operator.Or),
            ]);
            var overload = Remover(OverloadProtectionId, protectionLine);

            return new StubItemBuilder()
                .Add(machine)
                .Add(overload)
                .Add(Nano(OneHandBlunt, Psionic, ncu: 20, strain: 101))
                .Add(Nano(OneHandEdged, Psionic, ncu: 20, strain: 102))
                .Add(Nano(TwoHandBlunt, Psionic, ncu: 20, strain: 103))
                .Add(Nano(TwoHandEdged, Psionic, ncu: 20, strain: 104))
                .Add(Nano(BigPsionic, Psionic, ncu: 80, strain: 105))
                .Add(Nano(ProtectionBuff, Protection, ncu: 20, strain: 106))
                .Add(Nano(SpaceBuff, Space, ncu: 20, strain: 107))
                .Add(Nano(CombatBuff, Combat, ncu: 20, strain: 108));
        }

        static ItemSpell Line(int maxNcu, int school, int count)
            => new()
            {
                FunctionType = (int)FunctionType.RemoveNanoEffects,
                Target = (int)ItemTarget.Target,
                TickCount = 1,
                Arguments = new List<object> { maxNcu, school, count },
                Requirements = new List<ItemRequirement>(),
            };

        static ItemRequirement Leaf(CharacterStat stat, int value)
            => new() { StatNumber = (int)stat, Value = value, Operator = (int)Operator.EqualTo };

        static ItemRequirement Link(Operator op) => new() { Operator = (int)op };

        static NanoSpell Remover(int id, params ItemSpell[] lines)
            => NanoSpell.From(new ItemTemplate
            {
                Id = id,
                Name = "Remover " + id,
                Quality = 1,
                Flags = (int)NanoFlags.IsHostile,
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.TimeExist] = 0,
                    [CharacterStat.Can] = unchecked((int)CanFlags.ApplyOnHostile),
                    [CharacterStat.School] = Psionic,
                },
                SpellList = new Dictionary<EventType, List<ItemSpell>> { [EventType.OnUse] = new(lines) },
            });

        static NanoSpell Nano(int id, int school, int ncu, int strain, NanoFlags flags = NanoFlags.IsBuff)
            => NanoSpell.From(new ItemTemplate
            {
                Id = id,
                Name = "Nano " + id,
                Quality = 1,
                Flags = (int)flags,
                CanCancel = true,
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.TimeExist] = 60000,
                    [CharacterStat.Level] = ncu,
                    [CharacterStat.MetaType] = strain,
                    [CharacterStat.School] = school,
                    [CharacterStat.Can] = unchecked((int)(flags.HasFlag(NanoFlags.IsHostile)
                        ? CanFlags.ApplyOnHostile
                        : CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf)),
                },
                SpellList = new Dictionary<EventType, List<ItemSpell>>(),
            });

        sealed class NullInventory : IInventoryRepository
        {
            public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => [];

            public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => [];

            public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => [];

            public int LeaseInstanceIdBlock(int count) => 1;

            public ItemInstanceRecord Insert(ItemInstanceRecord item) => item;

            public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement)
            {
            }

            public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations)
            {
            }

            public void PersistNewAndUpdateLocations(
                IReadOnlyList<ItemInstanceRecord> inserts,
                IReadOnlyList<ItemLocationUpdate> updates)
            {
            }
        }
    }
}
