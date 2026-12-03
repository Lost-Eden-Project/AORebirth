namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using AORebirth.Core.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Quests.Dungeons;

/// <summary>
/// Bug 837 (team request 70): an RK mission skeleton was locked. Every placed container rolled the OpenHidden slider's
/// Chests.LockedChancePercent whatever kind it was drawn as. The RK chest block now lists its lockable kinds (only the
/// Treasure chests 162447 and 162448); every other kind always opens. Against the runtime GameData
/// (AO_REBIRTH_GAMEDATA_PATH): Dungeons presets and Missions.json, as an accepted RK mission resolves them.
/// </summary>
[TestClass]
public sealed class RkMissionChestLockTests
{
    static readonly int[] Treasure = [162447, 162448];

    /// <summary>Every other kind the RK site pools place (Dungeons/Chests.json "rk" LootByTemplate).</summary>
    static readonly int[] Unlockable =
    [
        23163, 213437, 213436, 212907, 213439, 213434, 213433, 212902, 212905, 212906, 212909, 212908,
        162451, 162452, 162453, 162454, 162630, 162631, 162632
    ];

    [TestMethod]
    public void OnTheRightOpenHiddenSliderOnlyTreasureChestsAreEverLocked()
    {
        foreach (string mission in new[] { "rkSolo", "rkTeam" })
        {
            DungeonChestBlock chests = RkChests(mission, openHidden: 100);
            Assert.AreEqual(40, chests.LockedChancePercent, mission + ": the Right end locks 40% of lockable chests");
            Assert.IsNull(chests.Problem(), mission);
            CollectionAssert.AreEquivalent(Treasure, chests.LockableTemplates, mission);

            // The defect: a skeleton (or any other kind) drawn from these seeds came out locked about 40% of the time.
            int treasureLocks = 0;
            for (int seed = 1; seed <= 200; seed++)
            {
                var locks = new Random(unchecked(seed * 7349 + 3));
                foreach (int kind in Unlockable)
                    Assert.AreEqual(0, chests.RollLock(kind, 150, locks), mission + ": kind " + kind + " locked (seed " + seed + ")");
                foreach (int kind in Treasure)
                    treasureLocks += chests.RollLock(kind, 150, locks) > 0 ? 1 : 0;
            }
            Assert.IsTrue(treasureLocks is > 100 and < 300, mission + ": Treasure chests still lock (" + treasureLocks + " of 400)");
        }
    }

    [TestMethod]
    public void ALockableChestKeepsTheLockItsPlaceInTheSeedGaveItBefore()
    {
        // Each chest takes its roll whatever its kind, so a Treasure chest's lock is the one the seed gave it before the
        // setting existed; only the unlockable kinds between it and the start of the list lose theirs.
        var every = new DungeonChestBlock { LockedChancePercent = 40 };
        var rk = new DungeonChestBlock { LockedChancePercent = 40, LockableTemplates = Treasure };
        int[] kinds = [213433, 162447, 23163, 212909, 162448, 213434, 162447, 162451, 162448];
        for (int seed = 1; seed <= 200; seed++)
        {
            var before = new Random(unchecked(seed * 7349 + 3));
            var after = new Random(unchecked(seed * 7349 + 3));
            foreach (int kind in kinds)
            {
                int old = every.RollLock(kind, 80, before);
                Assert.AreEqual(Treasure.Contains(kind) ? old : 0, rk.RollLock(kind, 80, after), "kind " + kind + " seed " + seed);
            }
        }
    }

    [TestMethod]
    public void TheLockableKindsAreKeptWithTheAcceptedMissionAndABlockWithoutThemLocksEveryKind()
    {
        DungeonChestBlock chests = RkChests("rkSolo", openHidden: 0);
        // The resolved chest block is stored with the accepted mission (QuestDungeonParameters.Dungeon) and rebuilt from it.
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        DungeonChestBlock stored = JsonSerializer.Deserialize<DungeonChestBlock>(JsonSerializer.Serialize(chests, options), options)!;
        CollectionAssert.AreEquivalent(Treasure, stored.LockableTemplates);
        Assert.IsFalse(stored.CanLock(213433));
        Assert.IsTrue(stored.CanLock(162448));

        // A block without the setting (Mothership, crypts, a mission stored before it existed) can lock every kind.
        var plain = new DungeonChestBlock { LockedChancePercent = 100 };
        Assert.IsTrue(plain.CanLock(213433));
        Assert.AreEqual(1, plain.RollLock(213433, 0, new Random(1)), "a lock is at least difficulty 1");

        // A Quests.json dungeon block over the preset keeps the preset's kinds unless it names its own.
        Assert.AreSame(chests.LockableTemplates, new DungeonChestBlock().Over(chests).LockableTemplates);
        Assert.IsNotNull(new DungeonChestBlock { Enabled = true, RoomDensity = 1, CountVariation = 0, LockedChancePercent = 0,
            ExcludedRooms = [], LockableTemplates = [162447, 0] }.Problem(), "a template id of 0 is refused");
    }

    /// <summary>The RK mission's chest block as an accepted mission resolves it, with the OpenHidden slider at <paramref name="openHidden"/>.</summary>
    static DungeonChestBlock RkChests(string mission, int openHidden)
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !File.Exists(Path.Combine(root, "Missions", "Missions.json")))
        {
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (Missions.json, Dungeons).");
            throw new InvalidOperationException();
        }
        var data = new GameDataStore(new Logger(), null, root);
        DungeonPresets presets = DungeonPresets.Load(data, new Logger());
        // The RK definitions only, as MissionDefinitions.Load reads them: the dev dataset's other missions (nascenceHive,
        // nascenceTrial) name NPC hashes it has no template for, which fails the whole catalog's load.
        var missions = JsonSerializer.Deserialize<Dictionary<string, MissionDefinition>>(
            File.ReadAllText(GameDataPaths.ResolveFile(data.RootPath, MissionDefinitions.RelativePath)), DungeonRequest.JsonOptions)!;
        MissionDefinition definition = missions.GetValueOrDefault(mission)
            ?? throw new AssertFailedException("Missions.json has no " + mission + " mission.");
        Assert.IsNull(definition.Problem(), mission);
        ResolvedDungeon dungeon = presets.Resolve(definition.Dungeon, 100, out string? problem)
            ?? throw new AssertFailedException(mission + " does not resolve: " + problem);
        definition.ApplySliders(dungeon, new MissionSliderSettings { OpenHidden = openHidden });
        return dungeon.Chests;
    }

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
