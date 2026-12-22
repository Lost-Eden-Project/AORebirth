namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Knubot;
using ZoneEngine_New.Core.NpcScripts;
using ZoneEngine_New.Core.Quests;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// A chat that reads its NPC's script (<c>NpcVar</c>) and says why it ended (team request #157), that gives into overflow
/// when the inventory is full without losing or doubling anything (#188), and quests timed in minutes (#199). Runs against
/// the runtime GameData (AO_REBIRTH_GAMEDATA_PATH) for the item hash the chat gives.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class KnubotEncounterRequestTests
{
    const string Script = """
        {
          "Npcs": [ "UIRC" ],
          "Openers": [ { "Say": "hello" } ],
          "Replies": {
            "start": { "Text": "Start the fight.", "If": [ "NpcVar 2 = 0" ], "Goto": "ok" },
            "late": { "Text": "Is it over?", "If": [ "NpcVar 2 >= 3" ], "Goto": "ok" },
            "give": { "Text": "Give me two.", "Goto": "give" }
          },
          "Lines": {
            "hello": { "Text": "Yes?", "Replies": [ "start", "late", "give" ] },
            "ok": { "Text": "Very well." },
            "give": { "Text": "Here. {spawn ITEM 1 2}", "Fail": "full" },
            "full": { "Text": "You have no room." }
          }
        }
        """;

    static KnubotDungeonQuestGateTests.Rig Rig(Folder folder)
    {
        var rig = new KnubotDungeonQuestGateTests.Rig(dungeons: false, knubotRoot: folder.Path);
        Assert.IsTrue(rig.Scripts.LoadedScripts().ContainsKey("Encounter"), "The test script did not load: " + rig.Log.Problems);
        return rig;
    }

    static string[] Open(KnubotDungeonQuestGateTests.Rig rig)
    {
        rig.OnTick(() => Assert.IsTrue(rig.Knubot.TryOpen(rig.Session, rig.Npc.Identity)));
        rig.Settle();
        return rig.Session.Sent.OfType<KnuBotAnswerListMessage>().Last().DialogOptions.Select(option => option.Text).ToArray();
    }

    static void Answer(KnubotDungeonQuestGateTests.Rig rig, string text)
    {
        int option = rig.Option(text);
        rig.Inbound(() => Assert.IsTrue(rig.Knubot.TryAnswer(rig.Session, rig.Npc.Identity, option)));
        rig.Drain();
        rig.Settle();
    }

    // ---- #157 ---------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void AReplyFollowsTheVariableOfTheNpcsOwnScript()
    {
        using var folder = new Folder(Script);
        using var rig = Rig(folder);
        string[] offered = Open(rig);
        Assert.IsTrue(offered.Contains("Start the fight.") && !offered.Contains("Is it over?"),
            "no script: every variable is 0. " + string.Join(" | ", offered));

        var program = (NpcScriptRunner)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(NpcScriptRunner));
        typeof(NpcScriptRunner).GetField("_vars", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(program, new[] { 0, 0, 3 });
        rig.Npc.AttachScript(program);

        Answer(rig, "Goodbye");
        offered = Open(rig);
        Assert.IsTrue(offered.Contains("Is it over?") && !offered.Contains("Start the fight."), string.Join(" | ", offered));
    }

    [TestMethod]
    public void NpcVarIsCheckedWhenTheScriptLoads()
    {
        using var folder = new Folder(Script);
        using var rig = Rig(folder);
        IReadOnlyList<string> Check(string condition)
            => rig.Scripts.Check("check", folder.Text.Replace("NpcVar 2 = 0", condition, StringComparison.Ordinal));

        foreach (string good in new[] { "NpcVar 0 = 1", "NpcVar 7 != -2", "!NpcVar 1 <= 4", "NpcVar 1 < 4", "NpcVar 1 > 4" })
            Assert.AreEqual(0, Check(good).Count, good + ": " + string.Join("; ", Check(good)));
        foreach (string bad in new[] { "NpcVar 8 = 1", "NpcVar -1 = 1", "NpcVar 1 == 1", "NpcVar 1 =", "NpcVar x = 1", "NpcVar 1 = y" })
            StringAssert.Contains(string.Join("; ", Check(bad)), "NpcVar N op VALUE", bad);
    }

    [TestMethod]
    public void AChatThatEndsByItselfSaysWhy()
    {
        using var folder = new Folder(Script);
        using var rig = Rig(folder);
        string Closing() => rig.Session.Sent.OfType<KnuBotCloseChatWindowMessage>().Last().Text;

        Open(rig);
        Vector3 beside = rig.Player.Position;
        rig.Player.Position = new Vector3(beside.x + 200, beside.y, beside.z);
        rig.Settle();
        Assert.AreEqual("You are too far away from Unicorn Recruiter to continue this conversation.", Closing());

        rig.Player.Position = beside;
        Open(rig);
        rig.Npc.Stats.Set(CharacterStat.MaxHealth, 100);
        rig.Npc.Playfield = null;
        rig.Settle();
        Assert.AreEqual("Unicorn Recruiter is no longer available for conversation.", Closing());
    }

    // ---- #188 ---------------------------------------------------------------------------------------------------------

    static int Carried(KnubotDungeonQuestGateTests.Rig rig)
        => rig.Player.Inventory.Inventory.Content.Count + rig.Player.Inventory.Overflow.Content.Count;

    static void Fill(KnubotDungeonQuestGateTests.Rig rig, int overflow)
    {
        TestWorld.FillInventory(rig.Player);
        for (int i = 0; i < overflow; i++)
            Assert.IsTrue(rig.Player.Inventory.TryPlace(TestWorld.CreateItem(lowId: 9000 + i, highId: 9000 + i, instanceId: 9000 + i), out _, out _));
    }

    [TestMethod]
    public void AFullInventoryTakesWhatTheChatGivesInOverflowOnce()
    {
        using var folder = new Folder(Script);
        using var rig = Rig(folder);
        Fill(rig, overflow: 0);
        int before = Carried(rig);

        Open(rig);
        Answer(rig, "Give me two.");

        Assert.AreEqual(before + 2, Carried(rig), "two items, no more and no fewer. " + rig.Log.Problems);
        Assert.AreEqual(2, rig.Player.Inventory.Overflow.Content.Count, "both are in overflow");
        Assert.AreEqual(2, rig.Player.Inventory.Overflow.Content.Values.Select(item => item.InstanceId).Distinct().Count());
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
    }

    [TestMethod]
    public void AChatNeverPushesAnItemOutOfAFullOverflow()
    {
        using var folder = new Folder(Script);
        using var rig = Rig(folder);
        int capacity = OverflowGrants.Capacity(rig.Player);
        Fill(rig, overflow: capacity - 1);
        int[] held = rig.Player.Inventory.Overflow.Content.Values.Select(item => item.InstanceId).ToArray();

        Open(rig);
        Answer(rig, "Give me two.");

        CollectionAssert.AreEquivalent(held, rig.Player.Inventory.Overflow.Content.Values.Select(item => item.InstanceId).ToArray(),
            "room for one of two: nothing is given and nothing already held is lost");
        Assert.IsTrue(rig.Log.Information.Concat([rig.Log.Problems]).Any(line => line.Contains("needs room for 2 items, has 1", StringComparison.Ordinal)),
            "the refusal says why");
    }

    /// <summary>A quest's reward goes to overflow uncounted, so a line that also hands in a quest may not count on overflow.</summary>
    [TestMethod]
    public void ALineThatAlsoPaysAQuestDoesNotCountOnOverflow()
    {
        using var folder = new Folder(Script);
        using var rig = Rig(folder);
        Fill(rig, overflow: 0);
        KnubotEffect give = new KnubotSpawnItem("ITEM", 1, 1);

        Assert.AreEqual(OverflowGrants.Capacity(rig.Player), KnubotEffect.RoomFor([give], rig.Player));
        foreach (KnubotEffect other in new KnubotEffect[] { new KnubotCompleteQuest("IVRH"), new KnubotAcceptQuest("IVRH"), new KnubotUseItem(1) })
            Assert.AreEqual(0, KnubotEffect.RoomFor([other, give], rig.Player), other.ToString());
    }

    // ---- #199 ---------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void AQuestTimedInMinutesExpiresThenAndMinutesWinOverHours()
    {
        var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        Assert.AreEqual(now.AddMinutes(20), new QuestTemplate { ExpiresAfterMinutes = 20 }.ExpiresAt(now));
        Assert.AreEqual(now.AddMinutes(20), new QuestTemplate { ExpiresAfterMinutes = 20, ExpiresAfterHours = 48 }.ExpiresAt(now));
        Assert.AreEqual(now.AddHours(48), new QuestTemplate { ExpiresAfterHours = 48 }.ExpiresAt(now));
        Assert.AreEqual(now.AddHours(48), new QuestTemplate { ExpiresAfterMinutes = 0, ExpiresAfterHours = 48 }.ExpiresAt(now));
        Assert.IsNull(new QuestTemplate().ExpiresAt(now));
    }

    [TestMethod]
    public void AQuestGivenInTheGameCarriesItsMinutes()
    {
        using var rig = new KnubotDungeonQuestGateTests.Rig(dungeons: false);
        rig.AddTemplate(new QuestTemplate { Hash = "MINS", Name = "Hurry", Action = QuestTemplate.KillOneAction, ExpiresAfterMinutes = 20 });
        rig.OnTick(() => Assert.IsTrue(rig.Quests.TryAssignTemplate(rig.Player, "MINS", out string said), said));

        Assert.IsTrue(rig.Quests.GetLog(rig.Player).TryFind("MINS", out PlayerQuest? quest));
        Assert.AreEqual(20, (quest!.ExpiresAtUtc!.Value - DateTime.UtcNow).TotalMinutes, 0.5);
    }

    sealed class Folder : IDisposable
    {
        internal readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aorebirth-knubot-encounter-" + Guid.NewGuid().ToString("N"));

        internal readonly string Text;

        internal Folder(string script)
        {
            Text = script.Replace("ITEM", "PRRS", StringComparison.Ordinal);
            Directory.CreateDirectory(Path);
            File.WriteAllText(System.IO.Path.Combine(Path, "Encounter.json"), Text);
        }

        public void Dispose() => Directory.Delete(Path, true);
    }
}
