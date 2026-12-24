namespace ZoneEngine_New.Tests
{
    using System.Collections.Generic;

    using AORebirth.Core.GameData;
    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>
    /// Armour cuts nano and perk damage as it cuts a weapon hit: AC/10 off the hit's maximum, never below its minimum
    /// (retail: Volcanic Eruption hits high-AC MSOA mobs for the same number every time). Every hit runs the real
    /// ItemUseFunctions path a landing nano, perk or proc takes.
    /// </summary>
    [TestClass]
    public sealed class NanoArmorClassTests
    {
        const int Hits = 200;

        [TestMethod]
        public void ANukeOnATargetWithHighArmourHitsItsMinimumEveryTime()
        {
            (Player caster, Player target) = Pair();
            target.Stats.Set(CharacterStat.FireAC, 5000, StatDetail.Base, dirty: false);

            foreach (int hit in Damage(caster, target, Spell(FunctionType.Hit, -100, -200, (int)CharacterStat.FireAC)))
                Assert.AreEqual(100, hit);
        }

        [TestMethod]
        public void ArmourTakesATenthOfItselfOffTheMaximum()
        {
            (Player caster, Player target) = Pair();
            target.Stats.Set(CharacterStat.FireAC, 500, StatDetail.Base, dirty: false);

            List<int> hits = Damage(caster, target, Spell(FunctionType.Hit, -100, -200, (int)CharacterStat.FireAC));
            foreach (int hit in hits)
                Assert.IsTrue(hit is >= 100 and <= 150, $"Hit {hit} outside 100-150 (200 less 500 AC / 10).");
            Assert.IsTrue(hits.Exists(hit => hit > 100), "The range above the minimum still rolls.");
        }

        [TestMethod]
        public void ArmourOfAnotherDamageTypeDoesNotCutTheHit()
        {
            (Player caster, Player target) = Pair();
            target.Stats.Set(CharacterStat.ChemicalAC, 5000, StatDetail.Base, dirty: false);

            List<int> hits = Damage(caster, target, Spell(FunctionType.Hit, -100, -200, (int)CharacterStat.FireAC));
            Assert.IsTrue(hits.Exists(hit => hit > 150), "Chemical AC must not cut a fire hit.");
        }

        [TestMethod]
        public void NegativeArmourAddsNoDamage()
        {
            (Player caster, Player target) = Pair();
            target.Stats.Set(CharacterStat.FireAC, -5000, StatDetail.Base, dirty: false);

            foreach (int hit in Damage(caster, target, Spell(FunctionType.Hit, -100, -200, (int)CharacterStat.FireAC)))
                Assert.IsTrue(hit is >= 100 and <= 200, $"Hit {hit} outside the nano's own 100-200.");
        }

        [TestMethod]
        public void ArmourNeverTurnsAHitIntoNothing()
        {
            (Player caster, Player target) = Pair();
            target.Stats.Set(CharacterStat.FireAC, 1_000_000, StatDetail.Base, dirty: false);

            foreach (int hit in Damage(caster, target, Spell(FunctionType.Hit, -1, -1000, (int)CharacterStat.FireAC)))
                Assert.AreEqual(1, hit);
        }

        [TestMethod]
        public void AddDamageRaisesTheMinimumArmourCannotCutBelow()
        {
            (Player caster, Player target) = Pair();
            caster.Stats.Set(CharacterStat.FireDamageModifier, 50, StatDetail.Base, dirty: false);
            target.Stats.Set(CharacterStat.FireAC, 5000, StatDetail.Base, dirty: false);

            foreach (int hit in Damage(caster, target, Spell(FunctionType.Hit, -100, -200, (int)CharacterStat.FireAC)))
                Assert.AreEqual(150, hit);
        }

        [TestMethod]
        public void APerkAttackIsCutByTheArmourOfItsTemplateDamageType()
        {
            // Pulverize [Health, -72, -145, 0] hits as its template's Melee AC.
            (Player caster, Player target) = Pair();
            target.Stats.Set(CharacterStat.MeleeAC, 10000, StatDetail.Base, dirty: false);

            foreach (int hit in Damage(caster, target, Spell(FunctionType.SpecialHit, -72, -145, 0),
                templateDamageType: (int)CharacterStat.MeleeAC))
                Assert.AreEqual(72, hit);
        }

        [TestMethod]
        public void ADrainHealsAShareOfTheDamageArmourLeft()
        {
            (Player caster, Player target) = Pair();
            target.Stats.Set(CharacterStat.FireAC, 5000, StatDetail.Base, dirty: false);
            caster.Stats.Set(CharacterStat.Health, 1000, StatDetail.Base, dirty: false);
            ItemSpell drain = Spell(FunctionType.DrainHit, -100, -200, (int)CharacterStat.FireAC, 50);

            List<int> hits = Damage(caster, target, drain, count: 1);
            Assert.AreEqual(100, hits[0]);
            Assert.AreEqual(1050, caster.Stats.GetOrZero(CharacterStat.Health));
        }

        [TestMethod]
        public void AFixedTickIsNotChangedByArmour()
        {
            (Player caster, Player target) = Pair();
            target.Stats.Set(CharacterStat.FireAC, 5000, StatDetail.Base, dirty: false);

            foreach (int hit in Damage(caster, target, Spell(FunctionType.Hit, -50, -50, (int)CharacterStat.FireAC), isTick: true))
                Assert.AreEqual(50, hit);
        }

        [TestMethod]
        public void ArmourDoesNotCutAHeal()
        {
            (Player caster, Player target) = Pair();
            target.Stats.Set(CharacterStat.FireAC, 5000, StatDetail.Base, dirty: false);
            target.Stats.Set(CharacterStat.Health, 1000, StatDetail.Base, dirty: false);

            Assert.IsTrue(Execute(caster, target, Spell(FunctionType.Hit, 200, 200, (int)CharacterStat.FireAC)));
            Assert.AreEqual(1200, target.Stats.GetOrZero(CharacterStat.Health));
        }

        /// <summary>The damage of each of <paramref name="count"/> hits of <paramref name="spell"/> from caster on target.</summary>
        static List<int> Damage(Player caster, Player target, ItemSpell spell, int count = Hits, bool isTick = false,
            int templateDamageType = 0)
        {
            var hits = new List<int>(count);
            for (int i = 0; i < count; i++)
            {
                int before = target.Stats.GetOrZero(CharacterStat.Health);
                Assert.IsTrue(Execute(caster, target, spell, isTick, templateDamageType));
                hits.Add(before - target.Stats.GetOrZero(CharacterStat.Health));
            }

            return hits;
        }

        static bool Execute(Player caster, Player target, ItemSpell spell, bool isTick = false, int templateDamageType = 0)
            => ItemUseFunctions.TryExecute(9002, target, caster, spell, new StubInventoryRepository(), new StubItemBuilder(),
                isTick: isTick, templateDamageType: templateDamageType);

        static ItemSpell Spell(FunctionType function, params int[] args)
        {
            var arguments = new List<object> { (int)CharacterStat.Health };
            foreach (int arg in args)
                arguments.Add(arg);
            return new ItemSpell
            {
                FunctionType = (int)function, Target = 2, Arguments = arguments, Requirements = new List<ItemRequirement>()
            };
        }

        static (Player Caster, Player Target) Pair()
        {
            Player target = CreatePlayer(11, health: 1_000_000, maxHealth: 2_000_000);
            target.ActionRestrictionFlags = ActionRestrictionFlags.PvPEnabled;
            Player caster = CreatePlayer(12, health: 1000, maxHealth: 2000);
            return (caster, target);
        }

        static Player CreatePlayer(int instance, int health, int maxHealth)
        {
            Player player = TestWorld.CreatePlayer(instance);
            player.Stats.Set(CharacterStat.MaxHealth, maxHealth, StatDetail.Base, dirty: false);
            player.Stats.Set(CharacterStat.Health, health, StatDetail.Base, dirty: false);
            var session = new RecordingZoneSession();
            session.BindPlayer(player);
            player.Session = session;
            return player;
        }
    }
}
