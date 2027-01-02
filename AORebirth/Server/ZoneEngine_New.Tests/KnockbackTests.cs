namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using AORebirth.Enums;
using AORebirth.World.Collision;
using AORebirth.World.Pathfinding;

using LostEden.Protocol.Messages.N3Messages;
using LostEden.Protocol.Netcode;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Playfield;

using Identity = LostEden.Protocol.GameData.Identity;
using IdentityType = LostEden.Protocol.GameData.IdentityType;
using MovementAction = ZoneEngine_New.Core.Movement.MovementAction;
using NVector3 = System.Numerics.Vector3;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// KnockBack (53230; team request 184, The Collector): a character is thrown away from whoever did it along a parabola of
/// 9.81 m/s², lands where that ends, and its player has the controls back. Gravity Shift throws the Collector's
/// servants onto the altars, which must take them as if they had walked there.
/// </summary>
[TestClass]
public sealed class KnockbackTests
{
    [TestMethod]
    public void AThrownPlayerFliesAndLandsAndPlaysOn()
    {
        using var net = new MovementNetWorld();
        NpcCharacter boss = net.AddNpc(300, 30, 20);
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 30, 24));
        MovementNetWorld.Client watcher = net.Connect(net.AddPlayer(101, 40, 30));
        net.Run(1);
        client.Keys = new MoveAxes(-1);

        Throw(client.Of, boss, 20, 0, 200);
        double top = 0, seenTop = 0, ownTop = 0;
        net.Run(1, () => top = Math.Max(top, client.Of.Position.y));
        Assert.IsTrue(client.Of.Motor.IsKnockedBack);
        Assert.IsTrue(client.Of.Motor.IsFalling, "in the air: no nano starts");
        Assert.IsTrue(client.Predictor!.ServerMoves, "its client knows the server has it");
        Assert.AreEqual(34.0, client.Of.Position.z, 0.5, "half way, whatever keys are held");
        net.Run(0.9, () =>
        {
            top = Math.Max(top, client.Of.Position.y);
            seenTop = Math.Max(seenTop, Height(watcher, 100));
            ownTop = Math.Max(ownTop, Height(client, 100));
        });
        Assert.AreEqual(4.9, top, 0.1, "9.81 * 2² / 8");
        Assert.IsTrue(seenTop > 4 && ownTop > 4, "drawn flying: " + seenTop + " by others, " + ownTop + " by its own client");

        client.Keys = default;
        net.Run(1.5);
        Assert.IsFalse(client.Of.Motor.IsKnockedBack);
        AssertAt(client.Of, 30, 44);
        Assert.IsFalse(client.Predictor.ServerMoves);

        client.Keys = new MoveAxes(1);
        net.Run(1);
        client.Keys = default;
        net.Run(3);
        Assert.IsTrue(client.Of.Position.z > 46, "its player has it back");
        Assert.IsTrue(client.Apart < 0.001, client.Apart + " m from the server");
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed, "without a correction");
    }

    /// <summary>Only the level part of the line between the two counts (286003: 40 m, 4.3 m of them down, moved 39.8 m).</summary>
    [TestMethod]
    public void AThrowFromAboveIsShorter()
    {
        using var net = new MovementNetWorld();
        NpcCharacter boss = net.AddNpc(300, 30, 20);
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 30, 23));
        net.Run(0.5);
        boss.Position = new Vector3(30, 4, 20);
        Throw(client.Of, boss, 20, 0, 100);
        net.Run(2);
        AssertAt(client.Of, 30, 23 + 12);
    }

    [TestMethod]
    public void ASecondThrowReplacesTheFirst()
    {
        using var net = new MovementNetWorld();
        NpcCharacter boss = net.AddNpc(300, 30, 20);
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 30, 24));
        net.Run(0.5);
        Throw(client.Of, boss, 20, 0, 200);
        net.Run(1);
        boss.Position = new Vector3(client.Of.Position.x - 5, client.Of.Position.y, client.Of.Position.z);
        Throw(client.Of, boss, 10, 0, 100);
        net.Run(3);
        AssertAt(client.Of, 40, 34, 0.5);
    }

    /// <summary>The block stands 5 m high from z 60 to 70: a low throw ends in front of it, a high one goes over it.</summary>
    [TestMethod]
    public void AWallStopsItAndAHighThrowGoesOverTheWall()
    {
        using var net = new MovementNetWorld();
        NpcCharacter boss = net.AddNpc(300, 65, 45);
        MovementNetWorld.Client low = net.Connect(net.AddPlayer(100, 65, 50));
        MovementNetWorld.Client high = net.Connect(net.AddPlayer(101, 66, 50));
        net.Run(0.5);
        Throw(low.Of, boss, 30, 0, 100);
        Throw(high.Of, boss, 30, 0, 400);
        net.Run(6);
        Assert.IsTrue(low.Of.Position.z is > 57 and < 60, "stopped by the wall, at " + low.Of.Position.z);
        Assert.AreEqual(0.0, low.Of.Position.y, 0.05);
        Assert.IsTrue(high.Of.Position.z > 75, "over it, at " + high.Of.Position.z);
        Assert.AreEqual(0.0, high.Of.Position.y, 0.05);
    }

    /// <summary>The ramp from x 80 to 100 rises 3 m: thrown up it, the character lands on it, not in it.</summary>
    [TestMethod]
    public void RisingGroundIsLandedOn()
    {
        using var net = new MovementNetWorld();
        NpcCharacter boss = net.AddNpc(300, 70, 50);
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 76, 50));
        net.Run(0.5);
        Throw(client.Of, boss, 16, 0, 150);
        net.Run(3);
        Assert.IsTrue(client.Of.Position.x > 84, "at " + client.Of.Position.x);
        Assert.AreEqual((client.Of.Position.x - 80) * 0.15, client.Of.Position.y, 0.1);
    }

    /// <summary>EXPLOIT: the hole from 150 to 160 and the end of the world have nothing underneath: nobody comes down there.</summary>
    [TestMethod]
    public void NobodyIsThrownWhereThereIsNoGround()
    {
        using var net = new MovementNetWorld();
        NpcCharacter boss = net.AddNpc(300, 155, 135);
        NpcCharacter other = net.AddNpc(301, 100, 185);
        MovementNetWorld.Client intoHole = net.Connect(net.AddPlayer(100, 155, 140));
        MovementNetWorld.Client overHole = net.Connect(net.AddPlayer(101, 154, 140));
        MovementNetWorld.Client offEdge = net.Connect(net.AddPlayer(102, 100, 190));
        net.Run(0.5);
        Throw(intoHole.Of, boss, 15, 0, 100);
        Throw(overHole.Of, boss, 30, 0, 200);
        Throw(offEdge.Of, other, 40, 0, 200);
        net.Run(4);
        Assert.IsTrue(intoHole.Of.Position.z is > 147 and <= 150.1, "at the rim, not in the hole: " + intoHole.Of.Position.z);
        Assert.IsTrue(overHole.Of.Position.z > 165, "over it is no harm: " + overHole.Of.Position.z);
        Assert.IsTrue(offEdge.Of.Position.z is > 197 and <= 200.1, "still on the playfield: " + offEdge.Of.Position.z);
        foreach (MovementNetWorld.Client client in new[] { intoHole, overHole, offEdge })
            Assert.AreEqual(0.0, client.Of.Position.y, 0.05);
    }

    /// <summary>EXPLOIT: a knockback must not carry anyone into a locked room.</summary>
    [TestMethod]
    public void ALockedDoorStopsIt()
    {
        foreach (bool locked in new[] { true, false })
        {
            using var net = new MovementNetWorld();
            net.World.Doors.Add(7, new Vector3(30, 0, 40), 0f, 1f, 3f, 1f, locked ? Door.LockedFlag : 0);
            NpcCharacter boss = net.AddNpc(300, 30, 25);
            MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 30, 30));
            net.Run(0.5);
            Throw(client.Of, boss, 20, 0, 100);
            net.Run(2);
            if (locked)
                Assert.IsTrue(client.Of.Position.z is > 36 and < 40, "in front of the door, at " + client.Of.Position.z);
            else
                AssertAt(client.Of, 30, 50);
        }
    }

    /// <summary>A client from before the movement netcode moves its own character: it is put where the flight ends at once.</summary>
    [TestMethod]
    public void AnOldClientIsPutWhereTheFlightEnds()
    {
        using var net = new MovementNetWorld();
        NpcCharacter boss = net.AddNpc(300, 30, 20);
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 30, 24), old: true);
        net.Run(0.5);
        Throw(client.Of, boss, 20, 0, 200);
        Assert.IsFalse(client.Of.Motor.IsKnockedBack);
        AssertAt(client.Of, 30, 44);
        Assert.AreEqual(44.0, client.SoftTeleports.Single().z, 0.1, "and its client is told");

        client.Move(MovementAction.ForwardStart, 30, 0, 44);
        net.Run(1);
        double on = client.Of.Position.z;
        Assert.IsTrue(on > 46, "it plays on from there, to " + on);
        client.Move(MovementAction.Update, 30, 0, 90);
        Assert.AreEqual(on, client.Of.Position.z, 0.01, "EXPLOIT: the throw earns it no way of its own");
    }

    /// <summary>
    /// Cast Aside 285196 [30, 12, 200]: everyone within 12 m and away from the caster each, the caster's own shades too (live
    /// capture 2026-12-17: one cast threw the player and six shades).
    /// </summary>
    [TestMethod]
    public void AnNpcsAreaThrowsEveryoneNearItsOwnSideToo()
    {
        using var net = new MovementNetWorld();
        NpcCharacter boss = net.AddNpc(300, 30, 30);
        NpcCharacter ally = net.AddNpc(301, 34, 30);
        MovementNetWorld.Client east = net.Connect(net.AddPlayer(100, 36, 30));
        MovementNetWorld.Client south = net.Connect(net.AddPlayer(101, 30, 25));
        MovementNetWorld.Client far = net.Connect(net.AddPlayer(102, 30, 43));
        net.Run(0.5);
        Assert.IsTrue(Execute(boss, boss, Spell(ItemTarget.Wearer, 20, 12, 100)));
        net.Run(2);
        AssertAt(east.Of, 56, 30);
        AssertAt(south.Of, 30, 5);
        AssertAt(far.Of, 30, 43);
        AssertAt(boss, 30, 30);
        AssertAt(ally, 54, 30);
    }

    /// <summary>EXPLOIT: a player's area throws the monsters near, and never a player who may not be attacked.</summary>
    [TestMethod]
    public void APlayersAreaThrowsOnlyWhoItMayAttack()
    {
        using var net = new MovementNetWorld();
        Player caster = net.Connect(net.AddPlayer(100, 30, 30)).Of;
        Player friend = net.Connect(net.AddPlayer(101, 36, 30)).Of;
        NpcCharacter mob = net.AddNpc(300, 30, 25);
        net.Run(0.5);
        Assert.IsTrue(Execute(caster, caster, Spell(ItemTarget.Wearer, 20, 12, 100)));
        net.Run(2);
        AssertAt(caster, 30, 30);
        AssertAt(friend, 36, 30);
        AssertAt(mob, 30, 5);
    }

    /// <summary>-1 m (Clarion Call 301153, Grasped! 303335): to whoever did it.</summary>
    [TestMethod]
    public void MinusOneMetrePullsTheTargetOver()
    {
        using var net = new MovementNetWorld();
        NpcCharacter boss = net.AddNpc(300, 30, 20);
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 40, 44));
        net.Run(0.5);
        Throw(client.Of, boss, -1, 0, 150);
        net.Run(3);
        AssertAt(client.Of, 30, 20);
    }

    /// <summary>
    /// An NPC thrown onto an altar (284421: Hit 1000000 if NPCFamily is 185) is taken by it, and only from the ground or
    /// near it, not while it flies over.
    /// </summary>
    [TestMethod]
    public void AThrownNpcSetsOffThePadItLandsOn()
    {
        foreach (int family in new[] { 185, 172 })
        {
            using var net = new MovementNetWorld();
            Player thrower = net.AddPlayer(100, 30, 20);
            NpcCharacter servant = net.AddNpc(300, 30, 24);
            servant.Stats.Set(CharacterStat.NPCFamily, family, StatDetail.Base);
            var altar = new ItemTemplate { Id = 284421, Quality = 1, Name = "Altar of the Flame" };
            altar.SpellList[EventType.OnEnter] =
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.SetFlag, Target = (int)ItemTarget.Wearer, TickCount = 1,
                    Arguments = [(int)CharacterStat.NPCFlags, 14],
                    Requirements =
                    [
                        new ItemRequirement { StatNumber = (int)CharacterStat.NPCFamily, Operator = (int)Operator.EqualTo, Value = 185 }
                    ]
                }
            ];
            Assert.IsTrue(net.World.RegisterVicinityDynel(
                new Identity { Type = (IdentityType)0xC73D, Instance = 9001 }, altar, 30, 0, 59));
            net.OnTick = () => net.World.TickSoftTriggers(net.Playfield, 1.0 / 32.0);
            net.Run(0.5);
            Throw(servant, thrower, 35, 0, 400);
            net.Run(3);
            Assert.IsTrue(servant.Position.y > 10, "high in the air");
            Assert.AreEqual(0, servant.Stats.GetOrZero(CharacterStat.NPCFlags));
            net.Run(2);
            AssertAt(servant, 30, 59);
            Assert.AreEqual(family == 185 ? 1 << 14 : 0, servant.Stats.GetOrZero(CharacterStat.NPCFlags), "family " + family);
        }
    }

    /// <summary>
    /// Gravity Shift as a player uses it: the nano 285164 grants action ENGR with 285165, which does nothing by itself;
    /// PerkActions.json names the template that throws (285168).
    /// </summary>
    [TestMethod]
    public void GravityShiftThrowsTheServantItIsUsedOn()
    {
        const int Nano = 285164, Granted = 285165, Throws = 285168, Engr = 0x454E4752;
        using var net = new MovementNetWorld();
        Player player = net.Connect(net.AddPlayer(100, 30, 20)).Of;
        NpcCharacter servant = net.AddNpc(300, 30, 24);
        NpcCharacter other = net.AddNpc(301, 33, 20);
        servant.Stats.Set(CharacterStat.NPCFamily, 185, StatDetail.Base);
        ItemSpell shift = Spell(ItemTarget.Target, 35, 0, 400);
        shift.Requirements = [new ItemRequirement { StatNumber = (int)CharacterStat.NPCFamily, Operator = (int)Operator.EqualTo, Value = 185 }];
        var items = (StubItemBuilder)typeof(Player).GetField("_items", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        items.Add(new ItemTemplate
        {
            Id = Nano, Name = "Gravity Shift", Quality = 1, Flags = (int)NanoFlags.IsBuff,
            Stats = new Dictionary<CharacterStat, int> { [CharacterStat.TimeExist] = 1440000, [CharacterStat.Level] = 1, [CharacterStat.AttackRange] = 50 },
            SpellList = new Dictionary<EventType, List<ItemSpell>>
            {
                [EventType.OnUse] =
                [
                    new ItemSpell
                    {
                        FunctionType = (int)FunctionType.AddAction, Target = (int)ItemTarget.User, TickCount = 1,
                        Arguments = [20000, "ENGR", 1, Granted], Requirements = []
                    }
                ]
            }
        }).Add(new ItemTemplate { Id = Granted, Quality = 1, Name = "Gravity Shift Item" }).Add(new ItemTemplate
        {
            Id = Throws, Quality = 1, Name = "Gravity Shift",
            Stats = new Dictionary<CharacterStat, int> { [CharacterStat.AttackRange] = 8, [CharacterStat.AttackDelay] = 100 },
            SpellList = new Dictionary<EventType, List<ItemSpell>> { [EventType.OnUse] = [shift] }
        });
        net.Run(0.5);
        Assert.IsTrue(NanoRuntime.TryApplyImmediate(player, player, Nano, items, new StubInventoryRepository(), DateTime.UtcNow));

        player.SetTarget(servant.Identity);
        Assert.IsTrue(player.TryPreparePerkAction(Engr, out Player.PerkActionUse? use));
        Assert.AreEqual(Throws, use!.LowId);
        Assert.IsTrue(player.ExecutePerkAction(use, new StubInventoryRepository()));
        Assert.IsTrue(servant.Motor.IsKnockedBack);
        net.Run(5);
        AssertAt(servant, 30, 59);

        player.SetTarget(other.Identity);
        if (player.TryPreparePerkAction(Engr, out use))
            player.ExecutePerkAction(use!, new StubInventoryRepository());
        Assert.IsFalse(other.Motor.IsKnockedBack, "only the families it names");
    }

    /// <summary>In the air it does not think; down again it goes on with its fight, which it never forgot.</summary>
    [TestMethod]
    public void AThrownNpcStaysInItsFight()
    {
        using var net = new MovementNetWorld();
        Player thrower = net.AddPlayer(100, 30, 20);
        NpcCharacter mob = net.AddNpc(300, 30, 24);
        NpcBrain brain = NpcBrain.Create(mob, mob.Position);
        brain.Hate.Add(thrower.Identity, 100);
        net.Run(0.3);
        mob.Position = new Vector3(30, 0, 24);
        Throw(mob, thrower, 20, 0, 200);
        net.Run(1);
        Assert.IsTrue(mob.Motor.IsKnockedBack);
        Assert.AreEqual(34.0, mob.Position.z, 0.5, "its brain leaves the body alone");
        net.Run(1.5);
        Assert.IsFalse(mob.Motor.IsKnockedBack);
        Assert.IsTrue(brain.Hate.Contains(thrower.Identity));
        Assert.IsFalse(brain.IsEvading);
    }

    /// <summary>
    /// EXPLOIT: an NPC on a place it cannot walk from (a roof, a ledge) is out of the melee's reach or resets at full health.
    /// Here its navmesh ends at z 40.
    /// </summary>
    [TestMethod]
    public void AnNpcLandsOnlyWhereItCanWalk()
    {
        NavMeshBuildSettings agent = new()
        {
            CellSize = 0.13f, CellHeight = 0.15f, AgentRadius = 0.25f, AgentHeight = 0.5f, AgentMaxClimb = 0.3f, AgentMaxSlope = 60f
        };
        NVector3[] floor = [new(20, 0, 10), new(40, 0, 10), new(40, 0, 40), new(20, 0, 40)];
        CollisionTriangle[] faces = [new(0, 1, 3), new(1, 2, 3), new(0, 3, 1), new(1, 3, 2)];
        var walkable = new PlayfieldCollisionSet(MovementNetWorld.PlayfieldId,
            [new CollisionTriangleMesh(floor, faces, cellId: null, source: "knockback")], terrain: null);
        using NavMeshPathfinder finder = NavMeshPathfinder.FromBytes(MovementNetWorld.PlayfieldId,
            NavMeshFile.ToBytes(NavMeshBaker.Bake(walkable, agent)), agent);
        using var net = new MovementNetWorld();
        typeof(Playfield).GetField("_pathfinder", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(net.Playfield, finder);
        Player thrower = net.AddPlayer(100, 30, 20);
        NpcCharacter mob = net.AddNpc(300, 30, 24);
        net.Run(0.3);
        Throw(mob, thrower, 35, 0, 200);
        net.Run(4);
        Assert.IsTrue(mob.Position.z is > 38 and < 42, "at " + mob.Position.z);
        Assert.AreEqual(0.0, mob.Position.y, 0.05);
    }

    /// <summary>A corpse in the air is out of everyone's reach.</summary>
    [TestMethod]
    public void OneWhoDiesInTheAirLiesOnTheGround()
    {
        using var net = new MovementNetWorld();
        Player thrower = net.AddPlayer(100, 30, 20);
        NpcCharacter mob = net.AddNpc(300, 30, 24);
        net.Run(0.3);
        Throw(mob, thrower, 20, 0, 400);
        net.Run(2);
        Assert.IsTrue(mob.Position.y > 15);
        mob.Motor.DropFromFlight();
        AssertAt(mob, 30, 34, 0.5);
        Assert.IsFalse(mob.Motor.IsKnockedBack);
    }

    [TestMethod]
    public void WhatStandsFastIsNotThrown()
    {
        using var net = new MovementNetWorld();
        Player thrower = net.AddPlayer(100, 30, 20);
        NpcCharacter tower = net.AddNpc(300, 30, 24);
        tower.Stats.Set(CharacterStat.Features, 0, StatDetail.Base);
        NpcCharacter vendor = net.AddNpc(301, 32, 24);
        vendor.Attackable = false;
        Assert.IsTrue(tower.IsImmobile);
        net.Run(0.3);
        Throw(tower, thrower, 20, 0, 100);
        Throw(vendor, thrower, 20, 0, 100);
        net.Run(2);
        AssertAt(tower, 30, 24);
        AssertAt(vendor, 32, 24);
    }

    /// <summary>A teleport in mid-flight is where the character ends up.</summary>
    [TestMethod]
    public void ATeleportEndsTheFlight()
    {
        using var net = new MovementNetWorld();
        NpcCharacter boss = net.AddNpc(300, 30, 20);
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 30, 24));
        net.Run(0.5);
        Throw(client.Of, boss, 20, 0, 400);
        net.Run(1);
        client.Of.Motor.Warp(new Vector3(20, 0, 20));
        Assert.IsFalse(client.Of.Motor.IsKnockedBack);
        net.Run(5);
        AssertAt(client.Of, 20, 20);
        Assert.IsTrue(client.Apart < 0.001);
    }

    static ItemSpell Spell(ItemTarget target, params object[] arguments) => new()
    {
        FunctionType = (int)FunctionType.KnockBack, Target = (int)target, TickCount = 1, Arguments = [.. arguments], Requirements = []
    };

    static void Throw(Character target, Character source, int meters, int radius, int centiseconds)
        => Assert.IsTrue(Execute(target, source, Spell(ItemTarget.Target, meters, radius, centiseconds)));

    static bool Execute(Character target, Character source, ItemSpell spell)
        => ItemUseFunctions.TryExecute(900000, target, source, spell, new StubInventoryRepository(), new StubItemBuilder());

    static double Height(MovementNetWorld.Client viewer, int character)
        => viewer.Others.TryGetValue(character, out SnapshotBuffer? buffer)
            && buffer.TrySample(viewer.ViewTime, viewer.Setup!.ExtrapolationMs, out CharacterPose pose) ? pose.Position.Y : 0.0;

    static void AssertAt(Character character, double x, double z, double within = 0.2)
    {
        string at = character.Position.x + ", " + character.Position.y + ", " + character.Position.z;
        Assert.AreEqual(x, character.Position.x, within, at);
        Assert.AreEqual(z, character.Position.z, within, at);
        Assert.AreEqual(0.0, character.Position.y, 0.05, at);
    }
}
