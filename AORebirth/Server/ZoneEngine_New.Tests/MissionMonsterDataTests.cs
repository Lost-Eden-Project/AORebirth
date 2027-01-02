namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;

    using AORebirth.Core.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Mobs;

    /// <summary>The monsters Rubi-Ka missions pick from (Dungeons/Families.json, Mission true), as the runtime GameData has them.</summary>
    [TestClass]
    public sealed class MissionMonsterDataTests
    {
        static string _root = string.Empty;
        static GameDataStore? _data;

        [ClassInitialize]
        public static void Load(TestContext context)
        {
            _root = GameDataPaths.ResolveRuntimeRoot();
            if (!File.Exists(GameDataPaths.ResolveFile(_root, "Dungeons/Families.json")))
                Assert.Inconclusive("The GameData at " + _root + " has no Dungeons/Families.json.");
            _data = new GameDataStore(new SilentLogger(), null, _root);
        }

        /// <summary>
        /// Bugs #1214 and #933: without equipment a monster has no clothes, no weapon and no nanos, so it stood naked and
        /// took its beating.
        /// </summary>
        [TestMethod]
        public void EveryMissionMonsterHasSomethingToFightWith()
        {
            var bare = new List<string>();
            foreach ((string hash, int low, int high) in MissionFamilies())
            {
                int step = Math.Max(1, (high - low) / 12);
                for (int level = low; level <= high; level += step)
                    if (_data!.TryResolveMobTemplate(hash, level, out MobTemplate template) && template.Equipment.Count == 0)
                        bare.Add(hash + " " + template.Name + " " + level);
            }

            Assert.AreEqual(0, bare.Count, string.Join("; ", bare.Take(60)));
        }

        /// <summary>Bug #1321: the coolant is a quest item of the Hunter Droids' own place, not mission loot.</summary>
        [TestMethod]
        public void NoMissionMonsterDropsTheFluorocarbonLiquidCoolant()
        {
            string[] droppers = MissionFamilies()
                .Where(family => _data!.TryResolveMobTemplate(family.Hash, family.High, out MobTemplate template)
                    && template.ItemTable.Any(row => row.Hash == "FLLI"))
                .Select(family => family.Hash).ToArray();

            Assert.AreEqual(0, droppers.Length, string.Join(", ", droppers));
            Assert.IsTrue(_data!.TryResolveMobTemplate("HUDR", 120, out MobTemplate droid)
                && droid.ItemTable.Any(row => row.Hash == "FLLI"), "the Hunter Droids themselves keep the drop");
        }

        /// <summary>
        /// Bug #978: Nanomutants belong to Avalon and to Ashley Winstead's quest. Missions field a copy under its own hash, so
        /// a mission kill does not count for the quest, with stats in line with the other mission monsters of its level.
        /// </summary>
        [TestMethod]
        public void MissionsFieldACopyOfTheNanomutantInLineWithTheOtherMonsters()
        {
            (string Hash, int Low, int High)[] families = [.. MissionFamilies()];
            Assert.IsFalse(families.Any(family => family.Hash == "OMUT"), "the quest's own monster stays in Avalon");
            (string copy, int low, int high) = families.Single(family => family.Hash == MissionNanomutant);
            Assert.AreEqual((80, 300), (low, high));

            foreach (int level in new[] { 80, 100, 130, 160, 190, 220, 245 })
            {
                Assert.IsTrue(_data!.TryResolveMobTemplate(copy, level, out MobTemplate mutant));
                Assert.AreEqual("Nanomutant", mutant.Name);
                MobTemplate[] others = [.. families.Where(family => family.Hash != copy && family.Low <= level && level <= family.High)
                    .Select(family => _data.TryResolveMobTemplate(family.Hash, level, out MobTemplate other) ? other : null)
                    .OfType<MobTemplate>()];
                Assert.IsTrue(others.Length >= 3, "level " + level + ": " + others.Length + " others");
                foreach (CharacterStat stat in new[] { CharacterStat.MaxHealth, CharacterStat.ProjectileAC, CharacterStat.MeleeAC, CharacterStat.PhysicalInit, (CharacterStat)168 })
                {
                    int[] values = [.. others.Select(other => other.Stats.GetValueOrDefault((int)stat)).Order()];
                    int middle = values[values.Length / 2];
                    int own = mutant.Stats[(int)stat];
                    Assert.IsTrue(own >= middle * 0.6 && own <= middle * 1.6, stat + " at level " + level + ": " + own + ", the others' middle is " + middle);
                }
            }
        }

        const string MissionNanomutant = "ARKGZR";

        /// <summary>
        /// Bug #1201: above level 220 some bosses climbed to ten million health at level 400, so the same mission gave one of
        /// 450,000 or one of 1,150,000. A boss has about four times an ordinary mission monster's health.
        /// </summary>
        [TestMethod]
        public void NoMissionBossHasMoreThanSixTimesAnOrdinaryMonstersHealth()
        {
            using JsonDocument templates = JsonDocument.Parse(File.ReadAllText(GameDataPaths.ResolveFile(_root, "NpcTemplates.json")));
            string[] bosses = [.. templates.RootElement.GetProperty("ARONKF").GetProperty("Children").EnumerateArray().Select(child => child.GetString()!)];
            Assert.IsTrue(bosses.Length > 30, bosses.Length + " bosses");
            (string Hash, int Low, int High)[] families = [.. MissionFamilies()];
            var wrong = new List<string>();
            for (int level = 200; level <= 300; level += 2)
            {
                int[] others = [.. families.Where(family => family.Low <= level && level <= family.High)
                    .Select(family => _data!.TryResolveMobTemplate(family.Hash, level, out MobTemplate other) ? other.Stats.GetValueOrDefault((int)CharacterStat.MaxHealth) : 0)
                    .Where(health => health > 0).Order()];
                int middle = others[others.Length / 2];
                foreach (string boss in bosses)
                {
                    Assert.IsTrue(_data!.TryResolveMobTemplate(boss, level, out MobTemplate template), boss);
                    int health = template.Stats[(int)CharacterStat.MaxHealth];
                    if (health > middle * 6L)
                        wrong.Add(boss + " at " + level + ": " + health + " against " + middle);
                }
            }

            Assert.AreEqual(0, wrong.Count, wrong.Count + " of them, such as " + string.Join("; ", wrong.Take(5)));
        }

        /// <summary>
        /// Bug #1316: a tower that never fights would heal without pause while it is being shot. So it either carries no
        /// regeneration of its own or holds its fight (HoldsFight), which stops it until the fight is over.
        /// </summary>
        [TestMethod]
        [DataRow("SXAD")]
        [DataRow("SXAR")]
        public void AunesTowersDoNotRegenerateInTheirFight(string hash)
        {
            if (!_data!.TryResolveMobTemplate(hash, 250, out MobTemplate tower))
                Assert.Inconclusive(hash + " is not in the GameData at " + _root);

            Assert.IsTrue(tower.Stats[(int)CharacterStat.HealDelta] == 0 || (MonsterCombatRulesCatalog.For(_root).TryGet(hash, out MonsterCombatRules rules)
                && rules.Features?.Contains(NpcFeature.HoldsFight) == true), hash);
        }

        static IEnumerable<(string Hash, int Low, int High)> MissionFamilies()
        {
            using JsonDocument file = JsonDocument.Parse(File.ReadAllText(GameDataPaths.ResolveFile(_root, "Dungeons/Families.json")));
            foreach (JsonProperty family in file.RootElement.EnumerateObject())
            {
                JsonElement row = family.Value;
                if (row.GetProperty("Mission").GetBoolean() && row.GetProperty("Combat").GetBoolean() && _data!.HasMobTemplate(family.Name))
                    yield return (family.Name, row.GetProperty("Levels")[0].GetInt32(), row.GetProperty("Levels")[1].GetInt32());
            }
        }

        sealed class SilentLogger : ZoneEngine_New.Core.Logging.IZoneLogger
        {
            public void Debug(string message) { }
            public void Info(string message) { }
            public void Warn(string message) { }
            public void Error(string message) { }
            public void Error(Exception exception, string message) { }
            public ZoneEngine_New.Core.Logging.IZoneLogger CreateForPlayfield(int playfieldId) => this;
        }
    }
}
