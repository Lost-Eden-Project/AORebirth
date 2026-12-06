namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Cities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.NpcScripts;

/// <summary>
/// City raid levels (retail, Chuckk 2026-12-02): every wave sends one trash alien per player at that player's level, a
/// hair above (220 and 160 players get 221 and 161); the hacker is the highest level plus or minus up to 10% (two 220s
/// got 232, a 161 got 171, a 220 got 201); the General is the average level plus every player's title level (a 220 solo
/// at TL7 gets 227). Live before this, Lost Eden 2026-11-30 pf 550: a level ~89 player raiding with a level ~150 player
/// got both of a wave's support aliens at ~150, and a six-player team got four trash a wave that cycled over the team.
/// </summary>
[TestClass]
public sealed class CityRaidMemberLevelTests
{
    // Six players, ordered by character id: (level, title level).
    static readonly (int Id, int Level, int Title)[] Six =
    {
        (11, 220, 7), (12, 207, 7), (13, 186, 5), (14, 152, 5), (15, 98, 3), (16, 45, 2)
    };

    static readonly SpawnNpcSpec Trash = new(false, 0, 4, 2400, 120, 0, false, PerMember: 1, LevelFromGroup: true,
        LevelPerMember: true, LevelOffsetPercent: 0.5, LevelMin: 1, LevelMax: 300, Hashes: new[] { "SCOUT", "GUARD" });

    static readonly SpawnNpcSpec Hacker = new(false, 1, 4, 2400, 120, 0, false, LevelFromGroup: true,
        LevelSpreadPercent: 10, LevelMin: 1, LevelMax: 300);

    static readonly SpawnNpcSpec General = new(false, 1, 0, 2400, 120, 0, false, LevelFromGroup: true, LevelAverage: true,
        LevelAddTitleLevels: true, LevelFloorPercentOfHighest: 75, LevelMin: 1, LevelMax: 300);

    static RaidGroupLevels Group(params (int Level, int Title)[] members)
        => new(members.Length, members.Length == 0 ? 0 : members.Max(m => m.Level), members.Sum(m => m.Level), members.Sum(m => m.Title));

    static RaidGroupLevels Group((int Id, int Level, int Title)[] members)
        => Group(members.Select(m => (m.Level, m.Title)).ToArray());

    static List<(int Id, int Level)> Levels((int Id, int Level, int Title)[] members)
        => members.Select(m => (m.Id, m.Level)).ToList();

    [TestMethod]
    public void TrashIsEachPlayersLevelAHairAbove()
    {
        int TrashFor(int level) => NpcScriptRunner.GroupSpawnLevel(Trash, Group((level, 1)), level, 0);

        Assert.AreEqual(5, TrashFor(5), "a level 5 gets a level 5 raid, not 6");
        Assert.AreEqual(60, TrashFor(60));
        Assert.AreEqual(161, TrashFor(160), "Chuckk: a 160 gets 161");
        Assert.AreEqual(221, TrashFor(220), "Chuckk: a 220 gets 221");
        Assert.AreEqual(300, TrashFor(300), "the cap holds");
        Assert.AreEqual(1, NpcScriptRunner.GroupSpawnLevel(Trash, default, null, 0), "nobody: Min");
    }

    [TestMethod]
    public void EveryWaveGivesEveryPlayerOneTrashAtTheirOwnLevel()
    {
        RaidGroupLevels group = Group(Six);
        List<(int Id, int Level)> members = Levels(Six);

        // Wave after wave: the same six, one each, never a cycle over waves.
        for (int wave = 0; wave < 3; wave++)
        {
            int count = NpcScriptRunner.SpawnCount(Trash, group.Members);
            Assert.AreEqual(6, count, "six players, six trash");
            int[] levels = Enumerable.Range(0, count)
                .Select(i => NpcScriptRunner.PlanSpawn(Trash, "SCOUT", i, group, members, wave + i, 0).Level!.Value)
                .ToArray();
            CollectionAssert.AreEqual(new[] { 221, 208, 187, 153, 98, 45 }, levels, "wave " + wave);
        }

        // One dies before the next wave: five trash, each of the five once.
        var five = Six.Where(m => m.Id != 13).ToArray();
        RaidGroupLevels fewer = Group(five);
        int fewerCount = NpcScriptRunner.SpawnCount(Trash, fewer.Members);
        Assert.AreEqual(5, fewerCount);
        CollectionAssert.AreEqual(new[] { 221, 208, 153, 98, 45 },
            Enumerable.Range(0, fewerCount).Select(i => NpcScriptRunner.PlanSpawn(Trash, "SCOUT", i, fewer, Levels(five), 0, 0).Level!.Value).ToArray());

        // Nobody near: no trash at all.
        Assert.AreEqual(0, NpcScriptRunner.SpawnCount(Trash, 0));
    }

