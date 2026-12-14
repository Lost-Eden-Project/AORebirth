namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using AORebirth.Core.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Quests.Dungeons;

/// <summary>
/// Team request #68: a Clan player's Rubi-Ka mission fielded the Clan Robotbuilders' robots (H676 and kin, template Side
/// 1) and an Omni player's the OT ones, which the client's Tab skips as friendly. Families.json gives those families no
/// Side, so the family now takes its template's Side stat, and the own-side rule covers every category, not only humans.
/// </summary>
[TestClass]
public sealed class MissionFamilySideTests
{
    const int SideStat = (int)CharacterStat.Side;

    [TestMethod]
    public void AFamilyWithoutASideInTheFileTakesItsTemplatesSideStat()
    {
        var data = new StubGameData(HashItemCatalog.Parse("{}"), mobs: new Dictionary<string, MobTemplate>
        {
            ["H676"] = new MobTemplate { Name = "Clan Robotbuilder", Stats = { [SideStat] = 1 } },
            ["H677"] = new MobTemplate { Name = "OT Robotbuilder", Stats = { [SideStat] = 2 } },
            ["WOLF"] = new MobTemplate { Name = "Wolf" }
        });

        Assert.AreEqual(1, DungeonPresets.ResolveFamilySide(data, "H676", null));
        Assert.AreEqual(2, DungeonPresets.ResolveFamilySide(data, "H677", null));
        Assert.IsNull(DungeonPresets.ResolveFamilySide(data, "WOLF", null), "A template without a Side stat gives none.");
        Assert.IsNull(DungeonPresets.ResolveFamilySide(data, "NONE", null), "An unknown hash gives none.");
        Assert.AreEqual(3, DungeonPresets.ResolveFamilySide(data, "H676", 3), "The file's Side wins over the template's.");
    }

    [TestMethod]
    public void AClanOrOmniPlayerNeverMeetsTheirOwnSideWhateverTheCategory()
    {
        DungeonPresets.MissionFamily clanRobots = Family("H676", "robot", side: 1);
        DungeonPresets.MissionFamily omniRobots = Family("H677", "robot", side: 2);
        DungeonPresets.MissionFamily clanHumans = Family("H100", "human", side: 1);
        DungeonPresets.MissionFamily neutralHumans = Family("H101", "human", side: 3);
        DungeonPresets.MissionFamily sideZero = Family("H102", "monster", side: 0);
        DungeonPresets.MissionFamily sideless = Family("WOLF", "monster", side: null);

        // Clan (1): no Clan families of any category; Omni, neutral, side 0 and sideless ones stay.
        Assert.IsFalse(clanRobots.FieldsAgainst(1), "Clan robots in a Clan mission: the defect.");
        Assert.IsFalse(clanHumans.FieldsAgainst(1));
        Assert.IsTrue(omniRobots.FieldsAgainst(1));
        Assert.IsTrue(neutralHumans.FieldsAgainst(1));
        Assert.IsTrue(sideZero.FieldsAgainst(1));
        Assert.IsTrue(sideless.FieldsAgainst(1));

        // Omni (2), mirrored.
        Assert.IsFalse(omniRobots.FieldsAgainst(2), "OT robots in an Omni mission: the defect.");
        Assert.IsTrue(clanRobots.FieldsAgainst(2));
        Assert.IsTrue(clanHumans.FieldsAgainst(2));
        Assert.IsTrue(neutralHumans.FieldsAgainst(2));
        Assert.IsTrue(sideZero.FieldsAgainst(2));
        Assert.IsTrue(sideless.FieldsAgainst(2));

        // A neutral player (0) meets everyone, as before.
        foreach (DungeonPresets.MissionFamily family in new[] { clanRobots, omniRobots, clanHumans, neutralHumans, sideZero, sideless })
            Assert.IsTrue(family.FieldsAgainst(0), family.Hash);
    }

    /// <summary>
    /// The runtime GameData's Rubi-Ka population, picked as the terminal picks it: no family whose template is the player's
    /// own side, robot or human, for either side, at any quality and seed.
    /// </summary>
    [TestMethod]
    public void TheRubiKaPickNeverFieldsTheOwnSidesFamilies()
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !File.Exists(Path.Combine(root, "Dungeons", "Families.json")))
            Assert.Inconclusive("Set " + GameDataPaths.EnvironmentVariableName + " to a GameData with Dungeons/Families.json.");
        var data = new GameDataStore(new Logger(), null, root);
        DungeonPresets presets = DungeonPresets.Load(data, new Logger());

        int checkedPicks = 0;
        int ownSideFamiliesSeen = 0;
        for (int quality = 1; quality <= 250; quality += 3)
        {
            ResolvedDungeon? resolved = presets.Resolve(new DungeonRequest { Population = new DungeonPopulationBlock { Preset = "rubika" } },
                quality, out string? problem);
            if (resolved == null)
            {
                if (problem != null && problem.Contains("rubika", StringComparison.Ordinal))
                    Assert.Inconclusive("The runtime GameData has no rubika population: " + problem);
                continue;
            }
            foreach (int seed in new[] { 1140174067, quality * 7919, 42 })
            {
                foreach (int side in new[] { 1, 2 })
                {
                    DungeonPopulationBlock? picked = presets.Pick(resolved.Population, quality, side,
                        new Random(unchecked(seed * 92821 + 17)), out problem);
                    Assert.IsNotNull(picked, "QL " + quality + ": " + problem);
                    foreach (string hash in picked.Npcs!)
                    {
                        if (data.TryGetMobTemplate(hash, out MobTemplate template)
                            && template.Stats.TryGetValue(SideStat, out int templateSide) && templateSide == side)
                            ownSideFamiliesSeen++;
                        Assert.AreNotEqual(side, DungeonPresets.ResolveFamilySide(data, hash, null),
                            "QL " + quality + " side " + side + " seed " + seed + " fielded own-side family " + hash);
                    }
                    checkedPicks++;
                }
            }
        }
        Assert.IsTrue(checkedPicks > 0, "No rubika mission resolved.");
        Assert.AreEqual(0, ownSideFamiliesSeen);
    }

    static DungeonPresets.MissionFamily Family(string hash, string category, int? side)
        => new(hash, 1, category, null, side, 1, 250);

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) { }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }
}
