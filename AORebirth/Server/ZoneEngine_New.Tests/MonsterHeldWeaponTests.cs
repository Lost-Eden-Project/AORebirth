namespace ZoneEngine_New.Tests
{
    using System.Collections.Generic;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>
    /// A player weapon in a monster's hand gives the swing shown as it its MBS and procs; the damage range stays the
    /// monster's own (anarchaeology.github.io/theory/mob-damage.html: Ground Chief Mikkelsen's Dreadloch Modified Shark).
    /// </summary>
    [TestClass]
    public sealed class MonsterHeldWeaponTests
    {
        [TestMethod]
        public void TheHeldWeaponsMbsCapsItsSwingAndNotTheOthers()
        {
            using var world = new DamageToPetTests.World();
            // Mikkelsen's rating. His shark swing scales with 2700 (x 7.75), his punches with all 3093 (x 8.7325).
            world.Mob.Stats.Set(CharacterStat.MartialArts, 3093);
            Assert.AreEqual(775, world.Swing(100, Held(mbs: 2700), martialArts: true));
            Assert.AreEqual(874, world.Swing(100, martialArts: true));
            Assert.AreEqual(874, world.Swing(100, Held(mbs: 0), martialArts: true), "a held weapon without MBS caps nothing");
        }

        [TestMethod]
        public void TheHeldWeaponsProcFiresBesideTheMonsterWeaponsOwn()
        {
            using var world = new DamageToPetTests.World();
            Assert.AreEqual(100 + 1126, world.Swing(100, Held(onHit: Proc())), "the held weapon's proc");
            Assert.AreEqual(100, world.Swing(100, Held()), "a held weapon without one");
            Assert.AreEqual(100 + 1126, world.Swing(100, Held(), onHit: Proc()), "the monster weapon keeps its own");
            Assert.AreEqual(100 + (2 * 1126), world.Swing(100, Held(onHit: Proc()), onHit: Proc()), "each once");
        }

        static ItemSpell Proc() => new()
        {
            FunctionType = (int)FunctionType.CastChance,
            Target = (int)ItemTarget.Target,
            TickCount = 1,
            Arguments = new List<object> { DamageToPetTests.NukeId, 100 },
            Requirements = new List<ItemRequirement>()
        };

        /// <summary>A held weapon with a damage range of its own, which must play no part.</summary>
        static Item Held(int mbs = 0, ItemSpell? onHit = null)
        {
            var definition = new ItemTemplate
            {
                Id = 900003,
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.MinDamage] = 5000,
                    [CharacterStat.MaxDamage] = 9000,
                    [CharacterStat.AMSCap] = mbs
                }
            };
            if (onHit != null)
                definition.SpellList[EventType.OnHit] = [onHit];
            return new Item { LowId = 900003, Definition = definition };
        }
    }
}