    [TestMethod]
    public void EachTrashTakesItsAlienTypeFromTheWavesList()
    {
        RaidGroupLevels group = Group((220, 7));
        var members = new List<(int Id, int Level)> { (1, 220) };

        Assert.AreEqual("SCOUT", NpcScriptRunner.PlanSpawn(Trash, "SCOUT", 0, group, members, 0, 0).Hash);
        Assert.AreEqual("GUARD", NpcScriptRunner.PlanSpawn(Trash, "SCOUT", 0, group, members, 1, 0).Hash);
        Assert.AreEqual("GUARD", NpcScriptRunner.PlanSpawn(Trash, "SCOUT", 0, group, members, 7, 0).Hash, "picks wrap");
        Assert.AreEqual("SCOUT", NpcScriptRunner.PlanSpawn(Trash, "SCOUT", 0, group, members, int.MinValue, 0).Hash, "never throws");
        Assert.AreEqual("ONE", NpcScriptRunner.PlanSpawn(Hacker, "ONE", 0, group, members, 5, 0).Hash, "a single hash stays itself");
    }

    [TestMethod]
    public void TheHackerRollsWithinTenPercentOfTheHighest()
    {
        RaidGroupLevels pair = Group((220, 7), (220, 7));
        var seen = new HashSet<int>();
        for (int i = 0; i <= 1000; i++)
            seen.Add(NpcScriptRunner.GroupSpawnLevel(Hacker, pair, null, i / 1000.0));

        Assert.AreEqual(198, seen.Min(), "220 - 10%");
        Assert.AreEqual(242, seen.Max(), "220 + 10%");
        Assert.AreEqual(242 - 198 + 1, seen.Count, "every level in the range can come up");
        Assert.IsTrue(seen.Contains(232) && seen.Contains(201), "Chuckk's 232 and 201 hackers for 220s");

        RaidGroupLevels solo161 = Group((161, 5));
        Assert.AreEqual(145, NpcScriptRunner.GroupSpawnLevel(Hacker, solo161, null, 0));
        Assert.AreEqual(177, NpcScriptRunner.GroupSpawnLevel(Hacker, solo161, null, 0.999999));
        Assert.IsTrue(Enumerable.Range(0, 101).Any(i => NpcScriptRunner.GroupSpawnLevel(Hacker, solo161, null, i / 100.0) == 171),
            "Chuckk's 171 hacker for a 161");

        Assert.AreEqual(300, NpcScriptRunner.GroupSpawnLevel(Hacker, Group((290, 7)), null, 1), "the cap holds");
        Assert.AreEqual(1, NpcScriptRunner.GroupSpawnLevel(Hacker, default, null, 0.5), "nobody: Min");
    }

    [TestMethod]
    public void TheGeneralIsTheAverageLevelPlusEveryTitleLevel()
    {
        Assert.AreEqual(227, NpcScriptRunner.GroupSpawnLevel(General, Group((220, 7)), null, 0), "Chuckk: 220 solo at TL7");
        Assert.AreEqual(202, NpcScriptRunner.GroupSpawnLevel(General, Group((220, 7), (160, 5)), null, 0), "190 + 7 + 5");
        Assert.AreEqual(180, NpcScriptRunner.GroupSpawnLevel(General, Group(Six), null, 0), "151.3 + 29");
        Assert.AreEqual(262, NpcScriptRunner.GroupSpawnLevel(General, Group(Enumerable.Repeat((220, 7), 6).ToArray()), null, 0));
        Assert.AreEqual(300, NpcScriptRunner.GroupSpawnLevel(General, Group(Enumerable.Repeat((300, 7), 6).ToArray()), null, 0));
        Assert.AreEqual(6, NpcScriptRunner.GroupSpawnLevel(General, Group((5, 1)), null, 0), "a level 5 gets a raid its level");
        Assert.AreEqual(1, NpcScriptRunner.GroupSpawnLevel(General, default, null, 0), "nobody: Min");
    }

    /// <summary>A 220 who brings five level 1 alts must not get a level 50 General: 75% of the highest holds.</summary>
    [TestMethod]
    public void LowLevelAltsCannotDragTheGeneralDown()
    {
        RaidGroupLevels alts = Group((220, 7), (1, 1), (1, 1), (1, 1), (1, 1), (1, 1));
        Assert.AreEqual(165, NpcScriptRunner.GroupSpawnLevel(General, alts, null, 0));
    }

