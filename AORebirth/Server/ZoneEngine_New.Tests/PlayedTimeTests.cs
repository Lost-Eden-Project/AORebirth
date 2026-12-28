namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Teams;

using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// /played (CharacterAction 0x85): the client prints its own Time and Date lines and leaves "X has played ..." to the
/// server. The time adds up over logouts, zone changes and reconnects, and no second counts twice.
/// </summary>
[TestClass]
public sealed class PlayedTimeTests
{
    // 26 days 5 hours 25 minutes 16 seconds.
    const int Sample = (26 * 86400) + (5 * 3600) + (25 * 60) + 16;

    [TestMethod]
    public void PlayedAnswersWithTheTimeInTheWindowItWasTypedIn()
    {
        (Player player, InspectPrivacyTests.Session session) = Online(81, Sample);

        TypePlayed(player, session, player.Identity, chatWindow: 7);

        FormatFeedbackMessage line = session.Sent.OfType<FormatFeedbackMessage>().Single();
        Assert.AreEqual(7, line.Unknown1);
        Assert.IsTrue(Enumerable.Range(16, 5).Any(second =>
            line.Message == ClientFeedback.FormatText(265992564, "Doley", 26, 5, 25, second)), line.Message);
    }

    [TestMethod]
    public void ANewCharacterHasPlayedNoTime()
    {
        (Player player, InspectPrivacyTests.Session session) = Online(82, stored: null);

        TypePlayed(player, session, player.Identity, chatWindow: 0);

        string message = session.Sent.OfType<FormatFeedbackMessage>().Single().Message;
        Assert.IsTrue(Enumerable.Range(0, 5).Any(second =>
            message == ClientFeedback.FormatText(265992564, "Doley", 0, 0, 0, second)), message);
    }

    [TestMethod]
    public void PlayedForAnotherCharacterAnswersNothing()
    {
        (Player player, InspectPrivacyTests.Session session) = Online(83, Sample);

        TypePlayed(player, session, new Identity { Type = IdentityType.SimpleChar, Instance = 999 }, chatWindow: 0);

        Assert.AreEqual(0, session.Sent.Count);
    }

    [TestMethod]
    public void StoringTheTimeNeitherAddsNorDropsSeconds()
    {
        (Player player, _) = Online(84, 100);
        long start = StartedMs(player);

        for (long at = 0; at <= 600_000; at += 700)
        {
            player.StorePlayedTime(start + at);
            Assert.AreEqual(100 + (int)(at / 1000), player.PlayedSeconds(start + at), "at " + at);
        }

        Assert.AreEqual(100 + 599, Stored(player));
    }

    [TestMethod]
    public void AReconnectToTheSameCharacterDoesNotRestartTheClock()
    {
        (Player player, _) = Online(85, 100);
        BackDate(player, seconds: 50);

        player.EnterOnline(new InspectPrivacyTests.Session());

        Assert.IsTrue(player.PlayedSeconds(Environment.TickCount64) is >= 150 and < 155);
    }

    [TestMethod]
    public void LogoutStoresTheTimeAndTheNextLoginCarriesOn()
    {
        (Player player, _) = Online(86, 100);
        BackDate(player, seconds: 50);
        var storage = new Characters();
        using var snapshots = new CharacterSnapshotService(storage, Blank<MySqlStatRepository>(), new Logger());

        snapshots.Commit(player);
        int saved = storage.Played();
        Assert.IsTrue(saved is >= 150 and < 155, "saved " + saved);

        (Player again, _) = Online(86, saved);
        Assert.IsTrue(again.PlayedSeconds(Environment.TickCount64) - saved is >= 0 and < 5);
    }

    [TestMethod]
    public void AZoneTransferStoresTheTime()
    {
        (Player player, _) = Online(87, 100);
        BackDate(player, seconds: 50);
        var storage = new Characters();
        using var snapshots = new CharacterSnapshotService(storage, Blank<MySqlStatRepository>(), new Logger());

        snapshots.CommitForTransfer(player, 801, new Vector3(1, 2, 3), new Quaternion(0, 0, 0, 1));

        Assert.IsTrue(storage.Played() is >= 150 and < 155);
    }

    [TestMethod]
    public void TimePassingAloneAsksForNoSaveAndIsNeverSentAsAStat()
    {
        (Player player, _) = Online(88, 100);
        player.SaveState.SeedPersisted(new CharacterRecord { Id = 88, Playfield = 800 }, []);
        long start = StartedMs(player);

        player.StorePlayedTime(start + 299_000, CharacterSnapshotService.PlayedTimeCheckpointSeconds);
        Assert.AreEqual(100, Stored(player), "an online checkpoint takes it only every few minutes");
        player.StorePlayedTime(start + 300_000, CharacterSnapshotService.PlayedTimeCheckpointSeconds);
        Assert.AreEqual(400, Stored(player));

        Assert.IsFalse(player.SaveState.HasUncapturedStats, "no extra checkpoint");
        Assert.IsTrue(StatCollection.IsServerOnly(CharacterStat.PlayedSeconds));
    }

