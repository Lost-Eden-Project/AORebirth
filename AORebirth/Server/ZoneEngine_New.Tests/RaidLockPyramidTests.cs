namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Teams;

using static ZoneEngine_New.Tests.PlayfieldPhaseRig;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Raid locks in a real Pyramid of Home, built by the real playfield manager and running on its own heartbeat with the
/// runtime GameData's monsters, scripts and rules.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class RaidLockPyramidTests
{
    const int PyramidOfHome = 8020;
    const int PyramidOutside = 1404;
    const string Azdaja = "AZDA";
    const string Maiden = "TAGN";
    const string Trash = "CUSC";

    [TestMethod]
    public void KillingAzdajaLocksTheTeamAndTheCopyWaitsForItUntilTheLockRunsOut()
    {
        TeamPlayfieldCopies.Reset();
        TeamPlayfieldGuard.Reset();
        using PlayfieldPhaseRig w = Listed(PyramidOfHome);
        Assert.IsTrue(TeamPlayfieldCopies.TryCreate(PyramidOfHome, 1, out int id));
        Playfield copy = w.Manager.GetOrCreate(id);
        if (PlayfieldRuleCatalog.Of(copy).RaidLockHours != 4)
            Assert.Inconclusive("The runtime GameData gives the pyramid no raid lock of 4 hours.");
        HashSpawnPoint azdaja = Point(copy, Azdaja), maiden = Point(copy, Maiden), trash = Point(copy, Trash);
        Vector3 entrance = trash.Sites[0].Centre;
        Player leader = w.Enter(1, copy, entrance), friend = w.Enter(2, copy, entrance);
        w.Team(leader, friend);
        // Nobody came through the door here, which gives the team its copy; the copy's own check does it for a login.
        w.Until(() => TeamPlayfieldCopies.HolderOf(id) != 0, "the copy is the team's");

        Kill(w, copy, trash);
        // A monster taken out of the world by the server (.despawn, a script) was not killed.
        NpcCharacter gone = Wake(w, copy, maiden);
        OnTick(copy, () => { gone.DespawnAsDeath(); });
        Assert.AreEqual(0, leader.RaidLocks.Active(DateTime.UtcNow).Count, "no boss died");

        DateTime before = DateTime.UtcNow;
        // The pyramid's own monsters come with the overlay; without it a stand-in spawns, and this one stands in for a boss.
        NpcCharacter boss = Wake(w, copy, azdaja);
        if (!boss.HasFeature(NpcFeature.Boss))
            OnTick(copy, () => { boss.MobTemplate!.Features.Add(NpcFeature.Boss); });
        Kill(w, copy, azdaja);

        foreach (Player player in new[] { leader, friend })
        {
            Assert.IsTrue(player.RaidLocks.TryGet(PyramidOfHome, DateTime.UtcNow, out var held), player.Name + " is locked");
            Assert.AreEqual(4, (new DateTime(held.ExpiresAtUtcTicks, DateTimeKind.Utc) - before).TotalHours, 0.02);
            PhaseSession session = w.SessionOf(player);
            StringAssert.Contains(session.Sent.OfType<ChatTextMessage>().Select(chat => chat.Text).Last(text => text.Contains("raid lock")),
                "The Pyramid of Home for 4h");
            session.Clear();
            OnTick(copy, () => new RaidCmdMessageHandler(w.Manager.Teams).Handle(
                new RaidCmdMessage { Identity = player.Identity, CommandType = RaidCmdType.RequestLocks }, session));
            RaidLock shown = session.Sent.OfType<RaidMessage>().Single(raid => raid.Command == RaidMessage.LocksCommand).Locks.Single();
            Assert.AreEqual(PyramidOfHome, shown.Id);
            Assert.AreEqual(held.RaidId, (int)shown.Value);
        }

        // Someone locked to another raid got in some other way: the copy's own heartbeat puts them out.
        Vector3? outAt = null;
        int outTo = 0;
        Player intruder = w.Enter(3, copy, entrance);
        w.SessionOf(intruder).Moved = (to, landing) => (outTo, outAt) = (to.Identity.Instance, landing);
        intruder.RaidLocks.Set(PyramidOfHome, 4242, DateTime.UtcNow.AddHours(1));
        w.Until(() => outAt != null, "the intruder is put out", 60);
        Assert.AreEqual(PyramidOutside, outTo);
        w.Leave(intruder);

        // The raid takes a break: its copy stays as it is, for as long as the lock, and then goes at once.
        w.Leave(leader);
        w.Leave(friend);
        w.Until(() => OnTick(copy, () => azdaja is { State: HashSpawnState.Dead, MemberCount: 0 }), "Azdaja is remains, with nobody there");
        DateTime now = DateTime.UtcNow;
        Assert.IsFalse(copy.TryBeginIdleRetirement(now.AddMinutes(1), PlayfieldManager.EmptyPlayfieldLifetime));
        Assert.IsFalse(copy.TryBeginIdleRetirement(now.AddHours(3.9), PlayfieldManager.EmptyPlayfieldLifetime), "still locked");
        Assert.IsTrue(OnTick(copy, () => azdaja is { State: HashSpawnState.Dead, Retired: true }), "Azdaja never comes back in this copy");
        Assert.IsFalse(OnTick(copy, () => trash.Retired || maiden.Retired), "the rest may");
        Assert.IsTrue(copy.TryBeginIdleRetirement(now.AddHours(4.1), PlayfieldManager.EmptyPlayfieldLifetime), "over");

        // What a zone swap hands over names the raid next to the dead.
        var state = OnTick(copy, () => copy.GetRequiredService<HashSpawnSystem>().CaptureHandOverState());
        Assert.AreEqual(1, state.Points.Count(point => point.Key == "raid|" + copy.Raid!.Id + "|" + TeamPlayfieldCopies.HolderOf(id)));
        w.Unload(copy);
        TeamPlayfieldCopies.Reset();
        TeamPlayfieldGuard.Reset();
    }

    static HashSpawnPoint Point(Playfield playfield, string hash) => OnTick(playfield, () =>
        ((IEnumerable<HashSpawnPoint>)typeof(HashSpawnSystem).GetField("_allPoints", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(playfield.GetRequiredService<HashSpawnSystem>())!).First(point => point.HashText == hash));

    static NpcCharacter Wake(PlayfieldPhaseRig w, Playfield playfield, HashSpawnPoint point)
    {
        NpcCharacter? standing = null;
        w.Until(() => OnTick(playfield, () =>
        {
            playfield.GetRequiredService<PlayfieldLocality>().WarmFor(point.Sites[0].Centre, 20);
            standing = point.MembersSnapshot().OfType<NpcCharacter>().FirstOrDefault(npc => !npc.IsDead);
            return standing != null;
        }), point.HashText + " stands");
        return standing!;
    }

    static void Kill(PlayfieldPhaseRig w, Playfield playfield, HashSpawnPoint point)
    {
        NpcCharacter npc = Wake(w, playfield, point);
        OnTick(playfield, () => { npc.OnDeath(); });
    }
}