    [TestMethod]
    public void TheNewLevelRulesCompile()
    {
        NpcScriptProgram program = Compile(
            """{ "SpawnNpc": { "Hash": ["A", "B"], "Count": 0, "PerMember": 1, "LevelFromGroup": { "Use": "Member", "OffsetPercent": 0.5, "Min": 1 } } }""",
            """{ "SpawnNpc": { "Hash": "H", "LevelFromGroup": { "Use": "Highest", "SpreadPercent": 10, "Min": 1 } } }""",
            """{ "SpawnNpc": { "Hash": "G", "LevelFromGroup": { "Use": "Average", "AddTitleLevels": true, "FloorPercentOfHighest": 75 } } }""",
            """{ "SpawnNpc": { "Hash": "C", "LevelFromGroup": { "Offset": 8 } } }""");

        Assert.AreEqual(4, program.Spawns.Length);
        SpawnNpcSpec trash = program.Spawns[0], hacker = program.Spawns[1], general = program.Spawns[2], plain = program.Spawns[3];
        Assert.IsTrue(trash.LevelPerMember && trash.Count == 0 && trash.PerMember == 1);
        Assert.AreEqual(0.5, trash.LevelOffsetPercent);
        CollectionAssert.AreEqual(new[] { "A", "B" }, trash.Hashes);
        Assert.AreEqual(10, hacker.LevelSpreadPercent);
        Assert.IsTrue(!hacker.LevelPerMember && !hacker.LevelAverage && hacker.Hashes == null);
        Assert.IsTrue(general.LevelAverage && general.LevelAddTitleLevels);
        Assert.AreEqual(75, general.LevelFloorPercentOfHighest);
        Assert.IsTrue(plain.LevelFromGroup && !plain.LevelPerMember && !plain.LevelAverage, "Highest stays the default");
    }

    [TestMethod]
    public void BadLevelRulesAreScriptProblems()
    {
        string[] bad =
        {
            """{ "SpawnNpc": { "Hash": "A", "LevelFromGroup": { "Use": "Median" } } }""",
            """{ "SpawnNpc": { "Hash": "A", "LevelFromGroup": { "Use": "Member", "AddTitleLevels": true } } }""",
            """{ "SpawnNpc": { "Hash": "A", "LevelFromGroup": { "SpreadPercent": 80 } } }""",
            """{ "SpawnNpc": { "Hash": "A", "Count": 0 } }""",
            """{ "SpawnNpc": { "Hash": ["A"] } }""",
            """{ "SpawnNpc": { "Hash": ["A", "$Npc"] } }""",
        };
        foreach (string op in bad)
        {
            var problems = new List<string>();
            NpcScriptProgram? program = TryCompile(problems, op);
            Assert.IsTrue(program == null || problems.Count > 0, op + " must not compile quietly");
            Assert.IsTrue(problems.Any(p => p.Contains("SpawnNpc", StringComparison.Ordinal)), op + ": " + string.Join("; ", problems));
        }
    }

    /// <summary>The raid director the engines run: each wave's trash is one per player of mixed types; hacker and General as above.</summary>
    [TestMethod]
    public void TheCityRaidDirectorUsesTheRetailLevels()
    {
        NpcScriptProgram program = CompilePrivate("CityRaid_Director.json");

        SpawnNpcSpec[] trash = program.Spawns.Where(s => s.PerMember > 0).ToArray();
        Assert.AreEqual(8, trash.Length, "one trash spawn per wave");
        foreach (SpawnNpcSpec spec in trash)
        {
            Assert.IsTrue(spec.Count == 0 && spec.PerMember == 1, "one per player");
            Assert.IsTrue(spec.LevelPerMember && spec.LevelOffsetPercent == 0.5 && spec.LevelMin == 1, "each player's level +0.5%");
            Assert.IsTrue(spec.Hashes is { Length: >= 2 }, "mixed alien types");
        }

        SpawnNpcSpec[] rest = program.Spawns.Where(s => s.PerMember == 0 && s.LevelFromGroup).ToArray();
        SpawnNpcSpec[] hackers = rest.Where(s => s.LevelSpreadPercent > 0).ToArray();
        SpawnNpcSpec[] generals = rest.Where(s => s.LevelAverage).ToArray();
        Assert.AreEqual(8, hackers.Length, "a hacker a wave");
        Assert.IsTrue(hackers.All(s => !s.LevelPerMember && s.LevelSpreadPercent == 10 && s.LevelOffset == 0 && s.LevelMin == 1));
        Assert.AreEqual(1, generals.Length, "one General");
        Assert.IsTrue(generals[0].LevelAddTitleLevels && generals[0].LevelFloorPercentOfHighest == 75 && generals[0].LevelMin == 1);
        Assert.AreEqual(hackers.Length + generals.Length, rest.Length, "no other group-levelled spawn");
    }

