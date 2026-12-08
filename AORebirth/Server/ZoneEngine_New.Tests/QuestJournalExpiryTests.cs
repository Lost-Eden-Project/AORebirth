namespace ZoneEngine_New.Tests;

using System;
using System.Linq;

using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Quests;

/// <summary>
/// Bug #870: the Full Perk Points Reset Service cooldown (BVLG, ReturnToQuestGiver, ExpiresAfterHours 48, no waypoint)
/// showed in the journal with no time left, so players read it as never running out. The expiry travels only inside a
/// journal action, and a quest with neither a journal layout nor a waypoint went out with none. Driven with the real
/// Quests.json BVLG the perk reset provider gives, sent to the journal the way accepting it does.
/// </summary>
[TestClass]
public sealed class QuestJournalExpiryTests
{
    [TestMethod]
    public void TheFullPerkResetCooldownShowsTheTimeItHasLeft()
    {
        var catalog = new QuestCatalog(new GameDataStore(new Logger()), new Logger());
        if (!catalog.TryGet("BVLG", out QuestTemplate template))
            Assert.Inconclusive("The runtime Quests.json lacks BVLG.");
        Assert.IsNull(template.Waypoint is { Playfield: > 0 } ? template.Waypoint : null, "BVLG names no waypoint");

        (Player player, RecordingZoneSession session) = MakePlayer();
        DateTime now = DateTime.UtcNow;
        var quest = new PlayerQuest
        {
            QuestId = "BVLG",
            Source = QuestSource.Template,
            Template = template,
            AssignedAtUtc = now,
            // As QuestService gives a template quest and restores it on login.
            ExpiresAtUtc = template.ExpiresAt(now)
        };
        Assert.AreEqual(48, template.ExpiresAfterHours, "BVLG lasts 48 hours");

        QuestJournal.Send(player, quest, announce: true);

        QuestFullUpdateMessage update = session.Sent.OfType<QuestFullUpdateMessage>().Single();
        var entry = update.Quests.Single();
        Assert.AreEqual(1, entry.Actions.Count(), "an expiring quest carries an action for its expiry");
        long left = entry.Actions.First().ExpiryTime - GameClock.UnixSeconds(now);
        Assert.IsTrue(left > 47 * 3600 && left <= 48 * 3600 + 1, "48 hours left on the client's clock, got " + left + " s");
    }

    [TestMethod]
    public void ATemplateQuestThatNeverExpiresStillSendsNoAction()
    {
        var template = new QuestTemplate { Hash = "TSTQ", Name = "Never ends", Action = "ReturnToQuestGiver" };
        (Player player, RecordingZoneSession session) = MakePlayer();
        var quest = new PlayerQuest
        {
            QuestId = "TSTQ",
            Source = QuestSource.Template,
            Template = template,
            AssignedAtUtc = DateTime.UtcNow
        };

        QuestJournal.Send(player, quest, announce: true);

        Assert.AreEqual(0, session.Sent.OfType<QuestFullUpdateMessage>().Single().Quests.Single().Actions.Count());
    }

    static (Player, RecordingZoneSession) MakePlayer()
    {
        Player player = TestWorld.CreatePlayer(1);
        var session = new RecordingZoneSession { State = SessionState.InPlay };
        session.BindPlayer(player);
        player.Session = session;
        return (player, session);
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
