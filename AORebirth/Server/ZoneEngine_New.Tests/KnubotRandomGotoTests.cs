namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Knubot;
using ZoneEngine_New.Core.Quests;

/// <summary>
/// Team request 106: Scouting Panorama gives the Scheol altitude plates in an order that varies from player to player.
/// A line's <c>{goto A B}</c> picks one of its lines at random on the server, so one reply gives either the west-first
/// step (KJY8) or the east-first one (OAX2). Runs against the runtime GameData (AO_REBIRTH_GAMEDATA_PATH) for the quests.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class KnubotRandomGotoTests
{
    const string West = "KJY8";
    const string East = "OAX2";
    const string Ask = "No, but tell me more.";

    static string Script(string pick = "{goto west east}") => """
        {
          "Npcs": [ "UIRC" ],
          "Openers": [ { "Say": "hello" } ],
          "Replies": {
            "tell": { "Text": "No, but tell me more.", "If": [ "!HasAnyQuest KJY8,OAX2" ], "Goto": "pick" }
          },
          "Lines": {
            "hello": { "Text": "The Yuttos watched from these heights.", "Replies": [ "tell" ] },
            "pick": { "Text": "Let me see where you should start. PICK" },
            "west": { "Text": "Start at the west plate. {givequest KJY8}" },
            "east": { "Text": "Start at the east plate. {givequest OAX2}" }
          }
        }
        """.Replace("PICK", pick, StringComparison.Ordinal);

    [TestMethod]
    public void EachPickGivesItsOwnStepAndOnlyThatOne()
    {
        foreach ((int index, string given, string other) in new[] { (0, West, East), (1, East, West) })
        {
            var counts = new List<int>();
            using var folder = new Folder(Script());
            using var rig = new KnubotDungeonQuestGateTests.Rig(dungeons: false, knubotRoot: folder.Path, pick: count =>
            {
                counts.Add(count);
                return index;
            });
            RequireQuests(rig);

            Talk(rig);

            CollectionAssert.AreEqual(new[] { 2 }, counts, "One pick between the two lines.");
            QuestLog log = rig.Quests.GetLog(rig.Player);
            Assert.IsTrue(log.TryFind(given, out PlayerQuest? quest) && quest.IsActive, given + " was not given. " + rig.Log.Problems);
            Assert.IsFalse(log.TryFind(other, out _), other + " must not be given as well.");
            Assert.AreEqual(string.Empty, rig.Log.Problems);
            Assert.IsTrue(rig.Log.Information.Any(line => line.Contains("picked '" + (index == 0 ? "west" : "east") + "'", StringComparison.Ordinal)));

            // Talking again offers no second pick: the reply is gone once either step is held.
            int sent = rig.Session.Sent.Count;
            rig.OnTick(() => Assert.IsTrue(rig.Knubot.TryOpen(rig.Session, rig.Npc.Identity)));
            rig.Settle();
            Assert.IsFalse(rig.Session.Sent.Skip(sent).OfType<KnuBotAnswerListMessage>()
                .Any(list => list.DialogOptions.Any(option => option.Text == Ask)), "The task-giving reply is offered again.");
            Assert.IsTrue(rig.Session.Sent.Skip(sent).OfType<KnuBotCloseChatWindowMessage>().Any(), "The chat closes with nothing to offer.");
            Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        }
    }

    /// <summary>With the engine's own random picker, both orders come up and each talk gives exactly one step.</summary>
    [TestMethod]
    public void TheRandomPickerGivesBothOrders()
    {
        using var folder = new Folder(Script());
        using var rig = new KnubotDungeonQuestGateTests.Rig(dungeons: false, knubotRoot: folder.Path);
        RequireQuests(rig);

        int west = 0, east = 0;
        for (int i = 0; i < 60; i++)
        {
            rig.Player.QuestLog = new QuestLog();
            Talk(rig);
            QuestLog log = rig.Quests.GetLog(rig.Player);
            bool w = log.TryFind(West, out _), e = log.TryFind(East, out _);
            Assert.IsTrue(w != e, "talk " + i + " gave west=" + w + " east=" + e + ". " + rig.Log.Problems);
            if (w)
                west++;
            else
                east++;
        }

        Assert.IsTrue(west > 0 && east > 0, "west " + west + ", east " + east);
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    [TestMethod]
    public void GotoChoicesAreCheckedWhenTheScriptLoads()
    {
        using var folder = new Folder(Script());
        using var rig = new KnubotDungeonQuestGateTests.Rig(dungeons: false, knubotRoot: folder.Path);
        RequireQuests(rig);

        Assert.AreEqual(0, rig.Scripts.Check("check", Script("{goto west}")).Count, "A single goto still loads.");
        Assert.AreEqual(0, rig.Scripts.Check("check", Script("{goto west west east}")).Count, "A weighted pick loads.");
        StringAssert.Contains(string.Join("; ", rig.Scripts.Check("check", Script("{goto west north}"))), "unknown line 'north'");
        Assert.AreNotEqual(0, rig.Scripts.Check("check", Script("{goto}")).Count);
        Assert.AreNotEqual(0, rig.Scripts.Check("check", Script("{goto west} {goto east}")).Count);
        Assert.AreNotEqual(0, rig.Scripts.Check("check",
            Script("{goto " + string.Join(' ', Enumerable.Repeat("west", KnubotParser.MaxGotoChoices + 1)) + "}")).Count);
    }

    /// <summary>Opens the chat, picks the task-giving reply as a client answers, and lets the given step settle.</summary>
    static void Talk(KnubotDungeonQuestGateTests.Rig rig)
    {
        rig.OnTick(() => Assert.IsTrue(rig.Knubot.TryOpen(rig.Session, rig.Npc.Identity)));
        rig.Settle();
        int ask = rig.Option(Ask);
        rig.Inbound(() => Assert.IsTrue(rig.Knubot.TryAnswer(rig.Session, rig.Npc.Identity, ask)));
        rig.Drain();
        rig.Settle();
    }

    static void RequireQuests(KnubotDungeonQuestGateTests.Rig rig)
    {
        if (!rig.Catalog.TryGet(West, out _) || !rig.Catalog.TryGet(East, out _))
            Assert.Inconclusive("The runtime GameData has no " + West + "/" + East + ".");
        Assert.IsTrue(rig.Scripts.LoadedScripts().ContainsKey("Panorama"), "The test script did not load: " + rig.Log.Problems);
    }

    sealed class Folder : IDisposable
    {
        internal readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aorebirth-knubot-goto-" + Guid.NewGuid().ToString("N"));

        internal Folder(string script)
        {
            Directory.CreateDirectory(Path);
            File.WriteAllText(System.IO.Path.Combine(Path, "Panorama.json"), script);
        }

        public void Dispose() => Directory.Delete(Path, true);
    }
}
