namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.NpcScripts;

/// <summary>
/// City raid support aliens match the level of the players they came for (LevelFromGroup <c>"Use": "Member"</c>).
/// Live, Lost Eden 2026-11-30 pf 550: a level ~89 player raiding with a level ~150 player got both of a wave's support
/// aliens at ~150, because every wave spawn took the group's highest level.
/// </summary>
[TestClass]
public sealed class CityRaidMemberLevelTests
{
    // The live pair: character 18 at 89, character 29 at 150 (ordered by id).
    static readonly List<(int Id, int Level)> Pair = new() { (18, 89), (29, 150) };

    [TestMethod]
    public void AWavesTwoSupportAliensGoOneToEachPlayerAtThatPlayersLevel()
    {
        // The director's wave: the scout (Offset -14, Min 50) then the guard (Offset -1, Min 60), turns running on.
        int scout = NpcScriptRunner.MemberSpawnLevel(Pair, 0, -14, 50, 300);
        int guard = NpcScriptRunner.MemberSpawnLevel(Pair, 1, -1, 60, 300);

        Assert.AreEqual(75, scout, "the first support alien is the 89 player's");
        Assert.AreEqual(149, guard, "the second support alien is the 150 player's");
    }

    [TestMethod]
    public void TurnsWrapOverTheGroupAndTheLevelStaysInsideMinMax()
    {
        var group = new List<(int Id, int Level)> { (5, 20), (9, 220), (12, 300) };

        Assert.AreEqual(50, NpcScriptRunner.MemberSpawnLevel(group, 0, -14, 50, 300), "a low player's alien still has the floor");
        Assert.AreEqual(206, NpcScriptRunner.MemberSpawnLevel(group, 1, -14, 50, 300));
        Assert.AreEqual(250, NpcScriptRunner.MemberSpawnLevel(group, 2, 8, 50, 250), "the cap holds");
        Assert.AreEqual(50, NpcScriptRunner.MemberSpawnLevel(group, 3, -14, 50, 300), "turn 3 is the first member again");
        Assert.AreEqual(60, NpcScriptRunner.MemberSpawnLevel(new List<(int Id, int Level)>(), 7, -1, 60, 300), "nobody: Min");
        // The runner's turn counter can wrap past int.MaxValue on a raid that never ends; that must not throw.
        _ = NpcScriptRunner.MemberSpawnLevel(group, int.MinValue, 0, 1, 300);
        _ = NpcScriptRunner.MemberSpawnLevel(group, -1, 0, 1, 300);
    }

    [TestMethod]
    public void MemberCompilesAndHighestStaysTheDefault()
    {
        NpcScriptProgram program = Compile(
            """{ "SpawnNpc": { "Hash": "A", "PerMember": 4, "LevelFromGroup": { "Use": "Member", "Offset": -14, "Min": 50 } } }""",
            """{ "SpawnNpc": { "Hash": "B", "LevelFromGroup": { "Use": "Highest", "Offset": -4, "Min": 68 } } }""",
            """{ "SpawnNpc": { "Hash": "C", "LevelFromGroup": { "Offset": 8 } } }""");

        Assert.AreEqual(3, program.Spawns.Length);
        Assert.IsTrue(program.Spawns[0].LevelFromGroup && program.Spawns[0].LevelPerMember);
        Assert.AreEqual(-14, program.Spawns[0].LevelOffset);
        Assert.AreEqual(50, program.Spawns[0].LevelMin);
        Assert.IsTrue(program.Spawns[1].LevelFromGroup && !program.Spawns[1].LevelPerMember);
        Assert.IsTrue(program.Spawns[2].LevelFromGroup && !program.Spawns[2].LevelPerMember);
    }

    [TestMethod]
    public void AnUnknownUseIsAScriptProblemNotASilentHighest()
    {
        var problems = new List<string>();
        NpcScriptProgram? program = TryCompile(problems,
            """{ "SpawnNpc": { "Hash": "A", "LevelFromGroup": { "Use": "Median" } } }""");

        Assert.IsTrue(program == null || problems.Count > 0, "Use Median must not compile quietly");
        Assert.IsTrue(problems.Any(p => p.Contains("LevelFromGroup", StringComparison.Ordinal)), string.Join("; ", problems));
    }

    /// <summary>The raid director the engines run: every support alien (PerMember) is per member; hacker, Zix, general are not.</summary>
    [TestMethod]
    public void TheCityRaidDirectorsSupportAliensArePerMember()
    {
        string? root = Environment.GetEnvironmentVariable("AO_REBIRTH_GAMEDATA_PATH");
        string path = Path.Combine(root ?? string.Empty, "NpcScripts", "CityRaid_Director.json");
        if (string.IsNullOrEmpty(root) || !File.Exists(path))
            Assert.Inconclusive("CityRaid_Director.json is private GameData; set AO_REBIRTH_GAMEDATA_PATH");

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        var problems = new List<string>();
        NpcScriptProgram? program = new NpcScriptCompiler(AnyTemplateGameData.Create(root!))
            .CompileProgram("CityRaid_Director.json", document.RootElement, problems);
        Assert.IsNotNull(program, string.Join("; ", problems));

        SpawnNpcSpec[] support = program.Spawns.Where(s => s.PerMember > 0).ToArray();
        SpawnNpcSpec[] rest = program.Spawns.Where(s => s.PerMember == 0 && s.LevelFromGroup).ToArray();
        Assert.IsTrue(support.Length > 0, "the director has support alien spawns");
        Assert.IsTrue(support.All(s => s.LevelPerMember), "every support alien spawn takes its member's level");
        Assert.IsTrue(rest.Length > 0 && rest.All(s => !s.LevelPerMember), "hacker, Zix and general keep the group's highest");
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
