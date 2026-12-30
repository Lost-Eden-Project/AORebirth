namespace ZoneEngine_New.Tests;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using AORebirth.Core.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.Quests.Dungeons;
using ZoneEngine_New.Core.Teams;

/// <summary>
/// The Inferno garden familiar missions (LiveCapture 2026-12-25 and 2026-12-29): the Essence Hunter sends players after
/// a Familiar of Mordeth, the Soul Devourer after a Familiar of Galahad, at three difficulties, solo or as a team. Runs
/// against the runtime GameData (AO_REBIRTH_GAMEDATA_PATH).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class InfernoFamiliarMissionTests
{
    const string Hard = "greatest challenge", Medium = "pretty confident", Easy = "start off slowly";

    [TestMethod]
    [DataRow("ESHT", false, "FVNC", "NAXV", "X4AB", new[] { 198, 220, 242 })]
    [DataRow("SUDV", false, "67D3", "K1DN", "1G9P", new[] { 198, 220, 242 })]
    [DataRow("ESHT", true, "GCXX", "NK1V", "IEG9", new[] { 220, 242, 250 })]
    [DataRow("SUDV", true, "3765", "XWHP", "O0VS", new[] { 220, 242, 250 })]
    public void EachAnswerGivesItsMissionAtTheCapturedQuality(string npc, bool team, string easy, string medium, string hard, int[] qualities)
    {
        Data();
        var teams = new TeamService();
        using var rig = new KnubotDungeonQuestGateTests.Rig(services: services => services.AddSingleton(teams));
        if (team)
            JoinTeam(teams, rig.Player);
        rig.Npc.SpawnHash = npc;
        rig.Player.Stats.Set(CharacterStat.Level, 220);

        (string Reply, string Hash, int Quality)[] choices = [(Easy, easy, qualities[0]), (Medium, medium, qualities[1]), (Hard, hard, qualities[2])];
        foreach ((string reply, string hash, int quality) in choices)
        {
            rig.Player.QuestLog = new QuestLog();
            rig.Store.Generated = null;
            int before = rig.Store.Assigned;
            Talk(rig, reply);

            Assert.AreEqual(before + 1, rig.Store.Assigned, hash + ": " + rig.Log.Problems);
            Assert.IsTrue(rig.Quests.GetLog(rig.Player).TryFind(hash, out PlayerQuest? quest) && quest.IsActive, "'" + reply + "' gives " + hash);
            Assert.IsTrue(QuestDungeonParameters.TryParse(rig.Store.Generated!.AcgBuildingGeneratorJson, out QuestDungeonParameters given));
            Assert.AreEqual(quality, given.Quality, hash);
            Assert.AreEqual(team ? 5 : 1, given.LayoutPlan!.FloorCount, hash + " floors");
            Assert.AreEqual(rig.Catalog.TryGet(hash, out QuestTemplate template) ? template.Objective!.Npc : null, given.ObjectiveNpc!.NpcHash, hash);
            Assert.AreEqual(quality, given.ObjectiveNpc.Quality, hash + ": the familiar is as high as the mission");

            // Asking again for a mission already held makes no second one, so no second familiar or reward.
            Talk(rig, reply);
            Assert.AreEqual(before + 1, rig.Store.Assigned, hash + " was given twice");
        }

        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
    }

    /// <summary>
    /// The familiar scales with the player but its patterns and credits do not, so a low-level character is offered no
    /// mission: they could kill a trivial familiar over and over and trade the patterns away.
    /// </summary>
    [TestMethod]
    [DataRow("ESHT")]
    [DataRow("SUDV")]
    public void ACharacterBelowLevel150IsOfferedNoMission(string npc)
    {
        Data();
        using var rig = new KnubotDungeonQuestGateTests.Rig();
        rig.Npc.SpawnHash = npc;
        foreach ((int level, bool offered) in new[] { (1, false), (149, false), (150, true) })
        {
            rig.Player.Stats.Set(CharacterStat.Level, level);
            int sent = rig.Session.Sent.Count();
            rig.OnTick(() => Assert.IsTrue(rig.Knubot.TryOpen(rig.Session, rig.Npc.Identity)));
            rig.Settle();
            // With nothing to offer the NPC says its line and sends no reply list at all.
            string[] replies = rig.Session.Sent.Skip(sent).OfType<LostEden.Protocol.Messages.N3Messages.KnuBotAnswerListMessage>()
                .SelectMany(list => list.DialogOptions).Select(reply => reply.Text).ToArray();
            Assert.AreEqual(offered, replies.Any(reply => reply.Contains("I have", StringComparison.Ordinal)), "level " + level + ": " + string.Join(" | ", replies));
        }
        Assert.AreEqual(0, rig.Store.Assigned);
    }

    [TestMethod]
    [DataRow("FAOM", 50, "AO67")]
    [DataRow("FAOO", 75, "AO67")]
    [DataRow("FMOO", 100, "AO67")]
    [DataRow("FMOG", 50, "YQ24")]
    [DataRow("FIOG", 75, "YQ24")]
    [DataRow("FLOG", 100, "YQ24")]
    public void FamiliarHasItsCapturedHealthAndDropsAtMostOnePattern(string hash, int chance, string patterns)
    {
        GameDataStore data = Data();
        foreach ((int level, int health, int speed) in new[] { (198, 65935, 492), (220, 210655, 749), (242, 355375, 1007), (250, 408000, 1100) })
        {
            Assert.IsTrue(data.TryResolveMobTemplate(hash, level, out MobTemplate template), hash + " " + level);
            Assert.AreEqual(level, template.Stats[(int)CharacterStat.Level]);
            Assert.AreEqual(health, template.Stats[(int)CharacterStat.MaxHealth], 2, hash + " health at " + level);
            Assert.AreEqual(speed, template.Stats[(int)CharacterStat.RunSpeed], 2, hash + " speed at " + level);
            MobItemTableEntry row = template.ItemTable!.Single();
            Assert.AreEqual(patterns, row.Hash);
            Assert.AreEqual(1, row.Repeats);
            Assert.AreEqual(chance, row.Chance);
        }

        var drops = new List<HashInstance>();
        data.CollectHashLeafInstances(patterns, drops);
        CollectionAssert.AreEquivalent(patterns == "AO67" ? new[] { 258500, 258508, 258514 } : new[] { 258497, 258505, 258511 },
            drops.SelectMany(drop => drop.TemplateIds).Distinct().ToArray(), "Aban, Bhotaar and Chi");
    }

    /// <summary>The Unredeemed captured at one level each, now part of the Mordeth missions at any mission quality.</summary>
    [TestMethod]
    [DataRow("BMFU", "Buran-Kuir", 195, 38500, 208732)]
    [DataRow("SVJX", "Buran-Kuir", 248, 329037, 208732)]
    [DataRow("PPLF", "Karon-Kuir", 254, 357600, 208753)]
    [DataRow("PKMI", "Evok-Kuir", 252, 348800, 208746)]
    [DataRow("OKMF", "Calath-Len", 234, 252291, 208651)]
    [DataRow("RVOX", "Felen-Cur", 244, 307110, 208544)]
    [DataRow("TCNZ", "Celeth-Cur", 250, 340000, 208551)]
    [DataRow("CLKM", "Celeth-Len", 240, 285182, 208653)]
    public void ACapturedUnredeemedHasItsCapturedStats(string hash, string name, int level, int health, int body)
    {
        GameDataStore data = Data();
        Assert.IsTrue(data.TryResolveMobTemplate(hash, level, out MobTemplate mob), hash);
        Assert.AreEqual(name, mob.Name);
        Assert.AreEqual(level, mob.Stats[(int)CharacterStat.Level]);
        Assert.AreEqual(health, mob.Stats[(int)CharacterStat.MaxHealth], health / 1000.0);
        Assert.AreEqual(body, mob.Stats[(int)CharacterStat.MonsterData]);
        Assert.IsTrue(NpcTemplateValidation.CanSpawn(mob), hash);
        var generator = new DungeonLayoutGenerator(data, new KnubotDungeonQuestGateTests.Logger());
        foreach (string mission in new[] { "familiarMordethSolo", "familiarMordethTeam" })
            CollectionAssert.Contains(generator.Resolve(generator.Mission(mission)!.Dungeon, 242, out _)!.Population.Npcs!, hash);
    }

    /// <summary>Mordeth's familiar hides among the Unredeemed, Galahad's among the Redeemed, never the other way round.</summary>
    [TestMethod]
    [DataRow("familiarMordethSolo", 202, 201)]
    [DataRow("familiarMordethTeam", 202, 201)]
    [DataRow("familiarGalahadSolo", 201, 202)]
    [DataRow("familiarGalahadTeam", 201, 202)]
    public void DungeonGeneratesWithItsOwnSideOnly(string mission, int own, int enemy)
    {
        GameDataStore data = Data();
        var generator = new DungeonLayoutGenerator(data, new KnubotDungeonQuestGateTests.Logger());
        if (!generator.IsAvailable)
            Assert.Inconclusive("The runtime GameData cannot generate mission dungeons.");
        MissionDefinition definition = generator.Mission(mission)!;
        Assert.IsNotNull(definition, mission);

        foreach (int quality in new[] { 50, 198, 250 })
        {
            ResolvedDungeon resolved = generator.Resolve(definition.Dungeon, quality, out string? problem) ?? throw new AssertFailedException(problem);
            int[] families = resolved.Population.Npcs!.Select(hash =>
            {
                Assert.IsTrue(data.TryResolveMobTemplate(hash, quality, out MobTemplate mob), hash);
                return mob.Stats[(int)CharacterStat.NPCFamily];
            }).ToArray();
            Assert.IsTrue(families.Contains(own));
            Assert.IsFalse(families.Contains(enemy));

            for (int seed = 1; seed <= 3; seed++)
            {
                var parameters = new QuestDungeonParameters { Seed = seed, Quality = quality, EntranceInstance = unchecked((int)3221230077) };
                Assert.IsTrue(generator.ConfigureNewDungeon(parameters, resolved, tokenReward: false, playerSide: 0, out problem), problem);
                Assert.IsTrue(generator.TryGenerate(parameters, out DungeonLayout layout), mission + " seed " + seed);
                Assert.AreEqual(mission.EndsWith("Team", StringComparison.Ordinal) ? 5 : 1,
                    layout.Generator.Rooms.Select(room => (int)room.Floor).Distinct().Count(), mission + " floors");
                // Captured: 16-17 rooms alone. A team's floors were 3-12; the generator builds no floor that small in this style.
                bool team = mission.EndsWith("Team", StringComparison.Ordinal);
                int perFloor = team ? (layout.Generator.Rooms.Count - 1) / 4 : layout.Generator.Rooms.Count;
                Assert.IsTrue(team ? perFloor is >= 13 and <= 16 : perFloor is >= 14 and <= 18,
                    mission + " ql " + quality + " seed " + seed + ": " + perFloor + " rooms a floor");
            }
        }
    }

    [TestMethod]
    public void ExperienceRisesWithDifficultyAndNeverFallsWithLevel()
    {
        var catalog = new QuestCatalog(Data(), new KnubotDungeonQuestGateTests.Logger());
        foreach (string[] tiers in new[] { new[] { "FVNC", "NAXV", "X4AB" }, ["67D3", "K1DN", "1G9P"], ["GCXX", "NK1V", "IEG9"], ["3765", "XWHP", "O0VS"] })
        {
            QuestReward[] rewards = tiers.Select(hash => catalog.TryGet(hash, out QuestTemplate quest) ? quest.Reward! : throw new AssertFailedException(hash)).ToArray();
            for (int level = 1; level <= 220; level++)
            {
                Assert.IsTrue(rewards[0].XpFor(level) <= rewards[1].XpFor(level) && rewards[1].XpFor(level) <= rewards[2].XpFor(level), tiers[0] + " level " + level);
                if (level > 1)
                    Assert.IsTrue(rewards.All(reward => reward.XpFor(level) >= reward.XpFor(level - 1)), tiers[0] + " level " + level);
            }
            Assert.IsTrue(rewards.All(reward => reward.Credits is > 20000 and < 31000), tiers[0] + " credits");
        }
    }

    /// <summary>The runtime GameData; the public distributable has no familiars to test.</summary>
    static GameDataStore Data()
    {
        var data = new GameDataStore(new KnubotDungeonQuestGateTests.Logger(), null, GameDataPaths.ResolveRuntimeRoot());
        if (!data.HasMobTemplate("FAOM"))
            Assert.Inconclusive("This GameData has no Familiar of Mordeth.");
        return data;
    }

    static void Talk(KnubotDungeonQuestGateTests.Rig rig, string challenge)
    {
        rig.OnTick(() => Assert.IsTrue(rig.Knubot.TryOpen(rig.Session, rig.Npc.Identity)));
        rig.Settle();
        for (int step = 0; step < 2; step++)
        {
            rig.OnTick(() => Assert.IsTrue(rig.Knubot.TryAnswer(rig.Session, rig.Npc.Identity, 0)));
            rig.Settle();
        }
        var list = rig.Session.Sent.OfType<LostEden.Protocol.Messages.N3Messages.KnuBotAnswerListMessage>().Last();
        int option = Array.FindIndex(list.DialogOptions, reply => reply.Text.Contains(challenge, StringComparison.Ordinal));
        Assert.IsTrue(option >= 0, challenge + " in " + string.Join(" | ", list.DialogOptions.Select(reply => reply.Text)));
        rig.Inbound(() => Assert.IsTrue(rig.Knubot.TryAnswer(rig.Session, rig.Npc.Identity, option)));
        rig.Drain();
        rig.Settle();
    }

    /// <summary>Puts the player in a team of their own on <paramref name="teams"/>, as after their teammate logged out.</summary>
    static void JoinTeam(TeamService teams, Player player)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        FieldInfo membership = typeof(TeamService).GetField("_membership", Any)!;
        object team = Activator.CreateInstance(membership.FieldType.GetGenericArguments()[1], 1, player.Identity.Instance)!;
        ((IDictionary)membership.GetValue(teams)!).Add(player.Identity.Instance, team);
        ((IDictionary)typeof(TeamService).GetField("_players", Any)!.GetValue(teams)!).Add(player.Identity.Instance, player);
        Assert.IsTrue(teams.TryGetTeamId(player, out _, out _));
    }
}
