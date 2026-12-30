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

        /// <summary>Bug #1316: a tower that never fights would heal without pause, so it carries no regeneration of its own.</summary>
        [TestMethod]
        [DataRow("SXAD")]
        [DataRow("SXAR")]
        public void AunesTowersDoNotRegenerate(string hash)
        {
            if (!_data!.TryResolveMobTemplate(hash, 250, out MobTemplate tower))
                Assert.Inconclusive(hash + " is not in the GameData at " + _root);

            Assert.AreEqual(0, tower.Stats[(int)CharacterStat.HealDelta]);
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
