namespace ZoneEngine_New.Tests;

using System;
using System.IO;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Knubot;
using ZoneEngine_New.Core.Quests;

/// <summary>
/// Bug #928: the Penumbra garden key quests pay the real Penumbra Mission Reward 295122, which gave nothing from level 200.
/// A quest that pays it is completed through the engine, and completed again.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuestRewardShadowKnowledgeTests
{
    const string Hash = "T928";
    const int PenumbraMissionReward = 295122;

    static RealDataZone? _real;
    static string? _overrideRoot;
    static string? _previousOverride;

    [ClassInitialize]
    public static void WriteTheRewardTable(TestContext context)
    {
        _overrideRoot = Path.Combine(Path.GetTempPath(), "aorebirth-quest-sk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_overrideRoot);
        File.WriteAllText(Path.Combine(_overrideRoot, QuestRewardTable.FileName),
            "{\"" + Hash + "\":{\"Entries\":[{\"Items\":[{\"Id\":" + PenumbraMissionReward + ",\"Ql\":1}]}]}}");
        _previousOverride = Environment.GetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName);
        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, _overrideRoot);
        _real = new RealDataZone(127);
    }

    [ClassCleanup]
    public static void RemoveTheRewardTable()
    {
        _real?.Dispose();
        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, _previousOverride);
        if (_overrideRoot != null)
            Directory.Delete(_overrideRoot, recursive: true);
    }

    [DataTestMethod]
    [DataRow(200, true, 22_018)]
    [DataRow(210, true, 22_018)]
    [DataRow(220, true, 0)]
    [DataRow(200, false, 0, DisplayName = "a quest without a mission bit can be repeated, so it pays none")]
    public void ThePenumbraRewardPaysItsShadowKnowledgeOnce(int level, bool missionBit, int expected)
    {
        RealDataZone real = _real!;
        using var rig = new KnubotDungeonQuestGateTests.Rig(completion: true, dungeons: false, builder: real.Items, services: services => services
            .AddSingleton<IGameData>(real.Data).AddSingleton(new GameplaySettings())
            .AddSingleton<IInventoryRepository>(new StubInventoryRepository()).AddSingleton(real.Items));
        Assert.IsTrue(real.Data.TryGetXpLevel(level, out XpLevelEntry entry));
        int start = Character.LevelBounds(real.Data, entry).Last;
        rig.Player.Stats.Set(CharacterStat.Level, level);
        rig.Player.Stats.Set(CharacterStat.SK, start, StatDetail.Base);
        rig.Player.Stats.Set(CharacterStat.XPModifier, 0);
        rig.AddTemplate(new QuestTemplate
        {
            Hash = Hash, Name = "Phase 2", Action = "ReturnToQuestGiver", MissionBit = missionBit ? 600 : null,
            Reward = new QuestReward { Hash = Hash }
        });

        // Given, completed, delivered again, then given and completed a second time.
        for (int turn = 0; turn < 3; turn++)
        {
            if (turn != 1)
                rig.OnTick(() => Assert.IsTrue(rig.Quests.TryAssignTemplate(rig.Player, Hash, out string given), given));
            bool completed = false;
            rig.OnTick(() => completed = rig.Quests.TryComplete(rig.Player, Hash, out _));
            Assert.AreEqual(turn != 1, completed, "turn " + turn);
            rig.Flush();
            rig.Drain();
            Assert.AreEqual(start + expected, rig.Player.Stats.GetOrZero(CharacterStat.SK, StatDetail.Base), "turn " + turn);
        }

        Assert.AreEqual(0, rig.Player.Inventory.Inventory.Content.Count, "the reward item is used, not handed over");
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }
}
