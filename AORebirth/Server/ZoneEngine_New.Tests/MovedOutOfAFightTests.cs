namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #708: a nano to the Grid landed with the caster at 1 health, a monster's hit later in the same tick still killed
/// them, and the dead character was moved to the Grid and then sent to reclaim. A move that was accepted is an escape
/// that succeeded: nothing hurts the character until it has left, and a move that fails ends that at once.
/// </summary>
[TestClass]
public sealed class MovedOutOfAFightTests
{
    static readonly Vector3 Landing = new(8, 9, 10);

    [TestMethod]
    public void AHitAfterTheTeleportSucceededDoesNotKill()
    {
        using var f = new Fixture();
        Playfield fight = f.World(500), grid = f.World(501);
        Player player = f.Player(fight);
        player.Stats.Set(CharacterStat.Health, 1);
        NpcCharacter monster = Monster(fight);

        Assert.IsTrue(player.Session!.TransferToPlayfield(grid, Landing));
        Assert.IsTrue(player.IsLeavingPlayfield);
        // The rest of the tick the nano landed in: the monster's hit, a damage tick and the player's own status damage.
        Assert.IsFalse(player.ApplyDamage(monster, 500, HitType.Normal));
        Assert.IsFalse(player.ApplyDamage(player, 500, HitType.Normal));
        Assert.IsFalse(player.IsDead);
        Assert.AreEqual(1, player.Stats.GetOrZero(CharacterStat.Health));

        f.Drain(fight);
        f.Drain(grid);

        Assert.AreSame(grid, player.Playfield);
        Assert.IsFalse(player.IsDead, "the player is safe in the Grid");
        Assert.IsFalse(player.IsLeavingPlayfield, "and can be hurt there like anyone else");
    }

    [TestMethod]
    public void WithoutAMoveOnItsWayTheSameHitKills()
    {
        using var f = new Fixture();
        Playfield fight = f.World(500);
        Player player = f.Player(fight);
        player.Stats.Set(CharacterStat.Health, 1);

        Assert.IsFalse(player.IsLeavingPlayfield);
        Assert.IsTrue(player.ApplyDamage(Monster(fight), 500, HitType.Normal));
        Assert.IsTrue(player.IsDead);
    }

    /// <summary>Exploit guard: a move that never happens protects nobody.</summary>
    [TestMethod]
    public void AMoveThatFailsEndsTheProtection()
    {
        using var f = new Fixture();
        Playfield fight = f.World(500), grid = f.World(501);
        Player player = f.Player(fight);
        var session = (ZoneSession)player.Session!;

        // Refused as it departs.
        session.TransferToPlayfield(grid, Landing, player.Rotation, () => false);
        Assert.IsTrue(player.IsLeavingPlayfield);
        f.Drain(fight);
        Assert.AreSame(fight, player.Playfield);
        Assert.AreEqual(SessionState.InPlay, session.State);
        Assert.IsFalse(player.IsLeavingPlayfield);
        Assert.IsTrue(player.ApplyDamage(Monster(fight), 500, HitType.Normal), "the player can be killed again");
    }

    [TestMethod]
    public void AMoveToAnotherInstanceThatIsRefusedEndsTheProtection()
    {
        using var f = new Fixture();
        Playfield fight = f.World(500);
        Player player = f.Player(fight);
        var session = (ZoneSession)player.Session!;

        Assert.IsTrue(session.TryBeginRemoteTransfer(player));
        Assert.IsFalse(player.ApplyDamage(Monster(fight), 500, HitType.Normal), "saved for the move already");
        session.AbortRemoteTransfer();
        Assert.IsTrue(player.ApplyDamage(Monster(fight), 500, HitType.Normal));
    }

    /// <summary>A client still loading in has no move on its way: no protection comes from that.</summary>
    [TestMethod]
    public void ALoadingSessionAloneIsNoProtection()
    {
        using var f = new Fixture();
        Playfield fight = f.World(500);
        Player player = f.Player(fight);
        ((ZoneSession)player.Session!).State = SessionState.Loading;

        Assert.IsTrue(player.Session!.IsTransferring);
        Assert.IsFalse(player.IsLeavingPlayfield);
    }

