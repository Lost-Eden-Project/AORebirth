namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Commands;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Teams;

using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Raid locks (PlayfieldRules.json RaidLockHours): a boss kill in the Pyramid of Home or the Xan 12-man locks everyone in the
/// copy to that raid for 4 hours. These drive the doors, the copy's tick, the store and the raid window's button with the
/// shipped rules; <see cref="RaidLockPyramidTests"/> runs a real pyramid.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class RaidLockTests
{
    const int PyramidOfHome = 8020;
    const int PyramidOutside = 1404;
    const int Xan12Man = 6015;
    const int XanOutside = 6013;
    const int Foundry = 8050;

    static readonly TimeSpan FourHours = TimeSpan.FromHours(4);

    // ---- The rule ----

    [TestMethod]
    public void TheShippedRulesLockThePyramidAndThe12ManForFourHoursAndNothingElse()
    {
        PlayfieldRuleCatalog shipped = Shipped();
        Assert.AreEqual(0, shipped.LoadProblems.Count, string.Join("; ", shipped.LoadProblems));
        foreach (int playfield in Enumerable.Range(1, ushort.MaxValue))
        {
            double hours = shipped.TryGet(playfield, out PlayfieldRule rule) ? rule.RaidLockHours : 0;
            Assert.AreEqual(playfield is PyramidOfHome or Xan12Man ? 4 : 0, hours, "playfield " + playfield);
        }
    }

    [TestMethod]
    [DataRow("""{ "RaidLockHours": 4 }""", "needs Copies")]
    [DataRow("""{ "RaidLockHours": -1, "Copies": COPIES }""", "RaidLockHours")]
    [DataRow("""{ "RaidLockHours": 169, "Copies": COPIES }""", "RaidLockHours")]
    public void ABadRaidLockIsRefusedAndTheOldRulesStay(string row, string named)
    {
        string folder = Directory.CreateTempSubdirectory("raid-locks-").FullName;
        try
        {
            string path = Path.Combine(folder, PlayfieldRuleCatalog.FileName);
            string Rules(string rule) => "{ \"Playfields\": { \"8020\": " + rule.Replace("COPIES",
                """{ "Per": "RaidTeam", "Max": 9, "Exit": { "Playfield": 1404, "X": 1, "Y": 1, "Z": 1 } }""") + " } }";
            File.WriteAllText(path, Rules("""{ "RaidLockHours": 1.5, "Copies": COPIES }"""));
            var catalog = new PlayfieldRuleCatalog(folder);
            Assert.IsTrue(catalog.TryGet(PyramidOfHome, out PlayfieldRule before));
            Assert.AreEqual(1.5, before.RaidLockHours);

            File.WriteAllText(path, Rules(row));
            var result = catalog.Reload();

            Assert.IsFalse(result.Ok);
            StringAssert.Contains(string.Join("; ", result.Problems), named);
            Assert.IsTrue(catalog.TryGet(PyramidOfHome, out PlayfieldRule after));
            Assert.AreEqual(1.5, after.RaidLockHours);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ---- Getting a lock ----

    [TestMethod]
    [DataRow(PyramidOfHome, PyramidOutside)]
    [DataRow(Xan12Man, XanOutside)]
    public void ABossKillLocksEveryoneInTheCopyAndOnlyABossDoes(int place, int outside)
    {
        using var world = new World(outside);
        Player[] raid = world.Raid(1, 3);
        int copy = world.Enter(raid[0], place);
        world.Enter(raid[1], place);

        world.Kill(copy, boss: false);
        foreach (Player player in raid)
            Assert.AreEqual(0, player.RaidLocks.Active(DateTime.UtcNow).Count, "Nobody is locked by trash.");

        DateTime before = DateTime.UtcNow;
        world.Kill(copy);

        RaidLockRecord held = Held(raid[0], place);
        AssertAbout(before + FourHours, held);
        Assert.AreEqual(held, Held(raid[1], place), "Both are in the same raid, until the same time.");
        Assert.AreEqual(world.Load(copy).Raid!.Id, held.RaidId);
        Assert.AreEqual(0, raid[2].RaidLocks.Active(DateTime.UtcNow).Count, "Who was not there has no lock.");
        StringAssert.Contains(world.Told(raid[0]).Single(), "raid lock on playfield " + place + " for 4h");
    }

    [TestMethod]
    public void ABossOutsideThePrivateCopiesOrWhereNothingLocksGivesNoLock()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        world.Kill(PyramidOutside);
        int foundry = world.Enter(raid[0], Foundry);
        world.Kill(foundry);
        Assert.AreEqual(0, raid[0].RaidLocks.Active(DateTime.UtcNow).Count);
        Assert.IsNull(world.Load(foundry).Raid);
    }

    [TestMethod]
    public void EveryFurtherBossStartsTheHoursOver()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        int copy = world.Enter(raid[0], PyramidOfHome);
        // The first boss died three hours ago.
        var running = new RaidInstance(77, DateTime.UtcNow.AddHours(1));
        world.Load(copy).Raid = running;
        world.Tick(copy, DateTime.UtcNow);
        AssertAbout(DateTime.UtcNow.AddHours(1), Held(raid[0], PyramidOfHome));
        world.Told(raid[0]).Clear();

        world.Kill(copy);

        Assert.AreSame(running, world.Load(copy).Raid, "It is still the same raid.");
        Assert.AreEqual(77, Held(raid[0], PyramidOfHome).RaidId);
        AssertAbout(DateTime.UtcNow + FourHours, Held(raid[0], PyramidOfHome));
        StringAssert.Contains(world.Told(raid[0]).Single(), "now lasts 4h");
    }

    /// <summary>EXPLOIT: waiting outside for the kill and then looting without a lock.</summary>
    [TestMethod]
    public void WhoeverComesInAfterTheKillIsLockedToo()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        int copy = world.Enter(raid[0], PyramidOfHome);
        world.Kill(copy);

        Assert.AreEqual(copy, world.Enter(raid[1], PyramidOfHome));
        world.Tick(copy, DateTime.UtcNow);

        Assert.AreEqual(Held(raid[0], PyramidOfHome), Held(raid[1], PyramidOfHome));
        world.Told(raid[1]).Clear();
        for (int i = 1; i < 50; i++)
            world.Tick(copy, DateTime.UtcNow.AddSeconds(i));
        Assert.AreEqual(0, world.Told(raid[1]).Count, "They are told once.");
    }

    // ---- What a lock keeps them out of ----

    [TestMethod]
    public void ALockedCharacterComesBackToItsOwnRaidButEntersNoOther()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        int copy = world.Enter(raid[0], PyramidOfHome);
        world.Enter(raid[1], PyramidOfHome);
        world.Kill(copy);
        world.Out(raid[0]);
        Assert.AreEqual(copy, world.Enter(raid[0], PyramidOfHome), "Back in, as often as they like.");

        // It joins friends who have a pyramid of their own, its bosses alive.
        world.Out(raid[0]);
        world.Leave(raid[0]);
        Player[] others = world.Raid(11, 2);
        int fresh = world.Enter(others[0], PyramidOfHome);
        Assert.AreNotEqual(copy, fresh);
        world.Join(others[0], raid[0]);
        world.Told(raid[0]).Clear();
        for (int i = 0; i < 20; i++)
            Assert.IsFalse(world.TryEnter(raid[0], PyramidOfHome, out _), "Not into another raid's pyramid.");

        StringAssert.Contains(world.Told(raid[0]).Single(), "You have a raid lock on playfield 8020 for another 4h");
        Assert.AreNotEqual(fresh, world.Enter(raid[0], Foundry), "The lock is the pyramid's alone.");
    }

    /// <summary>EXPLOIT: a fresh team, or a fresh copy after the server lost the old one, is a second run.</summary>
    [TestMethod]
    public void ANewTeamOfLockedCharactersGetsNoFreshPyramid()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        int copy = world.Enter(raid[0], PyramidOfHome);
        world.Kill(copy);
        world.Out(raid[0]);
        world.Unload(copy);
        TeamPlayfieldCopies.Reset();

        Assert.IsFalse(world.TryEnter(raid[0], PyramidOfHome, out _), "Its copy is gone; the lock is not.");
        StringAssert.Contains(world.Told(raid[0]).Last(), "copy is gone");

        raid[0].RaidLocks.Restore(raid[0].RaidLocks.Active(DateTime.UtcNow), DateTime.UtcNow + FourHours + TimeSpan.FromSeconds(1));
        world.Enter(raid[0], PyramidOfHome);
    }

    /// <summary>EXPLOIT: in by another way (login, a summon from another zone): out on the next tick, before any loot.</summary>
    [TestMethod]
    public void WhoeverIsLockedElsewhereIsPutOutAtOnceAndKeepsTheOldLock()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        int copy = world.Enter(raid[0], PyramidOfHome);
        Player intruder = world.Player(5);
        intruder.RaidLocks.Set(PyramidOfHome, 4242, DateTime.UtcNow.AddHours(2));
        RaidLockRecord held = Held(intruder, PyramidOfHome);
        world.Place(intruder, copy);

        // No boss is dead yet in this copy: it is another raid's all the same.
        CollectionAssert.AreEqual(new[] { (intruder, PyramidOutside) }, world.Tick(copy, DateTime.UtcNow));

        world.Place(intruder, copy);
        world.Kill(copy);
        Assert.AreEqual(held, Held(intruder, PyramidOfHome), "Another raid's kill does not replace its lock.");
        CollectionAssert.AreEqual(new[] { (intruder, PyramidOutside) }, world.Tick(copy, DateTime.UtcNow.AddSeconds(6)));
        Assert.AreEqual(0, world.Tick(copy, DateTime.UtcNow.AddSeconds(12)).Count, "The raid itself stays.");
    }

    [TestMethod]
    public void WhoeverStillHasALockWhenTheRaidsRunsOutIsNotPutOutOfIt()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        int copy = world.Enter(raid[0], PyramidOfHome);
        world.Kill(copy);
        for (double hours = 3.9; hours < 4.3; hours += 0.05)
            Assert.AreEqual(0, world.Tick(copy, DateTime.UtcNow.AddHours(hours)).Count, "after " + hours + " h");
    }

    /// <summary>A lock that has run out is no free look at the old copy's dead bosses, and no wait of ten minutes either.</summary>
    [TestMethod]
    public void AfterTheLockTheTeamIsToldToWaitForTheOldCopyToGoAndThenGetsAFreshOne()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        int copy = world.Enter(raid[0], PyramidOfHome);
        world.Load(copy).Raid = new RaidInstance(9, DateTime.UtcNow.AddSeconds(-1));
        Assert.AreEqual(copy, world.Enter(raid[1], PyramidOfHome), "Somebody is still in there: they may join them.");
        world.Out(raid[0]);
        world.Out(raid[1]);

        Assert.IsFalse(world.TryEnter(raid[0], PyramidOfHome, out _));
        StringAssert.Contains(world.Told(raid[0]).Last(), "is closing");

        world.Unload(copy);
        int next = world.Enter(raid[0], PyramidOfHome);
        Assert.IsNull(world.Load(next).Raid, "Every boss of the next copy is alive.");
    }

    /// <summary>
    /// Someone who logged out in a pyramid comes back hours later to find the slot is another team's raid. They owe it nothing:
    /// no lock for it, and EXPLOIT: no loot from it either in the seconds before they are put out.
    /// </summary>
    [TestMethod]
    public void AStrangerWhoLogsInInsideARaidIsNeitherLockedToItNorLootsIt()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        int copy = world.Enter(raid[0], PyramidOfHome);
        Player stranger = world.Player(5);
        world.Place(stranger, copy);
        Player elsewhere = world.Player(6);
        elsewhere.RaidLocks.Set(PyramidOfHome, 4242, DateTime.UtcNow.AddHours(2));
        world.Place(elsewhere, copy);
        Corpse trash = world.Body(copy);
        Assert.IsTrue(trash.TryUse(stranger), "Before a boss is dead a body is a body.");
        Assert.IsTrue(trash.TryUse(stranger), "closed");

        world.Kill(copy);
        world.Tick(copy, DateTime.UtcNow);
        Corpse body = world.Body(copy);

        Assert.AreEqual(0, stranger.RaidLocks.Active(DateTime.UtcNow).Count);
        Assert.IsFalse(body.TryUse(stranger), "It is not their raid.");
        world.Place(elsewhere, copy);
        Assert.IsFalse(body.TryUse(elsewhere), "Nor is it theirs who are locked to another.");
        Assert.IsTrue(body.TryUse(raid[0]), "The raid loots its boss.");
        List<Player> out_ = world.Guard(copy, DateTime.UtcNow, TeamPlayfieldGuard.Grace + TimeSpan.FromSeconds(3));
        CollectionAssert.Contains(out_, stranger);
        CollectionAssert.DoesNotContain(out_, raid[0]);
    }

    /// <summary>A door's refusal a moment ago is no five more seconds inside.</summary>
    [TestMethod]
    public void ARefusalAtTheDoorDoesNotDelayThePutOut()
    {
        using var world = new World(PyramidOutside);
        int copy = world.Enter(world.Raid(1, 2)[0], PyramidOfHome);
        Player intruder = world.Player(5);
        world.Join(intruder, world.Player(6));
        intruder.RaidLocks.Set(PyramidOfHome, 4242, DateTime.UtcNow.AddHours(2));
        Assert.IsFalse(world.TryEnter(intruder, PyramidOfHome, out _));
        world.Place(intruder, copy);
        Assert.AreEqual(1, world.Tick(copy, DateTime.UtcNow).Count);
    }

    /// <summary>EXPLOIT: a boss that came back in a copy kept for hours could be farmed there.</summary>
    [TestMethod]
    public void OnlyTheBossesOfALockingRaidDieForGood()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        Playfield pyramid = world.Load(world.Enter(raid[0], PyramidOfHome));
        Playfield foundry = world.Load(world.Enter(raid[1], Foundry));
        Assert.IsTrue(RaidLockGuard.DiesOnce(world.Monster(pyramid, boss: true), pyramid));
        Assert.IsFalse(RaidLockGuard.DiesOnce(world.Monster(pyramid, boss: false), pyramid));
        Assert.IsFalse(RaidLockGuard.DiesOnce(world.Monster(foundry, boss: true), foundry));
        Assert.IsFalse(RaidLockGuard.DiesOnce(world.Monster(world.Side, boss: true), world.Side));
    }

    // ---- The raid breaks up ----

    [TestMethod]
    public void ARaidThatBrokeUpAndFormedANewTeamGetsItsPyramidBack()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        int copy = world.Enter(raid[0], PyramidOfHome);
        world.Enter(raid[1], PyramidOfHome);
        world.Kill(copy);
        world.Out(raid[0]);
        world.Out(raid[1]);
        world.Leave(raid[1]);
        world.Leave(raid[0]);

        world.Join(raid[1], raid[0]);
        Assert.AreEqual(copy, world.Enter(raid[0], PyramidOfHome));
        Assert.AreEqual(copy, world.Enter(raid[1], PyramidOfHome));
    }

    /// <summary>EXPLOIT: a member who left must not take the copy from those still in the team.</summary>
    [TestMethod]
    public void TheCopyStaysWithTheTeamWhileItHasMembers()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 3);
        int copy = world.Enter(raid[0], PyramidOfHome);
        world.Enter(raid[2], PyramidOfHome);
        world.Kill(copy);
        world.Out(raid[2]);
        world.Leave(raid[2]);
        Player friend = world.Player(9);
        world.Join(raid[2], friend);

        Assert.IsFalse(world.TryEnter(raid[2], PyramidOfHome, out _));
        StringAssert.Contains(world.Told(raid[2]).Last(), "belongs to another team");
        Assert.AreEqual(copy, world.Enter(raid[1], PyramidOfHome), "The team still has it.");
        int own = world.Enter(friend, PyramidOfHome);
        Assert.AreNotEqual(copy, own, "The friend has no lock and gets the new team's own.");

        // The old team breaks up, but the new one has its own pyramid now.
        world.Leave(raid[0]);
        world.Leave(raid[1]);
        Set(raid[2].RaidLocks, "_quietUntilUtc", default(DateTime)); // five seconds later
        Assert.IsFalse(world.TryEnter(raid[2], PyramidOfHome, out _));
        StringAssert.Contains(world.Told(raid[2]).Last(), "has another copy");
    }

    /// <summary>Two halves of a broken-up raid at the door at once: one gets the copy, and nobody gets a second.</summary>
    [TestMethod]
    public void OnlyOneOfTwoNewTeamsGetsTheCopy()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 4);
        int copy = world.Enter(raid[0], PyramidOfHome);
        foreach (Player player in raid.Skip(1))
            world.Enter(player, PyramidOfHome);
        world.Kill(copy);
        foreach (Player player in raid)
            world.Out(player);
        foreach (Player player in raid.Reverse())
            world.Leave(player);
        world.Join(raid[0], raid[1]);
        world.Join(raid[2], raid[3]);

        Player[] first = [raid[0], raid[2]];
        var got = new int[2];
        using var gate = new Barrier(2);
        Thread[] doors = first.Select((player, i) => new Thread(() =>
        {
            gate.SignalAndWait();
            got[i] = world.TryEnter(player, PyramidOfHome, out int into) ? into : 0;
        })).ToArray();
        foreach (Thread door in doors)
            door.Start();
        foreach (Thread door in doors)
            door.Join();

        CollectionAssert.AreEquivalent(new[] { copy, 0 }, got);
    }

    [TestMethod]
    public void AnotherCharactersSoloCopyIsNeverHandedOver()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        Assert.IsTrue(TeamPlayfieldCopies.TryEnter(TeamPlayfieldCopies.SoloHolder(50), PyramidOfHome, 5, _ => false, DateTime.UtcNow, out int solo));
        world.Load(solo).Raid = new RaidInstance(31, DateTime.UtcNow.AddHours(3));
        raid[0].RaidLocks.Set(PyramidOfHome, 31, DateTime.UtcNow.AddHours(3));

        Assert.IsFalse(world.TryEnter(raid[0], PyramidOfHome, out _));
        Assert.AreEqual(TeamPlayfieldCopies.SoloHolder(50), TeamPlayfieldCopies.HolderOf(solo));
    }

    // ---- The raid window ----

    [TestMethod]
    public void TheRaidLocksButtonListsWhatRunsAndNothingElse()
    {
        using var world = new World(PyramidOutside);
        Player player = world.Player(1);
        player.Session!.Send(new ChatTextMessage { Text = "x" });
        Assert.AreEqual(0, world.PressRaidLocks(player).Locks.Length, "\"No raid locks.\"");

        DateTime until = new DateTime(DateTime.UtcNow.Year + 1, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        player.RaidLocks.Set(PyramidOfHome, 1234567, until);
        player.RaidLocks.Set(Xan12Man, 9, DateTime.UtcNow.AddSeconds(-1));
        RaidMessage answer = world.PressRaidLocks(player);

        Assert.AreEqual(RaidMessage.LocksCommand, answer.Command);
        Assert.AreEqual(player.Identity, answer.Identity);
        RaidLock only = answer.Locks.Single();
        Assert.AreEqual(PyramidOfHome, only.Id);
        Assert.AreEqual(1234567u, only.Value);
        Assert.AreEqual(new DateTimeOffset(until).ToUnixTimeSeconds(), only.Expires, "On the clock the client counts with.");
    }

    [TestMethod]
    public void StaffSeeAndTakeOffAPlayersLocks()
    {
        using var world = new World(PyramidOutside);
        Player player = world.Player(1);
        player.RaidLocks.Set(PyramidOfHome, 55, DateTime.UtcNow.AddHours(2));
        var command = new RaidLockCommand();

        command.Execute(new GmCommandContext(player.Session!, player, [], command));
        StringAssert.Contains(world.Told(player).Last(), "raid 55, 2h left");
        command.Execute(new GmCommandContext(player.Session!, player, ["clear"], command));

        Assert.AreEqual(0, player.RaidLocks.Active(DateTime.UtcNow).Count);
        Assert.IsTrue(player.RaidLocks.IsDirty, "The removal is stored.");
        world.Enter(world.Raid(2, 2)[0], PyramidOfHome);
    }

    // ---- Storage ----

    /// <summary>EXPLOIT: relogging must not shed a lock. What is stored equals memory after every order of changes and saves.</summary>
    [TestMethod]
    public void StoredLocksEqualMemoryAfterEveryOrderOfChangesSavesAndFailures()
    {
        DateTime now = DateTime.UtcNow;
        Action<RaidLocks>[] changes =
        [
            locks => locks.Set(PyramidOfHome, 1, now.AddHours(4)),
            locks => locks.Set(PyramidOfHome, 1, now.AddHours(5)),
            locks => locks.Set(Xan12Man, 2, now.AddHours(4)),
            locks => locks.Clear(now)
        ];
        foreach (int[] order in Orders(changes.Length))
        foreach (int saves in Enumerable.Range(0, 16))
        foreach (int failures in new[] { 0, 5, 15 })
        {
            using var store = new Store();
            for (int i = 0; i < order.Length; i++)
            {
                changes[order[i]](store.Player.RaidLocks);
                store.Fails = (failures >> i & 1) != 0;
                if ((saves >> i & 1) != 0)
                    store.Flush.HardFlush(store.Player);
            }

            store.Fails = false;
            store.Flush.HardFlush(store.Player);
            string what = string.Join(",", order) + " saves " + saves + " failures " + failures;
            CollectionAssert.AreEqual(store.Player.RaidLocks.Active(now), store.Rows.ToList(), what);
            Assert.IsFalse(store.Player.RaidLocks.IsDirty, what);
        }
    }

    [TestMethod]
    public void ALockOutlivesALogoutAndRunsOutMeanwhile()
    {
        using var store = new Store();
        DateTime now = DateTime.UtcNow;
        store.Player.RaidLocks.Set(PyramidOfHome, 8, now.AddHours(4));
        store.Player.RaidLocks.Set(Xan12Man, 9, now.AddMinutes(1));
        store.Flush.HardFlush(store.Player);

        var back = new RaidLocks();
        back.Restore(store.GetForCharacter(21), now.AddMinutes(2));

        Assert.IsTrue(back.TryGet(PyramidOfHome, now.AddMinutes(2), out RaidLockRecord held));
        Assert.AreEqual(8, held.RaidId);
        Assert.IsFalse(back.TryGet(Xan12Man, now, out _), "Logged out past its end.");
        Assert.IsFalse(back.IsDirty);
    }

    // ---- Zone swaps ----

    /// <summary>A swap of the server moves the raid to a new process with its bosses dead: it stays the raid it was.</summary>
    [TestMethod]
    public void TheRaidGoesOverAZoneSwapWithItsCopy()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 2);
        int copy = world.Enter(raid[0], PyramidOfHome);
        world.Kill(copy);
        var row = RaidLockGuard.ToHandOver(world.Load(copy))!;
        Assert.IsFalse(RaidLockGuard.TryTakeHandOver(world.Side, new() { Key = "s|5", NextSpawnUnixMs = 1 }), "A spawn point is none.");

        world.Out(raid[0]);
        world.Unload(copy);
        TeamPlayfieldCopies.Reset();
        Assert.IsTrue(RaidLockGuard.TryTakeHandOver(world.Load(copy), row));
        world.Told(raid[0]).Clear();

        Assert.AreEqual(copy, world.Enter(raid[0], PyramidOfHome));
        Assert.AreEqual(0, world.Tick(copy, DateTime.UtcNow).Count);
        Assert.AreEqual(0, world.Told(raid[0]).Count, "They notice nothing of it.");
        Assert.IsNull(RaidLockGuard.ToHandOver(world.Side));
    }

    /// <summary>EXPLOIT: a member removed after the kill, first at the door after a swap, must not get the raid's copy.</summary>
    [TestMethod]
    public void AfterAZoneSwapTheCopyIsStillItsTeams()
    {
        using var world = new World(PyramidOutside);
        Player[] raid = world.Raid(1, 3);
        int copy = world.Enter(raid[0], PyramidOfHome);
        world.Enter(raid[2], PyramidOfHome);
        world.Kill(copy);
        world.Out(raid[0]);
        world.Out(raid[2]);
        world.Leave(raid[2]);
        world.Join(raid[2], world.Player(9));
        var row = RaidLockGuard.ToHandOver(world.Load(copy))!;
        world.Unload(copy);
        TeamPlayfieldCopies.Reset();
        Assert.IsTrue(RaidLockGuard.TryTakeHandOver(world.Load(copy), row));

        Assert.IsFalse(world.TryEnter(raid[2], PyramidOfHome, out _));
        Assert.AreEqual(copy, world.Enter(raid[0], PyramidOfHome));
    }

    static RaidLockRecord Held(Player player, int place)
    {
        Assert.IsTrue(player.RaidLocks.TryGet(place, DateTime.UtcNow, out RaidLockRecord held), player.Name + " is locked.");
        return held;
    }

    static void AssertAbout(DateTime expected, RaidLockRecord held)
        => Assert.AreEqual(0, (new DateTime(held.ExpiresAtUtcTicks, DateTimeKind.Utc) - expected).TotalSeconds, 5);

    static IEnumerable<int[]> Orders(int count)
        => count == 0 ? [[]] : Orders(count - 1).SelectMany(order => Enumerable.Range(0, count)
            .Select(at => order.Take(at).Append(count - 1).Concat(order.Skip(at)).ToArray()));

    static PlayfieldRuleCatalog Shipped([CallerFilePath] string sourceFile = "")
        => new(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "..", "GameData")));

    static void Set(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    static PlayfieldManager EmptyManager(Dictionary<int, Playfield> playfields)
    {
        var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
        Set(manager, "_sync", new Lock());
        Set(manager, "_playfields", playfields);
        Set(manager, "_playersByCharacterId", new Dictionary<int, Player>());
        return manager;
    }

    /// <summary>A character whose raid locks go through the real write-behind to a table that can fail.</summary>
    sealed class Store : IRaidLockRepository, IDisposable
    {
        internal readonly Player Player = TestWorld.CreatePlayer(21);
        internal readonly InventoryFlushService Flush;
        internal IReadOnlyList<RaidLockRecord> Rows = [];
        internal bool Fails;

        internal Store()
        {
            PlayfieldManager manager = EmptyManager([]);
            Flush = new InventoryFlushService(new Lazy<PlayfieldManager>(() => manager), new NoItems(), new StubLogger(), raidLocks: this);
        }

        public IReadOnlyList<RaidLockRecord> GetForCharacter(int characterId) => characterId == Player.Identity.Instance ? Rows : [];

        public void Save(int characterId, IReadOnlyList<RaidLockRecord> locks)
        {
            Assert.AreEqual(Player.Identity.Instance, characterId);
            if (Fails)
                throw new IOException("the database is away");
            Rows = [.. locks];
        }

        public void Dispose() => Flush.Dispose();
    }

    sealed class NoItems : ICharacterCoalesceCommit
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks)
        {
        }
    }

    /// <summary>An entrance's playfield and the copies behind it, each with its own registry, and the shipped rules.</summary>
    sealed class World : IDisposable
    {
        readonly List<ServiceProvider> _services = [];
        readonly Dictionary<int, Playfield> _loaded = [];
        readonly Dictionary<Player, QuietSession> _sessions = [];
        readonly PlayfieldRuleCatalog _rules = Shipped();
        readonly PlayfieldManager _manager;
        internal readonly TeamService Teams = new(utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action());
        internal readonly Playfield Side;
        int _nextNpc = 900_000;

        internal World(int side)
        {
            TeamPlayfieldCopies.Reset();
            TeamPlayfieldGuard.Reset();
            _manager = EmptyManager(_loaded);
            Side = Load(side);
        }

        internal Playfield Load(int id)
        {
            if (_loaded.TryGetValue(id, out Playfield? loaded))
                return loaded;
            ServiceProvider services = new ServiceCollection()
                .AddSingleton(Teams)
                .AddSingleton(_manager)
                .AddSingleton(_rules)
                .AddSingleton(new DynelRegistry())
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IItemBuilder>(new StubItemBuilder())
                .BuildServiceProvider();
            _services.Add(services);
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set(playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = id });
            Set(playfield, "<ResourceId>k__BackingField", TeamPlayfieldCopies.TryDecode(id, out int copied, out _) ? copied : id);
            Set(playfield, "_serviceProvider", services);
            Set(playfield, "_lifecycleSync", new Lock());
            return _loaded[id] = playfield;
        }

        internal void Unload(int id)
        {
            Assert.IsFalse(Registry(_loaded[id]).HasPlayers());
            _loaded.Remove(id);
        }

        internal Player Player(int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Name = "Raider" + id;
            player.Stats.Set(CharacterStat.Level, 220);
            player.Stats.Set(CharacterStat.MaxHealth, 450);
            player.Stats.Set(CharacterStat.Health, 450);
            var session = new QuietSession();
            session.BindPlayer(player);
            player.Session = session;
            _sessions[player] = session;
            Place(player, Side.Identity.Instance);
            Teams.AttachPlayer(player);
            return player;
        }

        internal void Place(Player player, int playfield)
        {
            if (player.Playfield is { } from)
                Registry(from).Unregister(player.Identity);
            player.Playfield = Load(playfield);
            Registry(player.Playfield).Register(player);
        }

        internal void Out(Player player) => Place(player, Side.Identity.Instance);

        internal bool TryEnter(Player player, int place, out int copy)
        {
            bool let = ItemUseFunctions.TryResolveTeamCopy(player, player.Playfield!, place, out copy, out bool listed);
            Assert.IsTrue(listed);
            return let;
        }

        internal int Enter(Player player, int place)
        {
            Assert.IsTrue(TryEnter(player, place, out int copy), player.Name + " is let into " + place + ": " + string.Join(" | ", Told(player)));
            Assert.IsTrue(TeamPlayfieldCopies.TryDecode(copy, out int resource, out _) && resource == place, "a copy of " + place);
            Place(player, copy);
            return copy;
        }

        internal Player[] Raid(int first, int count)
        {
            Player[] members = Enumerable.Range(first, count).Select(Player).ToArray();
            Join(members[0], members[1]);
            Assert.IsTrue(Teams.ConvertToRaid(members[0]));
            foreach (Player member in members.Skip(2))
                Join(members[0], member);
            return members;
        }

        internal void Join(Player inviter, Player invitee)
        {
            Team(inviter, CharacterActionType.TeamRequestInvite, invitee);
            Team(invitee, CharacterActionType.TeamRequestReply, inviter, 1);
            Assert.IsTrue(Teams.AreTeammates(inviter, invitee), invitee.Name + " joins " + inviter.Name);
        }

        internal void Leave(Player player) => Team(player, CharacterActionType.LeaveTeam, player);

        void Team(Player player, CharacterActionType action, Player target, int parameter2 = 0)
            => Teams.TryHandle(player, new CharacterActionMessage
            {
                Identity = player.Identity, Action = action, Target = target.Identity, Parameter2 = parameter2
            });

        /// <summary>A monster dies there.</summary>
        internal void Kill(int playfield, bool boss = true) => RaidLockGuard.OnKilled(Monster(Load(playfield), boss));

        internal NpcCharacter Monster(Playfield playfield, bool boss)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = ++_nextNpc }, new StubItemBuilder())
            {
                Name = "Monster", MobTemplate = new MobTemplate(), Playfield = playfield
            };
            if (boss)
                npc.MobTemplate.Features.Add(NpcFeature.Boss);
            return npc;
        }

        /// <summary>A body at everyone's feet that anybody may open.</summary>
        internal Corpse Body(int copy)
        {
            Playfield playfield = Load(copy);
            var corpse = new Corpse(new Identity { Type = IdentityType.Corpse, Instance = ++_nextNpc }, Monster(playfield, boss: true),
                new StubGameData(ZoneEngine_New.Core.GameData.HashItemCatalog.Parse("{}"), allowMissingCatMesh: true)) { Playfield = playfield };
            Registry(playfield).Register(corpse);
            return corpse;
        }

        /// <summary>The check that a copy is its visitors' own runs for <paramref name="length"/>; who was put out.</summary>
        internal List<Player> Guard(int copy, DateTime from, TimeSpan length)
        {
            var out_ = new List<Player>();
            for (DateTime now = from; now <= from + length; now = now.AddMilliseconds(100))
            {
                var here = new List<Player>();
                Registry(Load(copy)).CopyPlayers(here);
                TeamPlayfieldGuard.Tick(Load(copy), here, now, (player, _) =>
                {
                    out_.Add(player);
                    Out(player);
                });
            }

            return out_;
        }

        /// <summary>One tick of the copy; who was put out, and where to.</summary>
        internal List<(Player, int)> Tick(int copy, DateTime now)
        {
            var out_ = new List<(Player, int)>();
            var here = new List<Player>();
            Playfield playfield = Load(copy);
            Registry(playfield).CopyPlayers(here);
            RaidLockGuard.Tick(playfield, here, now, (player, exit) =>
            {
                out_.Add((player, exit.Playfield));
                Out(player);
            });
            return out_;
        }

        internal RaidMessage PressRaidLocks(Player player)
        {
            _sessions[player].Sent.Clear();
            new RaidCmdMessageHandler(Teams).Handle(new RaidCmdMessage { Identity = player.Identity, CommandType = RaidCmdType.RequestLocks }, player.Session!);
            return (RaidMessage)_sessions[player].Sent.Single();
        }

        internal List<string> Told(Player player) => _sessions[player].Told;

        static DynelRegistry Registry(Playfield playfield) => playfield.GetRequiredService<DynelRegistry>();

        public void Dispose()
        {
            foreach (ServiceProvider services in _services)
                services.Dispose();
            TeamPlayfieldCopies.Reset();
            TeamPlayfieldGuard.Reset();
        }
    }

    sealed class QuietSession : IZoneSession
    {
        internal List<MessageBody> Sent { get; } = [];
        internal List<string> Told { get; } = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => true;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing, Quaternion heading) => true;
        public void SendSamePlayfieldRespawnTeleport(Vector3 landing) { }
        public void SendIntrazoneTeleport(Vector3 landing, Quaternion heading, int destinationKey) { }
        public void Send(byte[] packet) { }
        public void Send(MessageBody body)
        {
            Sent.Add(body);
            if (body is ChatTextMessage chat)
                Told.Add(chat.Text);
        }
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }
}
