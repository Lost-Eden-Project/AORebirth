namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;
using LostEden.Protocol.Netcode;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using N3Lite;
using N3Lite.AORules;

using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Movement.Net;
using ZoneEngine_New.Core.Playfield.Locality;

using MsgVector3 = LostEden.Protocol.GameData.Vector3;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>What a client is told of the characters around it, and that it draws them where they are.</summary>
[TestClass]
[DoNotParallelize]
public sealed class MovementSnapshotTests
{
    static double Distance(MsgVector3 a, MsgVector3 b)
        => Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)) + ((a.Z - b.Z) * (a.Z - b.Z)));

    [TestMethod]
    [DataRow(false, 0.25, DisplayName = "by TCP")]
    // With a snapshot missing at a sharp turn the corner is cut, or overrun until the next one comes.
    [DataRow(true, 0.5, DisplayName = "by UDP with one in ten lost")]
    public void AnotherPlayerIsDrawnOnTheWayItReallyWent(bool udp, double within)
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client runner = net.Connect(net.AddPlayer(100, 75, 50),
            new MovementNetWorld.Network { DelayMs = 100, JitterMs = 40, LossPercent = udp ? 10 : 0, Udp = udp });
        MovementNetWorld.Client viewer = net.Connect(net.AddPlayer(101, 80, 55),
            new MovementNetWorld.Network { DelayMs = 90, JitterMs = 40, LossPercent = udp ? 10 : 0, Udp = udp });
        net.Run(2);
        var random = new Random(5);
        runner.BeforeStep = () =>
        {
            if (random.Next(24) != 0)
                return;
            runner.Keys = new MoveAxes(random.Next(4) == 0 ? 0 : 1);
            runner.Yaw = (float)(random.NextDouble() * 6.28);
        };

        // Where the runner's own client had it, by that client's clock: the way it must be seen to go.
        var way = new List<MsgVector3>();
        var errors = new List<double>();
        double jump = 0;
        MsgVector3? last = null;
        net.Run(30, () =>
        {
            way.Add(runner.Body.Position);
            if (viewer.Others.TryGetValue(100, out SnapshotBuffer? seen)
                && seen.TrySample(viewer.ViewTime, viewer.Setup!.ExtrapolationMs, out CharacterPose pose) && way.Count > 1000)
            {
                double nearest = double.MaxValue;
                for (int i = Math.Max(0, way.Count - 900); i < way.Count; i += 4)
                    nearest = Math.Min(nearest, Distance(way[i], pose.Position));
                errors.Add(nearest);
                if (last is { } before)
                    jump = Math.Max(jump, Distance(before, pose.Position));
                last = pose.Position;
            }
        });

        errors.Sort();
        Assert.IsTrue(errors.Count > 20_000);
        Assert.IsTrue(errors[(int)(errors.Count * 0.99)] < within, "99 in 100 frames within " + errors[(int)(errors.Count * 0.99)] + " m of its way");
        Assert.IsTrue(errors[errors.Count / 2] < 0.05, "half of them within " + errors[errors.Count / 2]);
        Assert.IsTrue(errors[^1] < 1.5, "never further off than " + errors[^1]);
        Assert.IsTrue(jump < 0.9, "no frame jumps, the largest was " + jump + " m");

        runner.BeforeStep = null;
        runner.Keys = default;
        net.Run(3);
        Assert.IsTrue(viewer.Others[100].TrySample(viewer.ViewTime, 250, out CharacterPose rest));
        Assert.IsTrue(Distance(rest.Position, runner.Body.Position) < 0.02, "it stands where it stands");
        Assert.AreEqual(0, rest.Axes.Bits);
    }

    /// <summary>
    /// While old and new clients play together: a player with an old client runs by the stock moves it always
    /// sent, and one with the new movement draws it where it goes.
    /// </summary>
    [TestMethod]
    public void APlayerWithAnOldClientIsDrawnSmoothlyByANewOne()
    {
        using var net = new MovementNetWorld();
        Player old = net.AddPlayer(100, 75, 50);
        MovementNetWorld.Client stock = net.Connect(old, old: true);
        MovementNetWorld.Client viewer = net.Connect(net.AddPlayer(101, 80, 55), new MovementNetWorld.Network { DelayMs = 90, JitterMs = 40 });
        net.Run(2);
        Assert.IsNull(old.Movement);

        // The old client's own body, and the moves it sends: a key, a turn now and then, the key again.
        var body = new MovementNetWorld.ClientBody(net);
        body.Restore(old.Motor.CaptureBody(), old.Motor.CommandValues);
        var random = new Random(5);
        var jitter = new Random(6);
        float yaw = 0f;
        bool runs = false;
        double nextStep = net.NowMs, arrives = 0;
        void Report(byte move)
        {
            MsgVector3 at = body.Position;
            float heading = yaw;
            arrives = Math.Max(arrives, net.NowMs + 100 + (jitter.NextDouble() * 40));
            net.Post(arrives, () => new ZoneEngine_New.Core.MessageHandlers.CharDCMoveMessageHandler().Handle(new CharDCMoveMessage
            {
                Identity = old.Identity,
                MoveType = (LostEden.Protocol.GameData.MovementAction)move,
                Position = at,
                Heading = new LostEden.Protocol.GameData.Quaternion(0, MathF.Sin(heading / 2f), 0, MathF.Cos(heading / 2f))
            }, stock));
        }

        var way = new List<MsgVector3>();
        var errors = new List<double>();
        double jump = 0, ran = 0;
        MsgVector3? last = null;
        // What an old client may report is checked against the real clock, so this one test runs by it.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double began = net.NowMs;
        net.Run(15, () =>
        {
            double early = net.NowMs - began - clock.Elapsed.TotalMilliseconds;
            if (early > 5)
                System.Threading.Thread.Sleep((int)early);
            if (net.NowMs >= nextStep)
            {
                nextStep += 31.25;
                if (random.Next(24) == 0)
                {
                    bool run = random.Next(4) != 0;
                    yaw = (float)(random.NextDouble() * 6.28);
                    Report(run == runs ? (byte)0x16 : run ? (byte)1 : (byte)2);
                    runs = run;
                }

                MsgVector3 from = body.Position;
                body.Step(new MoveCommand { Axes = new MoveAxes(runs ? 1 : 0), Yaw = MovementAngles.PackYaw(yaw) }, again: false);
                ran += Distance(from, body.Position);
            }

            way.Add(body.Position);
            if (viewer.Others.TryGetValue(100, out SnapshotBuffer? seen)
                && seen.TrySample(viewer.ViewTime, viewer.Setup!.ExtrapolationMs, out CharacterPose pose) && way.Count > 1000)
            {
                double nearest = double.MaxValue;
                for (int i = Math.Max(0, way.Count - 900); i < way.Count; i += 4)
                    nearest = Math.Min(nearest, Distance(way[i], pose.Position));
                errors.Add(nearest);
                if (last is { } before)
                    jump = Math.Max(jump, Distance(before, pose.Position));
                last = pose.Position;
            }
        });

        errors.Sort();
        string measured = $"ran {ran:F0} m; off its way: half {errors[errors.Count / 2]:F3} m, 99 in 100 {errors[(int)(errors.Count * 0.99)]:F3} m, worst {errors[^1]:F3} m; largest jump in a frame {jump:F3} m";
        Console.WriteLine(measured);
        Assert.IsTrue(ran > 40, measured);
        Assert.IsTrue(errors.Count > 10_000, measured);
        Assert.IsTrue(errors[(int)(errors.Count * 0.99)] < 1.0, measured);
        Assert.IsTrue(jump < 0.9, measured);

        if (runs)
            Report(2);
        runs = false;
        net.Run(3);
        Assert.IsTrue(viewer.Others[100].TrySample(viewer.ViewTime, 250, out CharacterPose rest));
        Assert.IsTrue(Distance(rest.Position, body.Position) < 0.05, "it stands where its own client has it: " + Distance(rest.Position, body.Position));
    }

    [TestMethod]
    public void CharactersAtRestCostNothing()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client viewer = net.Connect(net.AddPlayer(100, 50, 50));
        for (int i = 0; i < 30; i++)
            net.AddNpc(500 + i, 40 + i, 60);
        net.Run(8);
        long entries = net.Service.Metrics.Read().SnapshotEntries;
        Assert.AreEqual(30, viewer.Others.Count, "all of them were told");
        net.Run(10);
        Assert.AreEqual(entries, net.Service.Metrics.Read().SnapshotEntries, "and are not told again and again");
    }

    [TestMethod]
    public void ManyMoversStayWithinTheConnectionsShare()
    {
        using var net = new MovementNetWorld(settings: new GameplayMovement { Mode = GameplayMovementMode.Authoritative, SnapshotKbitPerSecond = 64 });
        MovementNetWorld.Client viewer = net.Connect(net.AddPlayer(1000, 50, 50));
        for (int i = 0; i < 60; i++)
        {
            MovementNetWorld.Client mover = net.Connect(net.AddPlayer(100 + i, 30 + (i % 20) * 2, 40 + (i / 20) * 5));
            mover.BeforeStep = () => { mover.Keys = new MoveAxes(1); mover.Yaw += 0.03f; };
        }

        net.Run(4);
        int before = viewer.Snapshots.Count;
        net.Run(10);
        long bytes = viewer.Snapshots.Skip(before).Sum(snapshot => MovementSnapshotMessage.HeaderLength + (snapshot.Entries.Count * 19L));
        Assert.IsTrue(bytes * 8 / 10 < 64_000 * 1.1, (bytes * 8 / 10) + " bits a second");
        int[] each = viewer.Snapshots.Skip(before).SelectMany(snapshot => snapshot.Entries).GroupBy(entry => entry.Character)
            .Select(group => group.Count()).ToArray();
        Assert.AreEqual(60, each.Length, "nobody is forgotten");
        Assert.IsTrue(each.Min() > 15, "the least told of came " + each.Min() + " times in ten seconds");
    }

    [TestMethod]
    public void AViewerWithSnapshotsGetsNoStockMovesAndOneWithoutDoes()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client runner = net.Connect(net.AddPlayer(100, 50, 50));
        MovementNetWorld.Client modern = net.Connect(net.AddPlayer(101, 52, 50));
        MovementNetWorld.Client stock = net.Connect(net.AddPlayer(102, 54, 50), old: true);
        net.Run(1);
        modern.Legacy.Clear();
        stock.Legacy.Clear();
        runner.Keys = new MoveAxes(1);
        net.Run(3);
        runner.Yaw = 1f;
        net.Run(1);
        runner.Keys = default;
        net.Run(1);
        Assert.AreEqual(0, modern.Legacy.Count);
        List<CharDCMoveMessage> moves = stock.Legacy.OfType<CharDCMoveMessage>().Where(move => move.Identity.Instance == 100).ToList();
        Assert.AreEqual((byte)1, (byte)moves[0].MoveType, "it sets off");
        Assert.IsTrue(moves.Count(move => (byte)move.MoveType == 0x16) >= 2, "its place on the way and its turn");
        CharDCMoveMessage end = moves[^1];
        Assert.AreEqual((byte)2, (byte)end.MoveType, "and stops, where it stopped");
        Assert.IsTrue(Math.Abs(end.Position.Z - runner.Of.Position.z) < 1.5);
    }

    [TestMethod]
    public void AnNpcWalkedByItsTimedPathIsWhereTheServerHasIt()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client viewer = net.Connect(net.AddPlayer(100, 30, 30), new MovementNetWorld.Network { DelayMs = 140, JitterMs = 30 });
        NpcCharacter npc = net.AddNpc(500, 20, 20, runSpeed: 700);
        net.Run(2);
        npc.Motor.SetPath([new Vector3(20, 0, 45), new Vector3(35, 0, 50), new Vector3(40, 0, 25)]);
        net.Movement.AnnounceTimedPath(npc);
        CharMovement? walker = null;
        byte path = 0;
        uint walked = 0;
        double worst = 0;
        var server = new Dictionary<uint, MsgVector3>();
        bool snared = false;
        net.Run(9, () =>
        {
            server[net.Service.ServerTime] = new MsgVector3((float)npc.Position.x, (float)npc.Position.y, (float)npc.Position.z);
            if (!snared && npc.Position.z > 35)
            {
                snared = true;
                net.SetRunSpeed(npc, 200);
            }

            if (!viewer.Paths.TryGetValue(500, out NpcPathMessage? message))
                return;
            if (walker == null || message.PathNumber != path)
            {
                walker = ClientNpc.Start(net, message);
                path = message.PathNumber;
                walked = message.StartTime;
            }

            uint view = viewer.ViewTime;
            for (; MovementNetcode.Difference(view, walked) >= 31; walked += 31)
                walker.Tick(0.031f);
            // The server's own ticks are 31 ms apart: compare with the nearest.
            if (server.TryGetValue(walked, out MsgVector3 real))
            {
                Vec3 at = walker.Core.Vehicle.Position;
                worst = Math.Max(worst, Distance(real, new MsgVector3(at.X, at.Y, at.Z)));
            }
        });

        Assert.IsTrue(snared);
        Assert.IsTrue(path >= 2, "the snare on the way sent the path again");
        Assert.IsTrue(npc.Position.x > 25, "it walked, x " + npc.Position.x);
        Assert.IsTrue(worst < 0.8, "the client's walker was up to " + worst + " m from the server's");
        Assert.IsTrue(viewer.Others[500].TrySample(viewer.ViewTime, 250, out CharacterPose check));
        Assert.AreEqual((float)npc.Position.x, check.Position.X, 3f);
    }

    /// <summary>What the client request asks of the client's NPC body.</summary>
    static class ClientNpc
    {
        internal static CharMovement Start(MovementNetWorld net, NpcPathMessage path)
        {
            var move = new CharMovement(isNpc: true, MovementConfig.Mass, MovementConfig.BodyRadius);
            move.Core.Surface = net.World.Surface;
            // The NPC's own stats, which its client body has: with them it may follow a path at all.
            move.SetStats(new MovementStats { Features = -1 });
            move.EnterState(path.Mode);
            CharVehicleSim sim = move.Core.Vehicle;
            move.SetFollowPath(path.Points.Select(point => new Vec3(point.X, point.Y, point.Z)).ToList(), snapToStart: true);
            sim.UpdateMotionConstraints(path.TopSpeed);
            if (path.Points.Count > 1 && path.StartSpeed > 0f)
            {
                var way = new Vec3(path.Points[1].X - path.Points[0].X, 0f, path.Points[1].Z - path.Points[0].Z);
                sim.SetVel(way / way.Length * path.StartSpeed);
            }

            return move;
        }
    }

    [TestMethod]
    public void AClientThatStillDecidesForItselfIsMeasuredAndNotTouched()
    {
        using var net = new MovementNetWorld(GameplayMovementMode.Shadow);
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 20), new MovementNetWorld.Network { DelayMs = 100, JitterMs = 30 });
        net.Run(1);
        Vector3 before = client.Of.Position;
        var random = new Random(9);
        client.BeforeStep = () =>
        {
            if (random.Next(20) != 0)
                return;
            client.Keys = new MoveAxes(random.Next(3) - 1, random.Next(3) - 1);
            client.Yaw = (float)(random.NextDouble() * 6.28);
            client.Jump = random.Next(5) == 0;
        };
        net.Run(30);
        MovementMetricsReport metrics = net.Service.Metrics.Read();
        Assert.IsTrue(metrics.Compared > 200);
        Assert.AreEqual(0, metrics.Missed, "the server works out the same way as the client");
        Assert.AreEqual(before.x, client.Of.Position.x, "commands alone move nobody here: the client reports its position as before");
        Assert.AreEqual(0, client.States.Count(state => state.Reason == MovementStateReason.Corrected));

        // A client whose body is not the server's shows as one.
        client.Body.LongerSteps = 0.3f;
        client.BeforeStep = null;
        client.Keys = new MoveAxes(1);
        net.Run(3);
        Assert.IsTrue(net.Service.Metrics.Read().Missed > 3);
    }

    [TestMethod]
    public void AClientWithoutSnapshotsIsStillToldWhereTheServerTakesItsCharacter()
    {
        using var net = new MovementNetWorld(settings: new GameplayMovement { Mode = GameplayMovementMode.Authoritative, Snapshots = false });
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 20));
        Player leader = net.AddPlayer(200, 50, 60);
        net.Run(1);
        client.Of.Motor.BeginFollow(leader);
        net.Run(3);
        Assert.IsTrue(client.Predictor!.ServerMoves);
        Assert.AreEqual(1, client.Others.Count, "its own character and nobody else");
        SnapshotEntry own = client.Others[100].Newest;
        Assert.IsTrue(own.Own);
        Assert.AreEqual(client.Of.Position.z, MovementPositions.ToMeters(own.Z), 1.0);
        Assert.IsTrue(client.Of.Position.z > 35);
    }

    /// <summary>
    /// The one it follows stops, and so does the follower. Its own client draws it from the snapshots meanwhile: up to where
    /// it stops and no further, or it slides back.
    /// </summary>
    [TestMethod]
    [DataRow(8.0, 0.0, 0)]
    [DataRow(8.0, 0.0, 900)]
    [DataRow(30.0, 40.0, 900)]
    [DataRow(100.0, 40.0, 0)]
    public void AFollowerIsNotDrawnPastWhereItStops(double delay, double jitter, int runSpeed)
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client leader = net.Connect(net.AddPlayer(200, 50, 30, runSpeed: runSpeed));
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 24, runSpeed: runSpeed),
            new MovementNetWorld.Network { DelayMs = delay, JitterMs = jitter });
        net.Run(1);
        client.Of.Motor.BeginFollow(leader.Of);
        for (int stop = 0; stop < 4; stop++)
        {
            leader.Keys = new MoveAxes(1);
            net.Run(2.1);
            leader.Keys = default;
            double furthest = double.MinValue, back = 0;
            net.Run(2, () =>
            {
                Assert.IsTrue(client.Others[100].TrySample(client.ViewTime, client.Setup!.ExtrapolationMs, out CharacterPose pose));
                furthest = Math.Max(furthest, pose.Position.Z);
                back = Math.Max(back, furthest - pose.Position.Z);
            });
            Assert.IsTrue(client.Predictor!.ServerMoves);
            Assert.AreEqual(client.Of.Position.z, furthest, 0.03, "it stands where the server has it");
            Assert.IsTrue(back < 0.03, "stop " + stop + ": it slid back " + back + " m");
        }
    }

    /// <summary>
    /// Shadow counts what the server's authority would have corrected. What the server itself does to a character (a run
    /// buff, a root, a teleport) reaches a client that keeps its own way later than the shadow: that is no difference
    /// between the two bodies, and counted as one it would hide the real ones.
    /// </summary>
    [TestMethod]
    [DataRow(30.0, 0.0)]
    [DataRow(120.0, 50.0)]
    public void InShadowWhatTheServerDoesToACharacterIsNotCountedAsADifference(double delay, double jitter)
    {
        using var net = new MovementNetWorld(GameplayMovementMode.Shadow);
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 90, 90), new MovementNetWorld.Network { DelayMs = delay, JitterMs = jitter });
        net.Run(1);
        var random = new Random(21);
        client.BeforeStep = () =>
        {
            if (random.Next(20) != 0)
                return;
            client.Keys = new MoveAxes(random.Next(3) - 1, random.Next(3) - 1);
            client.Yaw = (float)(random.NextDouble() * 6.28);
            client.Jump = random.Next(3) == 0;
        };
        for (int i = 0; i < 24; i++)
        {
            net.Run(2.6);
            switch (i % 4)
            {
                case 0: net.SetRunSpeed(client.Of, random.Next(100, 1500)); break;
                case 1: net.Root(client.Of); break;
                case 2: net.Unroot(client.Of); break;
                default: client.Of.TeleportWithinPlayfield(new Vector3(random.Next(40, 160), 0, 100)); break;
            }
        }

        net.Run(3);
        MovementMetricsReport metrics = net.Service.Metrics.Read();
        Assert.IsTrue(metrics.Compared > 100, "compared " + metrics.Compared);
        Assert.AreEqual(0, metrics.Missed, string.Join(", ", metrics.MissesByMode.Select(miss => miss.Key + " " + miss.Value.Count + "x " + miss.Value.WorstMeters.ToString("F2"))));
    }

    [TestMethod]
    public void AnAttackReachesATargetWhereItsAttackerSawIt()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client attacker = net.Connect(net.AddPlayer(100, 50, 20), new MovementNetWorld.Network { DelayMs = 120 });
        MovementNetWorld.Client target = net.Connect(net.AddPlayer(101, 50, 23, runSpeed: 900), new MovementNetWorld.Network { DelayMs = 20 });
        net.Run(2);
        target.Keys = new MoveAxes(1);
        double range = 12.0;
        while (attacker.Of.GetEdgeDistanceTo(target.Of) <= range)
            net.Run(0.03);
        Assert.IsTrue(LagCompensation.Reaches(attacker.Of, target.Of, range, out _), "a step out of range, on the attacker's screen still in it");
        Assert.IsFalse(LagCompensation.Reaches(target.Of, attacker.Of, range, out bool tooFar), "one that stands still is where it is seen");
        Assert.IsTrue(tooFar);
        Assert.AreEqual(1, net.Service.Metrics.Read().AttacksReachedInThePast);
        net.Run(1.0);
        Assert.IsFalse(LagCompensation.Reaches(attacker.Of, target.Of, range, out _), "seen gone, gone");

        // A client that says it sees the world of ten seconds ago gets three tenths of a second.
        range = attacker.Of.GetEdgeDistanceTo(target.Of);
        net.Run(0.7);
        attacker.ViewLieMs = 10_000;
        net.Run(0.2);
        Assert.IsTrue(attacker.Of.GetEdgeDistanceTo(target.Of) > range + 3.0);
        Assert.IsFalse(LagCompensation.Reaches(attacker.Of, target.Of, range, out _));
        NpcCharacter npc = net.AddNpc(500, 50, 20);
        Assert.IsFalse(LagCompensation.Reaches(npc, target.Of, npc.GetEdgeDistanceTo(target.Of) - 0.2, out _), "an NPC sees no past");
    }

    [TestMethod]
    public void LagCompensationCanBeSwitchedOff()
    {
        using var net = new MovementNetWorld(settings: new GameplayMovement { Mode = GameplayMovementMode.Authoritative, LagCompensationMs = 0 });
        MovementNetWorld.Client attacker = net.Connect(net.AddPlayer(100, 50, 20), new MovementNetWorld.Network { DelayMs = 120 });
        MovementNetWorld.Client target = net.Connect(net.AddPlayer(101, 50, 23, runSpeed: 900));
        net.Run(2);
        target.Keys = new MoveAxes(1);
        while (attacker.Of.GetEdgeDistanceTo(target.Of) <= 12.0)
            net.Run(0.03);
        Assert.IsFalse(LagCompensation.Reaches(attacker.Of, target.Of, 12.0, out _));
    }

    [TestMethod]
    public void AClientThatNeverSaysHelloIsLeftAsItWas()
    {
        using var net = new MovementNetWorld();
        Player stock = net.AddPlayer(100, 50, 50);
        net.Connect(net.AddPlayer(101, 52, 50));
        net.Run(1);
        Assert.IsNull(stock.Movement);
        stock.Motor.SetPath([new Vector3(50, 0, 60)]);
        net.Run(3);
        Assert.IsTrue(stock.Position.z > 58, "its motor still ticks by the clock");
    }
}
