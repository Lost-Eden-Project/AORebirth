namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

using AORebirth.Core.GameData;
using AORebirth.DungeonGenerator;
using AORebirth.Enums;
using AORebirth.World.Collision;
using AORebirth.World.Pathfinding;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using NVector3 = System.Numerics.Vector3;

/// <summary>
/// Bug #632: in a Rubi-Ka mission a mob aggroed through a locked door and a guarding pet walked through it to kill the
/// mob. Locked doors block sight but the navmesh runs through every doorway, so NPC and pet routes and reach checks
/// went through a locked door, and a sight line cached from the near side of a door was handed to a point just past
/// its panel. Each test builds a generated mission dungeon of every door style from the runtime GameData
/// (AO_REBIRTH_GAMEDATA_PATH): its collision, its baked navmesh and its doors, as QuestDungeonPlayfield builds them,
/// and asks the same pathfinder and sight questions the NPC brain and the pet tree ask.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class LockedDoorPassageTests
{
    const int PlayfieldId = 0x0FF00632;

    /// <summary>How far either side of a door the two rooms' test points stand.</summary>
    const float Step = 2.5f;

    public static IEnumerable<object[]> Styles() => [[321], [324], [341], [351], [386]];

    [TestMethod]
    [DynamicData(nameof(Styles), DynamicDataSourceType.Method)]
    public void NoRouteOrReachThroughALockedDoorAndTheDoorwayOpensAgainWhenUnlocked(int style)
    {
        using Rig rig = Rig.Build(style);
        int proven = 0;
        foreach (DoorPair pair in rig.Pairs())
        {
            if (!rig.TryRoomPoints(pair.First, out NVector3 a, out NVector3 b) || !rig.Route(a, b, out _))
                continue;

            pair.Lock();
            Assert.IsTrue(rig.World.Doors.AnyShut);
            // The defect: the navmesh alone walks straight through the locked doorway.
            rig.Finder.PassageGate = null;
            bool ungated = rig.Route(a, b, out List<NVector3> through) && rig.World.Doors.BlocksRoute(a, through);
            rig.Finder.PassageGate = rig.World.Doors;

            bool found = rig.Route(a, b, out List<NVector3> around);
            // A layout with a loop may route around through another doorway; never through this one.
            if (found)
            {
                Assert.IsFalse(rig.World.Doors.BlocksRoute(a, around), "style " + style + ": a route crossed a locked door");
                pair.Unlock();
                continue;
            }

            Assert.IsTrue(ungated, "style " + style + ": without the gate the route goes through the locked door");
            Assert.AreEqual(PathSearchOutcome.ShutPassage, rig.Finder.LastOutcome, "style " + style);
            Assert.IsFalse(rig.Route(b, a, out _), "style " + style + ": the other side must not walk through either");
            Assert.IsFalse(rig.Finder.TryCanReach(a, b), "style " + style);
            // The chase check (NpcBrain.CanPathTo) floods from the target; a pet or mob on the far side is not reachable.
            ReachMap map = rig.Finder.BuildReachMap(b, 40f, 4096);
            Assert.AreEqual(ReachMapKind.Flooded, map.Kind, "style " + style);
            Assert.AreEqual(ReachAnswer.Unreachable, rig.Finder.Reaches(map, a), "style " + style + ": reached through a locked door");

            pair.Unlock();
            Assert.IsFalse(rig.World.Doors.AnyShut);
            Assert.IsTrue(rig.Route(a, b, out _), "style " + style + ": an unlocked door is walked through again");
            Assert.AreEqual(ReachAnswer.Reachable, rig.Finder.Reaches(rig.Finder.BuildReachMap(b, 40f, 4096), a), "style " + style);
            proven++;
        }

        if (proven == 0)
            Assert.Inconclusive("style " + style + ": no doorway in this layout is the only way between its rooms");
    }

    [TestMethod]
    [DynamicData(nameof(Styles), DynamicDataSourceType.Method)]
    public void AClosedUnlockedDoorStillLetsNpcsThrough(int style)
    {
        using Rig rig = Rig.Build(style);
        int checkedDoors = 0;
        foreach (DoorPair pair in rig.Pairs())
        {
            if (!rig.TryRoomPoints(pair.First, out NVector3 a, out NVector3 b) || !rig.Route(a, b, out List<NVector3> route))
                continue;
            Assert.IsFalse(pair.First.IsOpen);
            Assert.IsFalse(rig.World.Doors.BlocksRoute(a, route), "an unlocked door opens to a touch and must not block");
            checkedDoors++;
        }

        Assert.IsTrue(checkedDoors > 0, "style " + style + ": no doorway was routable");
    }

    [TestMethod]
    [DynamicData(nameof(Styles), DynamicDataSourceType.Method)]
    public void NoSightThroughALockedDoorEvenFromAWarmSightCache(int style)
    {
        using Rig rig = Rig.Build(style);
        int proven = 0;
        foreach (DoorPair pair in rig.Pairs())
        {
            pair.Lock();
            Door door = pair.First;
            NVector3 facing = Facing(door);
            var panel = new NVector3(door.Position.xf, door.Position.yf, door.Position.zf);
            const float eye = MovementConfig.LineOfSightEyeHeight;
            // The mob stands in the room in front of the door; the player presses against the door from the other room,
            // a hair past its panel, in the same quarter-metre sight-cache cell as a point on the mob's side.
            NVector3 mob = panel + (facing * 3f) + new NVector3(0, eye, 0);
            if (!TryStraddle(panel, facing, out NVector3 near, out NVector3 far))
                continue;
            near.Y += eye;
            far.Y += eye;

            if (!rig.World.HasLineOfSight(mob.X, mob.Y, mob.Z, near.X, near.Y, near.Z))
                continue;
            Assert.IsFalse(rig.World.HasLineOfSight(mob.X, mob.Y, mob.Z, far.X, far.Y, far.Z),
                "style " + style + ": the mob saw through the locked door from a cached sight line");
            Assert.IsFalse(rig.World.HasLineOfSight(far.X, far.Y, far.Z, mob.X, mob.Y, mob.Z), "style " + style);

            NVector3 beyond = panel - (facing * 3f) + new NVector3(0, eye, 0);
            Assert.IsFalse(rig.World.HasLineOfSight(mob.X, mob.Y, mob.Z, beyond.X, beyond.Y, beyond.Z), "style " + style);
            proven++;
        }

        Assert.IsTrue(proven > 0, "style " + style + ": no door had a clear sight line on its own side");
    }

    /// <summary>
    /// A closed door hides everything its open doorway shows, at every height. The Alien Mothership door (262487) has
    /// a collision sphere 2 m tall in a doorway nearly 6 m tall, so a sight line crossing it above 2 m went over the
    /// closed door.
    /// </summary>
    [TestMethod]
    [DynamicData(nameof(Styles), DynamicDataSourceType.Method)]
    public void AClosedDoorHidesItsWholeDoorway(int style)
    {
        using Rig rig = Rig.Build(style);
        int proven = 0;
        foreach (DoorPair pair in rig.Pairs())
        {
            Door door = pair.First;
            NVector3 facing = Facing(door);
            var across = new NVector3(facing.Z, 0f, -facing.X);
            var panel = new NVector3(door.Position.xf, door.Position.yf, door.Position.zf);
            bool Clear(NVector3 a, NVector3 b) => rig.World.HasLineOfSight(a.X, a.Y, a.Z, b.X, b.Y, b.Z);
            for (float height = 0.25f; height <= 8f; height += 0.25f)
            {
                NVector3 front = panel + (facing * 2f) + new NVector3(0, height, 0);
                NVector3 back = panel - (facing * 2f) + new NVector3(0, height, 0);
                // Inside the doorway: the wall beside it stands at this height. Above the wall's top (a room open to
                // the one next door over it) there is no doorway left for the door to close.
                NVector3 aside = across * 2.5f;
                pair.Open();
                bool doorway = Clear(front, back) && !Clear(front + aside, back + aside) && !Clear(front - aside, back - aside);
                pair.Unlock();
                if (!doorway)
                    continue;
                Assert.IsFalse(rig.World.HasLineOfSight(front.X, front.Y, front.Z, back.X, back.Y, back.Z),
                    "style " + style + ": seen over the closed door " + height + " m above its base");
                proven++;
            }
        }

        Assert.IsTrue(proven > 0, "style " + style + ": no doorway was open to sight");
    }

    /// <summary>
    /// The player's report from an Alien Mothership: a monster behind a closed door answered a call for help from the
    /// room in front of it. The two stand either side of the door, the helper on a raised spot so their sight line
    /// crosses the doorway above 2 m; with the door open it answers (proving the call reaches it), closed it does not.
    /// </summary>
    [TestMethod]
    public void NoCallForHelpReachesAMonsterBehindAClosedMothershipDoor()
    {
        using Rig rig = Rig.Build(386);
        using ServiceProvider services = rig.BrainServices(new GameplaySettings
        {
            SocialAggro = new GameplaySocialAggro { DefaultRadius = 20, MaxRadius = 30 }
        });
        Playfield playfield = Rig.BrainPlayfield(services);
        int proven = 0;
        foreach (DoorPair pair in rig.Pairs())
        {
            if (!rig.TryRoomPoints(pair.First, out NVector3 front, out NVector3 back))
                continue;

            int id = 0x6320 + (proven * 8);
            NpcCharacter caller = Rig.Monster(services, playfield, id + 1, front);
            NpcCharacter helper = Rig.Monster(services, playfield, id + 2, back + new NVector3(0, 2.5f, 0));
            Player attacker = Rig.Fighter(services, playfield, id + 3, front);
            Player second = Rig.Fighter(services, playfield, id + 4, front);

            pair.Open();
            bool doorway = helper.HasLineOfSightTo(caller);
            pair.Unlock();
            if (!doorway)
                continue;

            Assert.IsFalse(helper.HasLineOfSightTo(caller), "the closed door hides the caller");
            caller.Brain!.AddThreatFrom(attacker, 50f, fromDamage: true);
            Assert.IsFalse(helper.Brain!.Hate.Contains(attacker.Identity), "a monster behind a closed door answered a call for help");

            pair.Open();
            caller.Brain.AddThreatFrom(second, 50f, fromDamage: true);
            Assert.IsTrue(helper.Brain.Hate.Contains(second.Identity), "with the door open the call reaches it");
            pair.Unlock();
            proven++;
        }

        Assert.IsTrue(proven > 0, "no mothership doorway had a sight line through it");
    }

    /// <summary>
    /// The room rule (characters in rooms no chain of open doors joins cannot see each other) never hides a sight line
    /// the dungeon's own geometry leaves clear: with every door open, two characters anywhere in different rooms see
    /// each other exactly when the ray does. With every door closed, neighbours either side of a doorway do not.
    /// </summary>
    [TestMethod]
    [DynamicData(nameof(Styles), DynamicDataSourceType.Method)]
    public void RoomsHideOnlyWhatClosedDoorsHide(int style)
    {
        using Rig rig = Rig.Build(style);
        using ServiceProvider services = rig.BrainServices(new GameplaySettings());
        Playfield playfield = Rig.BrainPlayfield(services);
        var random = new Random(style);
        var standing = new List<Player>();
        foreach (DungeonRoomBounds room in rig.Layout.Rooms)
        {
            for (int k = 0; k < 8; k++)
            {
                var wanted = new NVector3(room.Min.X + ((float)random.NextDouble() * (room.Max.X - room.Min.X)), room.Min.Y + 1f,
                    room.Min.Z + ((float)random.NextDouble() * (room.Max.Z - room.Min.Z)));
                if (rig.Finder.TrySnap(wanted, out NVector3 at) && MathF.Abs(at.X - wanted.X) < 0.5f && MathF.Abs(at.Z - wanted.Z) < 0.5f)
                    standing.Add(Rig.Fighter(services, playfield, 0x7000 + standing.Count, at));
            }
        }

        foreach (DoorPair pair in rig.Pairs())
            pair.Open();
        const float eye = MovementConfig.LineOfSightEyeHeight;
        int acrossRooms = 0;
        for (int i = 0; i < standing.Count; i++)
        {
            for (int j = i + 1; j < standing.Count; j++)
            {
                Player a = standing[i], b = standing[j];
                if (a.Cell?.Id == b.Cell?.Id || AORebirth.Core.Vector.Vector3.Abs(a.Position - b.Position) > 60)
                    continue;
                bool ray = rig.World.HasLineOfSight(a.Position.xf, a.Position.yf + eye, a.Position.zf,
                    b.Position.xf, b.Position.yf + eye, b.Position.zf);
                Assert.AreEqual(ray, a.HasLineOfSightTo(b), $"style {style}: rooms {a.Cell?.Id} and {b.Cell?.Id}, doors open");
                if (ray)
                    acrossRooms++;
            }
        }

        Assert.IsTrue(acrossRooms > 0, "style " + style + ": no sight line ran between two rooms");

        int closed = 0;
        foreach (DoorPair pair in rig.Pairs())
        {
            foreach (DoorPair other in rig.Pairs())
                other.Unlock();
            if (!rig.TryRoomPoints(pair.First, out NVector3 front, out NVector3 back))
                continue;
            Player a = Rig.Fighter(services, playfield, 0x7F00 + closed * 2, front);
            Player b = Rig.Fighter(services, playfield, 0x7F01 + closed * 2, back);
            if (a.Cell?.Id == b.Cell?.Id)
                continue;
            Assert.IsFalse(a.HasLineOfSightTo(b), $"style {style}: seen across the closed doorway between rooms {a.Cell?.Id} and {b.Cell?.Id}");
            closed++;
        }

        Assert.IsTrue(closed > 0, "style " + style + ": no doorway had a room on each side");
    }

    /// <summary>
    /// A player holding forward into a locked door stays in front of it, as the client holds him. The server's own step
    /// only met the floor, so between client updates it ran the player on into the locked room: the mobs there aggroed
    /// and the pet, with no route to that position, warped in after him. The same run through the door once it is
    /// unlocked proves the step itself goes through the doorway.
    /// </summary>
    [TestMethod]
    [DynamicData(nameof(Styles), DynamicDataSourceType.Method)]
    public void APlayerRunningIntoALockedDoorStopsAtItAndRunsThroughOnceUnlocked(int style)
    {
        using Rig rig = Rig.Build(style);
        Playfield playfield = rig.CreatePlayfield();
        int proven = 0;
        foreach (DoorPair pair in rig.Pairs())
        {
            if (!rig.TryRoomPoints(pair.First, out NVector3 a, out NVector3 b) || !rig.Route(a, b, out _))
                continue;

            NVector3 facing = Facing(pair.First);
            var panel = new NVector3(pair.First.Position.xf, pair.First.Position.yf, pair.First.Position.zf);
            float Side(Player p) => NVector3.Dot(new NVector3(p.Position.xf, p.Position.yf, p.Position.zf) - panel, facing);

            // Holding forward from one room at the door into the other, for three seconds (15 m at run speed).
            Player RunThrough(out float furthest)
            {
                var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 0x632 }, new Logger(), new Items())
                {
                    Playfield = playfield
                };
                float yaw = MathF.Atan2(b.X - a.X, b.Z - a.Z);
                player.Motor.Warp(new AORebirth.Core.Vector.Vector3(a.X, a.Y, a.Z),
                    new AORebirth.Core.Vector.Quaternion(0, MathF.Sin(yaw / 2f), 0, MathF.Cos(yaw / 2f)));
                for (int i = 0; i < 20; i++)
                    player.Motor.Tick(0.05);
                Assert.IsTrue(player.Motor.ApplyAction(ZoneEngine_New.Core.Movement.MovementAction.ForwardStart), "forward start");
                furthest = float.MinValue;
                for (int i = 0; i < 60; i++)
                {
                    player.Motor.Tick(0.05);
                    furthest = MathF.Max(furthest, Side(player));
                }

                return player;
            }

            // A closed, unlocked door opens to the touch: the run goes through. A doorway the straight run cannot make
            // (a frame or step in the way) proves nothing about the lock.
            if (Side(RunThrough(out _)) <= 0.5f)
                continue;

            pair.Lock();
            Player blocked = RunThrough(out float reached);
            Assert.IsTrue(reached < 0f, "style " + style + ": the server ran the player " + reached + " m past a locked door");
            Assert.IsTrue(Side(blocked) > -1.5f, "style " + style + ": the player never reached the door (" + Side(blocked) + ")");
            pair.Unlock();
            proven++;
        }

        if (proven == 0)
            Assert.Inconclusive("style " + style + ": no doorway had a straight run through it");
    }

    /// <summary>
    /// A modified client standing at a locked door reports itself in the room behind it: refused, pulled back, and the
    /// server's body stays out, however deep behind the door it claims to be. Unlocked, the same report is taken.
    /// </summary>
    [TestMethod]
    [DynamicData(nameof(Styles), DynamicDataSourceType.Method)]
    public void AClientReportingItselfBehindALockedDoorIsRefused(int style)
    {
        using Rig rig = Rig.Build(style);
        using ServiceProvider services = rig.BrainServices(new GameplaySettings());
        Playfield playfield = Rig.BrainPlayfield(services);
        typeof(Playfield).GetField("_pathfinder", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, rig.Finder);
        int proven = 0;
        foreach (DoorPair pair in rig.Pairs())
        {
            if (!rig.TryRoomPoints(pair.First, out NVector3 a, out NVector3 b) || !rig.Route(a, b, out _))
                continue;
            foreach ((NVector3 from, NVector3 to) in new[] { (a, b), (b, a) })
            {
                Player player = Rig.Fighter(services, playfield, 0x7000 + proven, from);
                // Every other one is a GM: no exception for it.
                player.Stats.Set(CharacterStat.GmLevel, proven % 2);
                player.Motor.Warp(new AORebirth.Core.Vector.Vector3(from.X, from.Y, from.Z));
                pair.Lock();
                bool wayAround = rig.Route(from, to, out _);
                bool taken = Report(player, to);
                if (!wayAround)
                {
                    Assert.IsFalse(taken, $"style {style}: a report {NVector3.Distance(from, to):F1} m through a locked door was taken");
                    Assert.AreEqual(ClientMoveRefusal.LockedDoor, player.Motor.CorrectionRefusal);
                    Assert.AreEqual(from.X, player.Position.xf, 0.01f, "the server's body stays in front of the door");
                    Assert.AreEqual(from.Z, player.Position.zf, 0.01f, "the server's body stays in front of the door");
                    proven++;
                }

                // The same report with the door unlocked is an ordinary walk.
                pair.Unlock();
                player.Motor.Warp(new AORebirth.Core.Vector.Vector3(from.X, from.Y, from.Z));
                Report(player, to);
                Assert.AreNotEqual(ClientMoveRefusal.LockedDoor, player.Motor.CorrectionRefusal, "style " + style + ": refused with the door unlocked");
            }
        }

        Assert.IsTrue(proven > 0, "style " + style + ": no doorway could be tried");
    }

    /// <summary>
    /// Honest players must never be pulled back by the locked room rule: with half the doors locked, every position a
    /// player can really walk to from where it last reported (the navmesh has a way that no locked door is on) is judged
    /// open, wherever the straight line between the two reports runs. Every position it cannot walk to, where the room
    /// is certain, is judged shut.
    /// </summary>
    [TestMethod]
    [DynamicData(nameof(Styles), DynamicDataSourceType.Method)]
    public void WalkingAnywhereAroundLockedDoorsIsNeverRefused(int style)
    {
        using Rig rig = Rig.Build(style);
        using ServiceProvider services = rig.BrainServices(new GameplaySettings());
        Playfield playfield = Rig.BrainPlayfield(services);
        typeof(Playfield).GetField("_pathfinder", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, rig.Finder);
        var locality = services.GetRequiredService<PlayfieldLocality>();
        var random = new Random(style * 7);
        var points = new List<NVector3>();
        foreach (DungeonRoomBounds room in rig.Layout.Rooms)
        {
            for (int k = 0; k < 8; k++)
            {
                var wanted = new NVector3(room.Min.X + ((float)random.NextDouble() * (room.Max.X - room.Min.X)), room.Min.Y + 1f,
                    room.Min.Z + ((float)random.NextDouble() * (room.Max.Z - room.Min.Z)));
                if (rig.Finder.TrySnap(wanted, out NVector3 at) && MathF.Abs(at.X - wanted.X) < 0.5f && MathF.Abs(at.Z - wanted.Z) < 0.5f)
                    points.Add(at);
            }
        }

        // Doorways are where rooms are least certain: stand right in front of both sides of every door too.
        foreach (DoorPair pair in rig.Pairs())
        {
            if (rig.TryRoomPoints(pair.First, out NVector3 a, out NVector3 b))
            {
                points.Add(a);
                points.Add(b);
            }
        }

        int walked = 0, shut = 0, missed = 0;
        var rooms = new List<int>();
        for (int round = 0; round < 4; round++)
        {
            foreach (DoorPair pair in rig.Pairs())
            {
                if (random.Next(2) == 0)
                    pair.Lock();
                else
                    pair.Unlock();
            }

            for (int i = 0; i < 600; i++)
            {
                NVector3 from = points[random.Next(points.Count)], to = points[random.Next(points.Count)];
                Player player = Mover(playfield, from);
                player.Motor.Tick(0.05);
                bool way = rig.Route(from, to, out _);
                Report(player, to);
                bool refused = player.Motor.CorrectionRefusal is ClientMoveRefusal.LockedDoor or ClientMoveRefusal.Floor;
                if (way)
                {
                    Assert.IsFalse(refused, $"style {style}: an honest walk from {from} to {to} was pulled back ({player.Motor.CorrectionRefusal})");
                    walked++;
                }
                else if (refused)
                    shut++;
                else
                {
                    // Taken: some room there must be joined to the start by unlocked doors (the navmesh may miss that way).
                    locality.CollectRoomsAt(Vector(from), rooms);
                    int start = rooms.Count == 1 ? rooms[0] : -1;
                    locality.CollectRoomsAt(Vector(to), rooms);
                    if (start >= 0 && rooms.Count > 0 && !rooms.Exists(room => rig.JoinedByUnlockedDoors(start, room)))
                        missed++;
                }
            }
        }

        Console.WriteLine($"style {style}: walked {walked}, shut and refused {shut}, taken behind locked doors {missed}");
        Assert.IsTrue(walked > 100 && shut > 20, $"style {style}: walked {walked}, refused {shut}: too little was tried");
        Assert.IsTrue(missed == 0, $"style {style}: {missed} positions behind locked doors were taken");
    }

    /// <summary>
    /// A client creeping through a locked door in small reports gets no deeper than the doorway itself: the reports stop
    /// being taken at the panel, and the server's body holding forward from there goes no deeper either.
    /// </summary>
    [TestMethod]
    [DynamicData(nameof(Styles), DynamicDataSourceType.Method)]
    public void CreepingThroughALockedDoorStopsAtThePanel(int style)
    {
        using Rig rig = Rig.Build(style);
        using ServiceProvider services = rig.BrainServices(new GameplaySettings());
        Playfield playfield = Rig.BrainPlayfield(services);
        typeof(Playfield).GetField("_pathfinder", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, rig.Finder);
        int proven = 0;
        float deepest = float.MinValue;
        foreach (DoorPair pair in rig.Pairs())
        {
            if (!rig.TryRoomPoints(pair.First, out NVector3 a, out NVector3 b))
                continue;
            pair.Lock();
            if (!rig.Route(a, b, out _))
            {
                NVector3 facing = Facing(pair.First);
                var panel = new NVector3(pair.First.Position.xf, pair.First.Position.yf, pair.First.Position.zf);
                Player player = Mover(playfield, a);
                float yaw = MathF.Atan2(b.X - a.X, b.Z - a.Z);
                for (int i = 1; i <= 40; i++)
                {
                    Report(player, NVector3.Lerp(a, b, i / 40f));
                    player.Motor.Tick(0.05);
                }

                deepest = MathF.Max(deepest, NVector3.Dot(new NVector3(player.Position.xf, player.Position.yf, player.Position.zf) - panel, facing));
                proven++;
            }

            pair.Unlock();
        }

        Assert.IsTrue(proven > 0, "style " + style + ": no doorway could be tried");
        Assert.IsTrue(deepest < 0.1f, "style " + style + ": crept " + deepest + " m past a locked door");
    }

    /// <summary>
    /// A client reports only about every 5 s. One that ran through an open door just before it locked reports from inside
    /// the locked room: it is taken. Long after the door locked, it is not.
    /// </summary>
    [TestMethod]
    public void AReportFromARoomEnteredJustBeforeItsDoorLockedIsTaken()
    {
        using Rig rig = Rig.Build(321);
        using ServiceProvider services = rig.BrainServices(new GameplaySettings());
        Playfield playfield = Rig.BrainPlayfield(services);
        int proven = 0;
        foreach (DoorPair pair in rig.Pairs())
        {
            if (!rig.TryRoomPoints(pair.First, out NVector3 a, out NVector3 b) || !rig.Route(a, b, out _))
                continue;
            pair.Lock();
            bool only = !rig.Route(a, b, out _);
            pair.Unlock();
            if (!only)
                continue;

            Player player = Mover(playfield, a);
            rig.World.Doors.Tick(playfield, 0.2);
            pair.Lock();
            for (int i = 0; i < 10; i++)
                rig.World.Doors.Tick(playfield, 0.5);
            Report(player, b);
            Assert.AreNotEqual(ClientMoveRefusal.LockedDoor, player.Motor.CorrectionRefusal, "the door locked 5 s ago");

            player = Mover(playfield, a);
            for (int i = 0; i < 10; i++)
                rig.World.Doors.Tick(playfield, 0.5);
            Report(player, b);
            Assert.AreEqual(ClientMoveRefusal.LockedDoor, player.Motor.CorrectionRefusal, "the door locked 10 s ago");
            pair.Unlock();
            proven++;
            break;
        }

        Assert.AreEqual(1, proven, "no doorway could be tried");
    }

    static AORebirth.Core.Vector.Vector3 Vector(NVector3 at) => new(at.X, at.Y, at.Z);

    static Player Mover(Playfield playfield, NVector3 at)
    {
        var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 0x633 }, new Logger(), new Items())
        {
            Playfield = playfield
        };
        player.Motor.Warp(new AORebirth.Core.Vector.Vector3(at.X, at.Y, at.Z));
        return player;
    }

    /// <summary>The client's own position report, as CharDCMoveMessageHandler hands it to the motor.</summary>
    static bool Report(Player player, NVector3 at)
    {
        // Running: only a moving client's position counts.
        Move(player, new NVector3(player.Position.xf, player.Position.yf, player.Position.zf), ZoneEngine_New.Core.Movement.MovementAction.ForwardStart);
        return Move(player, at, ZoneEngine_New.Core.Movement.MovementAction.Update);
    }

    static bool Move(Player player, NVector3 at, ZoneEngine_New.Core.Movement.MovementAction action) => player.Motor.Consume(new LostEden.Protocol.Messages.N3Messages.CharDCMoveMessage
    {
        Identity = player.Identity,
        MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)action,
        Heading = new LostEden.Protocol.GameData.Quaternion { W = 1 },
        Position = new LostEden.Protocol.GameData.Vector3 { X = at.X, Y = at.Y, Z = at.Z }
    });

    /// <summary>
    /// Two points on one line through the door, in the same sight-cache cell (PlayfieldWorldSimulation quantises every
    /// coordinate to a quarter metre): <paramref name="near"/> on the facing side of the panel, <paramref name="far"/>
    /// just past it.
    /// </summary>
    static bool TryStraddle(NVector3 panel, NVector3 facing, out NVector3 near, out NVector3 far)
    {
        foreach (float nearOffset in new[] { 0.2f, 0.1f, 0.05f, 0.02f, 0.01f, 0.005f })
        {
            foreach (float farOffset in new[] { 0.0004f, 0.002f, 0.01f, 0.05f, 0.1f, 0.2f })
            {
                near = panel + (facing * nearOffset);
                far = panel - (facing * farOffset);
                if ((int)(near.X * 4f) == (int)(far.X * 4f) && (int)(near.Z * 4f) == (int)(far.Z * 4f))
                    return true;
            }
        }

        near = far = default;
        return false;
    }

    /// <summary>The door's facing: +Z turned by its yaw, as DoorOcclusion reads it.</summary>
    static NVector3 Facing(Door door)
    {
        float yaw = 2f * MathF.Atan2(door.Rotation.yf, door.Rotation.wf);
        return new NVector3(MathF.Sin(yaw), 0f, MathF.Cos(yaw));
    }

    /// <summary>Every doorway between the same two rooms: one lock to the client (QuestDungeonPlayfield.SpawnDoors).</summary>
    sealed class DoorPair(List<Door> doors)
    {
        public Door First => doors[0];

        public void Lock()
        {
            foreach (Door door in doors)
                door.ApplyFlags((door.Flags & ~Door.OpenFlag) | Door.LockedFlag);
        }

        public void Unlock()
        {
            foreach (Door door in doors)
                door.ApplyFlags(door.Flags & ~(Door.OpenFlag | Door.LockedFlag));
        }

        public void Open()
        {
            foreach (Door door in doors)
                door.ApplyFlags((door.Flags & ~Door.LockedFlag) | Door.OpenFlag);
        }
    }

    sealed class Rig : IDisposable
    {
        readonly List<DoorPair> _pairs = [];
        readonly List<NVector3> _route = new(32);

        Rig(PlayfieldWorldSimulation world, NavMeshPathfinder finder)
        {
            World = world;
            Finder = finder;
            finder.PassageGate = world.Doors;
        }

        public PlayfieldWorldSimulation World { get; }

        public NavMeshPathfinder Finder { get; }

        public IEnumerable<DoorPair> Pairs() => _pairs;

        /// <summary>A playfield whose world is this dungeon's: all a character's motor asks of its playfield.</summary>
        public Playfield CreatePlayfield()
        {
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            var services = new ServiceCollection().AddSingleton(new WorldSimulationAccess { Instance = World }).BuildServiceProvider();
            typeof(Playfield).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, services);
            return playfield;
        }

        /// <summary>What NPC brains ask of their playfield on this dungeon's world: registry, locality and gameplay rules.</summary>
        public ServiceProvider BrainServices(GameplaySettings gameplay)
        {
            // The dungeon's rooms over the locality cells, as AcgDungeonPlayfield.BuildWorld lays them.
            var locality = new PlayfieldLocality(PlayfieldId, null);
            locality.ApplyDungeonRooms(Layout);
            return new ServiceCollection()
                .AddSingleton(new DynelRegistry())
                .AddSingleton(locality)
                .AddSingleton(new WorldSimulationAccess { Instance = World })
                .AddSingleton(gameplay)
                .BuildServiceProvider();
        }

        public DungeonWorldLayout Layout { get; private init; } = null!;

        /// <summary>A playfield built without its constructor, enough for brains, combat and line of sight.</summary>
        public static Playfield BrainPlayfield(IServiceProvider services)
        {
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, value);
            Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
            Set("_serviceProvider", services);
            Set("_pendingStatRebases", new System.Collections.Concurrent.ConcurrentDictionary<Character, byte>());
            Set("_lifecycleSync", new System.Threading.Lock());
            Set("<FightModes>k__BackingField", DistrictFightModes.None);
            return playfield;
        }

        /// <summary>An aggressive monster with a brain, standing at <paramref name="at"/>.</summary>
        public static NpcCharacter Monster(IServiceProvider services, Playfield playfield, int id, NVector3 at)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Items())
            {
                Playfield = playfield,
                Attackable = true,
                Position = new AORebirth.Core.Vector.Vector3(at.X, at.Y, at.Z)
            };
            npc.Stats.Set(CharacterStat.Level, 60);
            npc.Stats.Set(CharacterStat.MaxHealth, 1000);
            npc.Stats.Set(CharacterStat.Health, 1000);
            npc.Stats.Set(CharacterStat.BreedHostility, 100);
            Place(services, npc);
            NpcBrain.Create(npc, npc.Position);
            return npc;
        }

        public static Player Fighter(IServiceProvider services, Playfield playfield, int id, NVector3 at)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), new Items())
            {
                Playfield = playfield,
                Position = new AORebirth.Core.Vector.Vector3(at.X, at.Y, at.Z)
            };
            player.Stats.Set(CharacterStat.Level, 60);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.Health, 100);
            Place(services, player);
            return player;
        }

        static void Place(IServiceProvider services, Character character)
        {
            services.GetRequiredService<DynelRegistry>().Register(character);
            services.GetRequiredService<PlayfieldLocality>().RegisterDynel(character);
        }

        public static Rig Build(int style)
        {
            var log = new Logger();
            var data = new GameDataStore(log);
            string root = data.RootPath;
            string doorStyles = Path.Combine(root, "DungeonDoorStyles.json");
            string policyPath = Path.Combine(root, "DungeonGeneration.json");
            if (!File.Exists(doorStyles) || !File.Exists(policyPath))
                Assert.Inconclusive("The runtime GameData at " + root + " cannot generate mission dungeons.");

            int doorTemplate = 0;
            using (JsonDocument styles = JsonDocument.Parse(File.ReadAllText(doorStyles)))
            {
                foreach (JsonElement row in styles.RootElement.GetProperty("Styles").EnumerateArray())
                {
                    if (row.GetProperty("Style").GetInt32() == style)
                        doorTemplate = row.GetProperty("DoorTemplate").GetInt32();
                }
            }

            Assert.AreNotEqual(0, doorTemplate, "style " + style + " has no door template");
            DungeonGenerationResult result = Generate(root, policyPath, style);
            DungeonWorldLayout layout = DungeonCollisionBuilder.BuildLayout(root, result.Generator);
            Assert.IsTrue(layout.Collision.HasCollision, "style " + style + " built no collision");
            var world = PlayfieldWorldSimulation.Create(PlayfieldId, new PlayfieldGeometryData { Collision = layout.Collision },
                null, DestinationsCatalog.Instance, data, log);

            Assert.IsTrue(NavMeshPathfinder.TryLoadSettings(root, out NavMeshBuildSettings? settings, out string? failure) && settings != null,
                failure);
            byte[] mesh = NavMeshFile.ToBytes(NavMeshBaker.Bake(DungeonCollisionBuilder.Build(root, result.Generator), settings));
            var rig = new Rig(world, NavMeshPathfinder.FromBytes(PlayfieldId, mesh, settings!)) { Layout = layout };

            // The doors QuestDungeonPlayfield.SpawnDoors spawns, closed and unlocked to start.
            var byRooms = new Dictionary<int, List<Door>>();
            for (int i = 0; i < layout.Doors.Count; i++)
            {
                DungeonDoorPlacement placement = layout.Doors[i];
                if (placement.IsExit)
                    continue;
                var door = new Door(new Identity { Type = IdentityType.Door, Instance = 0x10000001 + i }, doorTemplate, 0,
                    (placement.Room << 16) | (placement.LinkedRoom & 0xFFFF))
                {
                    Position = new AORebirth.Core.Vector.Vector3(placement.Position.X, placement.Position.Y, placement.Position.Z),
                    Rotation = Door.Heading(placement.YawDegrees)
                };
                Assert.IsTrue(world.RegisterDoorBlocker(door), "door template " + doorTemplate + " has no collision sphere");
                int key = (Math.Min(placement.Room, placement.LinkedRoom) << 16) | Math.Max(placement.Room, placement.LinkedRoom);
                if (!byRooms.TryGetValue(key, out List<Door>? doors))
                    byRooms[key] = doors = [];
                doors.Add(door);
            }

            foreach (List<Door> doors in byRooms.Values)
                rig._pairs.Add(new DoorPair(doors));
            Assert.IsTrue(rig._pairs.Count > 0, "style " + style + " has no interior doors");
            return rig;
        }

        static DungeonGenerationResult Generate(string root, string policyPath, int style)
        {
            using JsonDocument policy = JsonDocument.Parse(File.ReadAllText(policyPath));
            var generator = new DungeonGenerator(root);
            foreach (JsonElement profile in policy.RootElement.GetProperty("Profiles").EnumerateArray())
            {
                if (!profile.GetProperty("Styles").EnumerateArray().Any(s => s.GetInt32() == style))
                    continue;
                int height = profile.TryGetProperty("FloorHeight", out JsonElement own)
                    ? own.GetInt32() : policy.RootElement.GetProperty("FloorHeight").GetInt32();
                return generator.Generate(new DungeonGenerationRequest
                {
                    StyleId = style, Seed = 632, FloorCount = 1, FloorSize = profile.GetProperty("MaxFloorSize").GetInt32(),
                    FloorHeight = height, BossFloor = false, LockedDoorChancePercent = 0,
                    DescendingFloors = generator.LoadStyle(style).Transitions?.DescendingFloors ?? false,
                    UseFloorTransitions = true, BuildingInstance = unchecked((int)0xC00001F9)
                });
            }

            Assert.Inconclusive("No generation profile uses style " + style);
            throw new InvalidOperationException();
        }

        /// <summary>Navmesh points <see cref="Step"/> either side of the door, one in each room.</summary>
        public bool TryRoomPoints(Door door, out NVector3 a, out NVector3 b)
        {
            NVector3 facing = Facing(door);
            var panel = new NVector3(door.Position.xf, door.Position.yf, door.Position.zf);
            a = b = default;
            return Snap(panel - (facing * Step), out a) && Snap(panel + (facing * Step), out b);
        }

        bool Snap(NVector3 wanted, out NVector3 onMesh)
            => Finder.TrySnap(wanted, out onMesh)
               && MathF.Abs(onMesh.X - wanted.X) < 0.75f && MathF.Abs(onMesh.Z - wanted.Z) < 0.75f
               && MathF.Abs(onMesh.Y - wanted.Y) < 1.5f;

        /// <summary>The NPC brain's walk: a complete route that ends at <paramref name="to"/>.</summary>
        public bool Route(NVector3 from, NVector3 to, out List<NVector3> route)
        {
            route = _route;
            return Finder.TryFindPath(from, to, _route) && _route.Count > 0
                && NVector3.Distance(_route[_route.Count - 1], to) < 1f;
        }

        /// <summary>A chain of doors that are not locked leads from one room to the other.</summary>
        public bool JoinedByUnlockedDoors(int from, int to)
        {
            var seen = new HashSet<int> { from };
            var next = new Queue<int>(seen);
            while (next.TryDequeue(out int room))
            {
                if (room == to)
                    return true;
                foreach (DoorPair pair in _pairs.Where(p => !p.First.IsLocked))
                {
                    int one = pair.First.RoomLink >> 16, other = pair.First.RoomLink & 0xFFFF;
                    int far = one == room ? other : other == room ? one : -1;
                    if (far >= 0 && seen.Add(far))
                        next.Enqueue(far);
                }
            }

            return false;
        }

        public void Dispose()
        {
            Finder.Dispose();
            World.Dispose();
        }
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

    sealed class Items : IItemBuilder
    {
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => throw new NotSupportedException();

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => throw new NotSupportedException();

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => throw new NotSupportedException();

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