    /// <summary>An effect that kills outright (Set Health 0) is no damage: the character dies here and is not moved dead.</summary>
    [TestMethod]
    public void APlayerKilledOutrightWhileWaitingStaysAndRespawnsFromHere()
    {
        using var f = new Fixture();
        Playfield fight = f.World(500), grid = f.World(501);
        Player player = f.Player(fight);

        player.Session!.TransferToPlayfield(grid, Landing);
        player.Stats.Set(CharacterStat.Health, 0);
        Assert.IsTrue(player.IsDead);
        f.Drain(fight);
        f.Drain(grid);

        Assert.AreSame(fight, player.Playfield, "a dead player does not arrive in the Grid");
        Assert.AreEqual(SessionState.InPlay, ((ZoneSession)player.Session!).State, "the respawn can move them");
        Assert.IsFalse(player.IsLeavingPlayfield);
        Assert.IsFalse(fight.HasTransfersInFlight);
        Assert.IsFalse(grid.HasTransfersInFlight);
    }

    /// <summary>A closing dungeon puts everyone out, the dead too.</summary>
    [TestMethod]
    public void APlayerAlreadyDeadWhenPutOutIsStillMoved()
    {
        using var f = new Fixture();
        Playfield dungeon = f.World(500), outside = f.World(501);
        Player player = f.Player(dungeon);
        player.Stats.Set(CharacterStat.Health, 0);

        player.Session!.TransferToPlayfield(outside, Landing);
        f.Drain(dungeon);
        f.Drain(outside);

        Assert.AreSame(outside, player.Playfield);
    }

    /// <summary>Exploit guard: one who cannot be hurt any more hits nobody, and a hit on them harms nobody else.</summary>
    [TestMethod]
    public void NothingIsSpentOrHurtByAHitOnAPlayerOnTheWayOut()
    {
        using var f = new Fixture();
        Playfield fight = f.World(500), grid = f.World(501);
        Player player = f.Player(fight);
        player.Stats.Set(CharacterStat.DamageToPet, 100);
        NpcCharacter monster = Monster(fight);

        player.Session!.TransferToPlayfield(grid, Landing);
        Assert.AreEqual(50, player.DivertToPets(monster, 50, default), "no pet takes a hit its owner does not take");
        Assert.IsFalse(SpecialAttacks.Queue(player, monster, CharacterStat.Brawl), "the leaving player's special is refused");
        player.SetFightingTarget(monster.Identity);
        Assert.AreEqual(SpecialAttacks.FireResult.Waiting, SpecialAttacks.TryFire(player, monster, CharacterStat.Brawl),
            "one queued before the move waits: it goes with the character, or fires if the move fails");
        Assert.AreEqual(1000, monster.Stats.GetOrZero(CharacterStat.Health));
    }

    static NpcCharacter Monster(Playfield world)
    {
        var npc = new NpcCharacter(new Identity
        {
            Type = IdentityType.SimpleChar, Instance = 900001
        }, new StubItemBuilder()) { Name = "Monster" };
        npc.Stats.Set(CharacterStat.MaxHealth, 1000);
        npc.Stats.Set(CharacterStat.Health, 1000);
        npc.Playfield = world;
        return npc;
    }

    /// <summary>Two playfields with real ground, a real session, and each tick run by hand.</summary>
    sealed class Fixture : IDisposable
    {
        /// <summary>The ground is read once; every test makes its own playfields and player on it.</summary>
        static readonly Lazy<RedirectedConnectionCloseTests.Worlds> Ground = new(() => new());
        static int _players = 708000;

        readonly RedirectedConnectionCloseTests.Worlds _worlds = Ground.Value;
        readonly List<ZoneSession> _sessions = [];

        internal Playfield World(int id) => _worlds.Create(id);

        internal void Drain(Playfield world) => _worlds.Drain(world);

        internal Player Player(Playfield world)
        {
            int id = ++_players;
            Player player = _worlds.Player(world, id);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.Health, 100);
            var session = new ZoneSession(Guid.NewGuid(), new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp),
                new ZoneMessageCodec(), (ZoneMessageDispatcher)RuntimeHelpers.GetUninitializedObject(typeof(ZoneMessageDispatcher)),
                new StubLogger());
            session.BindZoneHandoff(id, 11, 22, _worlds.Redirects);
            player.EnterOnline(session);
            session.State = SessionState.InPlay;
            _sessions.Add(session);
            return player;
        }

        public void Dispose()
        {
            foreach (ZoneSession session in _sessions) session.Close();
        }
    }
}
