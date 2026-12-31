namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using AORebirth.Core.GameData;
    using AORebirth.Enums;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Mobs;

    /// <summary>
    /// Bug #882: Summoning of Distral and Summoning of Duoco named a pet the GameData had no monster for, and the
    /// Metaphysicist got a level 1 stand-in that cannot fight.
    /// </summary>
    [TestClass]
    public sealed class MezzPetTemplateTests
    {
        [TestMethod]
        [DataRow(156118, "ONFA", "Confane")]
        [DataRow(156119, "ISTR", "Distral")]
        [DataRow(156120, "HGMG", "Duoco")]
        public void ASummoningNanoBringsThePetItIsNamedFor(int nano, string hash, string pet)
        {
            var data = new GameDataStore(new SilentLogger(), null, GameDataPaths.ResolveRuntimeRoot());
            var catalog = new ItemTemplateCatalog(data, new SilentLogger());
            if (!catalog.TryGet(nano, out ItemTemplate template))
                Assert.Inconclusive("Nano " + nano + " is not in the runtime items.dat.");

            Assert.AreEqual("Summoning of " + pet, template.Name);
            (string summoned, int level) = Summons(template).Single();
            Assert.AreEqual(hash, summoned);

            Assert.IsTrue(data.TryResolveMobTemplate(summoned, level, out MobTemplate mob), pet + " has no monster");
            Assert.AreEqual(pet, mob.Name, "the nano brought a stand-in");
            Assert.AreEqual(level, mob.Stats[(int)CharacterStat.Level], "its data is for the level the nano summons");
            Assert.IsFalse(mob.Has(NpcFeature.NoCombat), pet + " cannot fight");
            Assert.IsTrue(mob.Equipment.Count > 0, pet + " has no weapon");
        }

        /// <summary>A stronger pet of the line never has less health than a weaker one.</summary>
        [TestMethod]
        public void TheMezzPetsGrowWithTheirLevel()
        {
            var data = new GameDataStore(new SilentLogger(), null, GameDataPaths.ResolveRuntimeRoot());
            int last = 0;
            foreach ((string hash, int level) in new[] { ("GCBI", 72), ("IGMI", 85), ("EMEN", 110), ("HGMG", 135), ("ISTR", 150), ("ONFA", 166), ("BLTH", 175) })
            {
                Assert.IsTrue(data.TryResolveMobTemplate(hash, level, out MobTemplate mob), hash);
                int health = mob.Stats[(int)CharacterStat.MaxHealth];
                Assert.IsTrue(health > last, $"{mob.Name} (level {level}) has {health} health, the pet before it {last}");
                last = health;
            }
        }

        static IEnumerable<(string Hash, int Level)> Summons(ItemTemplate template)
            => from use in template.SpellList.Values
               from spell in use
               where spell.Is(FunctionType.SummonPet)
               select (spell.TryReadString(0, out string hash) ? hash : "", spell.TryReadInt(1, out int level) ? level : 0);

        sealed class SilentLogger : IZoneLogger
        {
            public void Debug(string message) { }
            public void Info(string message) { }
            public void Warn(string message) { }
            public void Error(string message) { }
            public void Error(Exception exception, string message) { }
            public IZoneLogger CreateForPlayfield(int playfieldId) => this;
        }
    }
}
