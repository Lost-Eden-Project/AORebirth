namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.NpcScripts;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #1128, with the real nanos: Captain Rik-Rak's Paralysis Field (258966) ends in a 300 s stun (258965) and a Lab
/// Defense Unit (CTUN) around the player (258969). The unit knows who it holds, so its death can let that player out.
/// </summary>
[TestClass]
public sealed class CagedPlayerReleaseTests
{
    const int Field = 258966;
    const int Stun = 258965;

    const string Script = """
        {
          "Id": "Test_Cage",
          "Handlers": [ { "On": "Death", "Do": [ { "RemoveNano": { "Nano": 258965, "Target": "SpawnedOn" } } ] } ]
        }
        """;

    [TestMethod]
    public void TheCagesDeathLetsItsPlayerOut()
    {
        using var zone = new RealDataZone(1941);
        Player player = zone.Player(50);
        player.Stats.Set(CharacterStat.MaxNCU, 2000);
        NpcCharacter captain = zone.Npc("CUHB", 50, new Vector3(3, 0, 0));
        DateTime now = DateTime.UtcNow;

        Assert.IsTrue(NanoRuntime.TryApplyImmediate(captain, player, Field, zone.Items, new StubInventoryRepository(), now));
        NanoRuntime.Tick(player, now.AddSeconds(8));

        Assert.IsTrue(player.TryGetBuff(Stun, out _), "the field ends in the long stun");
        Assert.IsTrue(player.IsStunned);
        NpcCharacter cage = zone.Npcs.Single(npc => npc.SpawnHash == "CTUN");
        Assert.AreEqual(player.Identity, cage.SpawnedOn);

        using JsonDocument document = JsonDocument.Parse(Script);
        var problems = new List<string>();
        NpcScriptProgram? program = new NpcScriptCompiler(zone.Data).CompileProgram("Test_Cage.json", document.RootElement, problems);
        Assert.IsNotNull(program, string.Join("; ", problems));
        var runner = new NpcScriptRunner(program, ScriptArgs.Empty, cage);
        cage.AttachScript(runner);
        cage.Stats.Set(CharacterStat.Health, 0);
        runner.Raise(NpcScriptTrigger.Death);
        runner.Tick(Environment.TickCount64 + 1000);

        Assert.IsFalse(player.TryGetBuff(Stun, out _), "the stun goes with the cage");
        Assert.IsFalse(player.IsStunned, "and the player can fight again");
    }
}