    /// <summary>
    /// Lost Eden 2026-11-30 pf 550: the controller never lost charge, because the hacker only drained (0.2% per 10 s)
    /// once it stood within 12 m of the controller, and the hackers died on the way. The hacker the engines run drains 2.5%
    /// as it lands (once, not again on each reset) and 2.5% every minute it lives, from wherever it is.
    /// </summary>
    [TestMethod]
    public void TheHackerDrainsTwoAndAHalfPercentOnLandingAndEveryMinuteItLives()
    {
        NpcScriptProgram program = CompilePrivate("CityRaid_Hacker.json");

        ScriptHandler spawned = program.Handlers.Single(h => h.Trigger == NpcScriptTrigger.Spawned);
        ScriptOp[] onLanding = program.Ops[spawned.Start..spawned.End];
        int landingDrain = Array.FindIndex(onLanding, o => o.Code == ScriptOpCode.DrainController);
        int firstMove = Array.FindIndex(onLanding, o => o.Code == ScriptOpCode.MoveTo);
        Assert.IsTrue(landingDrain >= 0 && (firstMove < 0 || landingDrain < firstMove), "the landing drain comes before the run");
        Assert.AreEqual(25, onLanding[landingDrain].B, "2.5% on landing");
        Assert.IsTrue(onLanding[landingDrain].A >= 100, "it reaches the controller from the landing");
        Assert.AreEqual(1, onLanding.Count(o => o.Code == ScriptOpCode.DrainController), "one landing drain");
        int guard = Array.FindIndex(onLanding, o => o.Code == ScriptOpCode.If);
        Assert.IsTrue(guard >= 0 && guard < landingDrain, "a reset's restart skips the landing drain");
        Assert.IsTrue(onLanding[guard].D > spawned.Start + landingDrain, "the guard jumps past the drain");

        ScriptHandler timer = program.Handlers.Single(h => h.Trigger == NpcScriptTrigger.Timer);
        Assert.AreEqual(60000, timer.Filter, "every minute");
        ScriptOp minuteDrain = program.Ops[timer.Start..timer.End].Single(o => o.Code == ScriptOpCode.DrainController);
        Assert.AreEqual(25, minuteDrain.B, "2.5% a minute");
        Assert.IsTrue(minuteDrain.A >= 100, "wherever the hacker is");
    }

    static NpcScriptProgram CompilePrivate(string file)
    {
        string? root = Environment.GetEnvironmentVariable("AO_REBIRTH_GAMEDATA_PATH");
        string path = Path.Combine(root ?? string.Empty, "NpcScripts", file);
        if (string.IsNullOrEmpty(root) || !File.Exists(path))
            Assert.Inconclusive(file + " is private GameData; set AO_REBIRTH_GAMEDATA_PATH");

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        var problems = new List<string>();
        NpcScriptProgram? program = new NpcScriptCompiler(AnyTemplateGameData.Create(root!)).CompileProgram(file, document.RootElement, problems);
        Assert.IsNotNull(program, string.Join("; ", problems));
        return program;
    }

    static NpcScriptProgram Compile(params string[] ops)
    {
        var problems = new List<string>();
        NpcScriptProgram? program = TryCompile(problems, ops);
        Assert.IsNotNull(program, string.Join("; ", problems));
        Assert.AreEqual(0, problems.Count, string.Join("; ", problems));
        return program;
    }

    static NpcScriptProgram? TryCompile(List<string> problems, params string[] ops)
    {
        string json = """{ "Id": "Test_RaidLevels", "Handlers": [ { "On": "Spawned", "Do": [ """ + string.Join(", ", ops) + " ] } ] }";
        using JsonDocument document = JsonDocument.Parse(json);
        return new NpcScriptCompiler(AnyTemplateGameData.Create(Path.GetTempPath()))
            .CompileProgram("Test_RaidLevels.json", document.RootElement, problems);
    }

    /// <summary>An <see cref="IGameData"/> that has every template (and anything else a Has* asks about) and a root path.</summary>
    public class AnyTemplateGameData : DispatchProxy
    {
        string _root = string.Empty;

        public static IGameData Create(string root)
        {
            IGameData proxy = Create<IGameData, AnyTemplateGameData>();
            ((AnyTemplateGameData)(object)proxy)._root = root;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_" + nameof(IGameData.RootPath))
                return _root;
            if (targetMethod != null && targetMethod.ReturnType == typeof(bool) && targetMethod.Name.StartsWith("Has", StringComparison.Ordinal))
                return true;
            throw new NotSupportedException("Compiling touched IGameData." + targetMethod?.Name);
        }
    }
}
