namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Nanos;

    /// <summary>
    /// Team request 120: the Kyr'Ozch Technician's tower buffs (Alien Charging Tower 287515 and 287524/287525/287526)
    /// carry one unselected ToUse leaf, <see cref="Operator.NpcTemplateHash"/> = "KYTE", read from the casting NPC
    /// itself. The caster resolver used to answer only the uploaded-profession leaf for an NPC, so the leaf fell through
    /// to the stat comparison and failed, and the towers never got their buffs.
    /// </summary>
    [TestClass]
    public sealed class NpcTemplateHashSelfCastTests
    {
        const int ChargingTowerId = 287515;
        const int Kyte = 0x4B595445;

        [TestMethod]
        public void AnNpcPassesItsOwnTemplateHashLeafOnItsSelfCast()
        {
            NpcCharacter technician = Npc(7200, "KYTE");
            NanoSpell buff = TowerBuff(withHashLeaf: true);

            Assert.IsTrue(NanoRuntime.CanStartCast(technician, buff, technician, DateTime.UtcNow), "KYTE casts its tower buff");
        }

        [TestMethod]
        public void AnNpcThatUploadedTheNanoStillAnswersItsOwnHash()
        {
            NpcCharacter technician = Npc(7201, "KYTE");
            NanoSpell buff = TowerBuff(withHashLeaf: true);
            technician.UploadedNanoIds.Add(buff.Id);

            Assert.IsTrue(NanoRuntime.CanStartCast(technician, buff, technician, DateTime.UtcNow),
                "the uploaded-profession pass chains into the NPC's own resolver");
        }

        [TestMethod]
        public void AnotherNpcFailsTheHashLeaf()
        {
            NpcCharacter golem = Npc(7202, "GOLM");
            DateTime now = DateTime.UtcNow;

            Assert.IsTrue(NanoRuntime.CanStartCast(golem, TowerBuff(withHashLeaf: false), golem, now), "the rig itself casts");
            Assert.IsFalse(NanoRuntime.CanStartCast(golem, TowerBuff(withHashLeaf: true), golem, now), "GOLM is not KYTE");
        }

        [TestMethod]
        public void APlayerFailsTheHashLeaf()
        {
            Player player = TestWorld.CreatePlayer(7203);
            player.Stats.Set(CharacterStat.MaxHealth, 1000);
            player.Stats.Set(CharacterStat.Health, 1000);
            player.Stats.Set(CharacterStat.MaxNCU, 500);
            player.Stats.Set(CharacterStat.CurrentNano, 500);
            NanoSpell plain = TowerBuff(withHashLeaf: false);
            NanoSpell gated = TowerBuff(withHashLeaf: true);
            player.UploadedNanoIds.Add(plain.Id);
            player.UploadedNanoIds.Add(gated.Id);
            DateTime now = DateTime.UtcNow;

            Assert.IsTrue(NanoRuntime.CanStartCast(player, plain, player, now), "the rig itself casts");
            Assert.IsFalse(NanoRuntime.CanStartCast(player, gated, player, now), "a player is never the technician");
        }

        static NpcCharacter Npc(int instance, string hash)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new StubItemBuilder())
            {
                SpawnHash = hash,
                Attackable = true
            };
            npc.Stats.Set(CharacterStat.Level, 200);
            npc.Stats.Set(CharacterStat.MaxHealth, 1000);
            npc.Stats.Set(CharacterStat.Health, 1000);
            npc.Stats.Set(CharacterStat.MaxNCU, 500);
            return npc;
        }

        /// <summary>Alien Charging Tower 287515 as items.dat holds it: a self buff whose ToUse is the one "104 KYTE" leaf.</summary>
        static NanoSpell TowerBuff(bool withHashLeaf)
            => NanoSpell.From(new ItemTemplate
            {
                Id = ChargingTowerId,
                Name = "Alien Charging Tower",
                Quality = 1,
                Flags = (int)NanoFlags.IsBuff,
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.TimeExist] = 6000,
                    [CharacterStat.Level] = 1,
                    [CharacterStat.MetaType] = 0,
                    [CharacterStat.Can] = unchecked((int)CanFlags.ApplyOnSelf)
                },
                Actions = withHashLeaf
                    ?
                    [
                        new ItemAction
                        {
                            ActionType = (int)ActionType.ToUse,
                            Requirements = [new ItemRequirement { Operator = (int)Operator.NpcTemplateHash, Value = Kyte }]
                        }
                    ]
                    : [],
                SpellList = new Dictionary<EventType, List<ItemSpell>>()
            });
    }
}