    /// <summary>A crash after a checkpoint keeps the time up to it.</summary>
    [TestMethod]
    public void AnOnlineCheckpointStoresTheTime()
    {
        (Player player, _) = Online(89, 100);
        BackDate(player, seconds: 400);
        var storage = new Characters();
        using var snapshots = new CharacterSnapshotService(storage, Blank<MySqlStatRepository>(), new Logger());
        using InventoryFlushService lane = Lane(player);

        QueueCheckpoint(snapshots, player, lane);
        lane.HardFlush(player);

        Assert.IsTrue(storage.Played() is >= 500 and < 505);
        Assert.AreEqual(Stored(player), storage.Played(), "storage equals memory");
    }

    [TestMethod]
    public void ACheckpointWrittenAfterTheLogoutSaveDoesNotTakeTimeBack()
    {
        (Player player, _) = Online(90, 100);
        BackDate(player, seconds: 400);
        var storage = new Characters();
        using var snapshots = new CharacterSnapshotService(storage, Blank<MySqlStatRepository>(), new Logger());
        using InventoryFlushService lane = Lane(player);

        QueueCheckpoint(snapshots, player, lane);
        BackDate(player, seconds: 50);
        snapshots.Commit(player);
        int atLogout = storage.Played();
        lane.HardFlush(player);

        Assert.IsTrue(atLogout is >= 550 and < 555, "saved " + atLogout);
        Assert.AreEqual(atLogout, storage.Played());
        Assert.AreEqual(Stored(player), storage.Played(), "storage equals memory");
    }

    [TestMethod]
    public void AFailedTransferSaveCountsTheTimeOnce()
    {
        (Player player, _) = Online(91, 100);
        BackDate(player, seconds: 50);
        var storage = new Characters { FailNextSnapshot = true };
        using var snapshots = new CharacterSnapshotService(storage, Blank<MySqlStatRepository>(), new Logger());

        Assert.ThrowsException<TimeoutException>(
            () => snapshots.CommitForTransfer(player, 801, new Vector3(1, 2, 3), new Quaternion(0, 0, 0, 1)));
        snapshots.Commit(player);

        Assert.IsTrue(storage.Played() is >= 150 and < 155);
    }

    static void QueueCheckpoint(CharacterSnapshotService snapshots, Player player, InventoryFlushService lane)
    {
        long now = Environment.TickCount64;
        snapshots.CheckpointIfDue(player, lane, now);
        snapshots.CheckpointIfDue(player, lane, now + CharacterSnapshotService.CheckpointIntervalMilliseconds);
    }

    /// <summary>No writer finds the player: the lane runs only when the test flushes it.</summary>
    static InventoryFlushService Lane(Player player)
        => new(_ => null, () => [player], DispatchProxy.Create<ICharacterCoalesceCommit, NoItems>(), new Logger());

    public class NoItems : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => null;
    }

    static void TypePlayed(Player player, InspectPrivacyTests.Session session, Identity identity, int chatWindow)
        => new CharacterActionMessageHandler(Blank<InventoryActionService>(),
            new TeamService(null, () => DateTime.UtcNow, (_, action) => action())).Handle(
            new CharacterActionMessage { Identity = identity, Action = (CharacterActionType)0x85, Unknown1 = chatWindow }, session);

    static (Player, InspectPrivacyTests.Session) Online(int id, int? stored)
    {
        var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), new Items()) { Name = "Doley" };
        if (stored is int seconds)
            player.Stats.Set(CharacterStat.PlayedSeconds, seconds, StatDetail.Base);
        var playfield = Blank<Playfield>();
        typeof(Playfield).GetField("<Identity>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(playfield, new Identity { Type = IdentityType.Playfield2, Instance = 800 });
        var session = new InspectPrivacyTests.Session();
        player.EnterOnline(session);
        player.Playfield = playfield;
        return (player, session);
    }

    static readonly FieldInfo Since = typeof(Player).GetField("_playedSinceMs", BindingFlags.Instance | BindingFlags.NonPublic)!;

    static long StartedMs(Player player) => (long)Since.GetValue(player)!;

    static void BackDate(Player player, int seconds) => Since.SetValue(player, StartedMs(player) - (seconds * 1000L));

    static int Stored(Player player) => player.Stats.GetOrZero(CharacterStat.PlayedSeconds, StatDetail.Base);

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    sealed class Characters : ICharacterRepository
    {
        readonly Dictionary<int, int> _stats = [];
        internal bool FailNextSnapshot;
        internal int Played() => _stats[(int)CharacterStat.PlayedSeconds];
        void Store(IReadOnlyList<StatRecord> stats)
        {
            foreach (StatRecord stat in stats)
                _stats[stat.StatId] = stat.StatValue;
        }

        public CharacterRecord? GetById(int characterId) => null;
        public void SetOnline(int characterId) { }
        public void SetOffline(int characterId) { }
        public void SaveLocation(CharacterRecord character, int online) { }
        public void SaveSnapshot(CharacterRecord character, int online, IReadOnlyList<StatRecord> stats)
        {
            if (FailNextSnapshot)
            {
                FailNextSnapshot = false;
                throw new TimeoutException();
            }

            Store(stats);
        }

        public bool SaveOnlineCheckpoint(int characterId, CharacterRecord? location, IReadOnlyList<StatRecord> stats)
        {
            Store(stats);
            return true;
        }
    }

    sealed class Items : IItemBuilder
    {
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => throw new NotSupportedException();
        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => throw new NotSupportedException();
        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };
        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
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
