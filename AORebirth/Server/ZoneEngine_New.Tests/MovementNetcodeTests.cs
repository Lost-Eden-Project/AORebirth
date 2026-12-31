namespace ZoneEngine_New.Tests;

using System;
using System.Linq;

using AORebirth.Enums;

using LostEden.Protocol.Messages.N3Messages;
using LostEden.Protocol.Netcode;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Commands;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Movement.Net;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;

using MovementAction = ZoneEngine_New.Core.Movement.MovementAction;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// The server decides where a player is, from the player's keys (docs/architecture/MOVEMENT_NETCODE.md). What a player
/// must never feel: an answer that waits for the server, a character pulled back though nobody touched it. What a
/// modified client must never win: distance, height or reach.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class MovementNetcodeTests
{
    static double FlatDistance(Vector3 a, Vector3 b) => Math.Sqrt(((a.x - b.x) * (a.x - b.x)) + ((a.z - b.z) * (a.z - b.z)));

    /// <summary>A minute of running, strafing, turning, jumping, walking and sitting, into walls and up the ramp.</summary>
    static void PlayWildly(MovementNetWorld.Client client, int seed)
    {
        var random = new Random(seed);
        int wait = 0;
        client.BeforeStep = () =>
        {
            client.Yaw += client.Keys.Turn == 0 ? (float)(random.NextDouble() - 0.5) * 0.05f : 0f;
            if (wait-- > 0)
                return;
            wait = random.Next(3, 40);
            client.Keys = new MoveAxes(random.Next(-1, 3) switch { -1 => -1, 0 => 0, _ => 1 }, random.Next(5) - 2 > 0 ? 1 : 0, random.Next(6) == 0 ? 1 : 0);
            client.Jump = random.Next(4) == 0;
            if (random.Next(8) == 0)
                client.Yaw = (float)(random.NextDouble() * Math.PI * 2.0);
            if (random.Next(15) == 0)
                client.Action = random.Next(2) == 0 ? MovementAction.SwitchToSit : MovementAction.LeaveSit;
        };
    }

    [TestMethod]
    [DataRow(30.0, 0.0, 0.0, false, DisplayName = "a good connection")]
    [DataRow(110.0, 40.0, 2.0, false, DisplayName = "overseas by TCP, two in a hundred lost")]
    [DataRow(110.0, 60.0, 10.0, true, DisplayName = "overseas by UDP, one in ten lost")]
    public void NobodyIsPulledBackOnAnyConnection(double delay, double jitter, double loss, bool udp)
    {
        using var net = new MovementNetWorld();
        for (int i = 0; i < 4; i++)
        {
            Player player = net.AddPlayer(100 + i, 75 + (i * 6), 50);
            PlayWildly(net.Connect(player, new MovementNetWorld.Network { DelayMs = delay, JitterMs = jitter, LossPercent = loss, Udp = udp }), i);
        }

        var clients = net.Clients;
        Vector3[] start = clients.Select(client => client.Of.Position).ToArray();
        net.Run(60);
        foreach (MovementNetWorld.Client client in clients)
        {
            client.BeforeStep = null;
            client.Keys = default;
        }

        net.Run(4);
        MovementMetricsReport metrics = net.Service.Metrics.Read();
        Assert.IsTrue(metrics.Compared > 1000, "compared " + metrics.Compared);
        Assert.AreEqual(0, metrics.Missed, "a client that plays by the rules is never corrected");
        Assert.AreEqual(0, metrics.CommandsWithoutTime);
        for (int i = 0; i < clients.Count; i++)
        {
            Assert.AreEqual(0.0, clients[i].WorstCorrection, "client " + i);
            Assert.IsTrue(clients[i].Apart < 0.001, "client " + i + " ended " + clients[i].Apart + " m from the server");
            Assert.IsTrue(FlatDistance(start[i], clients[i].Of.Position) > 0.5, "client " + i + " never went anywhere");
        }
    }

    [TestMethod]
    public void TheCharacterMovesOnTheClientBeforeTheServerHearsOfIt()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 50), new MovementNetWorld.Network { DelayMs = 150 });
        net.Run(1);
        float before = client.Body.Position.Z;
        client.Keys = new MoveAxes(1);
        net.Run(0.1);
        Assert.IsTrue(client.Body.Position.Z - before > 0.05, "moved " + (client.Body.Position.Z - before));
        Assert.AreEqual(50.0, client.Of.Position.z, 1e-6, "the server cannot know yet");
        net.Run(1);
        Assert.IsTrue(client.Of.Position.z > 53, "and then it follows");
    }

    /// <summary>Nothing is on its way any more: the two bodies are one.</summary>
    static void AssertTogether(MovementNetWorld net, MovementNetWorld.Client client, string when)
    {
        client.BeforeStep = null;
        client.Keys = default;
        net.Run(3);
        Assert.IsTrue(client.Apart < 0.001, when + ": " + client.Apart + " m from the server");
        Assert.AreEqual(client.Of.Motor.State, client.Body.Mode, when);
    }

    [TestMethod]
    public void ARootHoldsBothBodiesAtOnceAndAHeldKeyRunsOnAfterIt()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 30), new MovementNetWorld.Network { DelayMs = 110 });
        net.Run(1);
        client.Keys = new MoveAxes(1);
        net.Run(2);

        net.Root(client.Of);
        Vector3 rooted = client.Of.Position;
        net.Run(2);
        Assert.AreEqual(0.0, FlatDistance(rooted, client.Of.Position), 1e-6, "the server's body did not move");
        Assert.IsTrue(client.Apart < 0.001, "the client stands where it was rooted, " + client.Apart);
        // One word from the server takes back what the client ran before it heard: its own way there and back.
        Assert.IsTrue(client.WorstCorrection < 2.6, "taken back " + client.WorstCorrection);
        Assert.AreEqual(1, client.States.Count(state => state.Reason == MovementStateReason.Changed));
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed, "it is told, not corrected again and again");

        net.Unroot(client.Of);
        net.Run(2);
        Assert.IsTrue(FlatDistance(rooted, client.Of.Position) > 5.0, "the key was never let go: it runs on");
        AssertTogether(net, client, "after the root");
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed);
    }

    [TestMethod]
    public void ARootInMidJumpLandsTheCharacter()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 30));
        net.Run(1);
        client.Jump = true;
        net.Run(0.3);
        Assert.IsTrue(client.Of.Position.y > 0.1);
        net.Root(client.Of);
        net.Run(3);
        Assert.AreEqual(0.0, client.Of.Position.y, 0.02);
        Assert.IsTrue(client.Apart < 0.001);
    }

    [TestMethod]
    public void ASnareOnTheRunIsAStepBackOfCentimetresNotAFight()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 20, runSpeed: 900), new MovementNetWorld.Network { DelayMs = 110, JitterMs = 30 });
        net.Run(1);
        client.Keys = new MoveAxes(1);
        net.Run(2);
        for (int i = 0; i < 6; i++)
        {
            net.SetRunSpeed(client.Of, i % 2 == 0 ? 100 : 900);
            net.Run(1);
        }

        Assert.AreEqual(6, client.States.Count(state => state.Reason == MovementStateReason.ValuesChanged));
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed);
        AssertTogether(net, client, "after the snares");
    }

    [TestMethod]
    public void AWildPlayerWhoseSpeedChangesAllTheTimeStillEndsWhereTheServerHasIt()
    {
        using var net = new MovementNetWorld();
        var clients = Enumerable.Range(0, 3).Select(i => net.Connect(net.AddPlayer(100 + i, 75 + (i * 8), 50),
            new MovementNetWorld.Network { DelayMs = 90, JitterMs = 50, LossPercent = 5, Udp = i != 0 })).ToList();
        for (int i = 0; i < clients.Count; i++)
            PlayWildly(clients[i], 40 + i);
        var random = new Random(3);
        for (int i = 0; i < 80; i++)
        {
            net.Run(0.5);
            net.SetRunSpeed(clients[i % 3].Of, random.Next(50, 1500));
            if (i % 13 == 0)
                net.Root(clients[(i + 1) % 3].Of);
            if (i % 13 == 6)
                foreach (MovementNetWorld.Client client in clients)
                    net.Unroot(client.Of);
        }

        foreach (MovementNetWorld.Client client in clients)
            net.Unroot(client.Of);
        foreach (MovementNetWorld.Client client in clients)
            AssertTogether(net, client, "client " + client.Of.Identity.Instance);
        MovementMetricsReport metrics = net.Service.Metrics.Read();
        Assert.AreEqual(0, metrics.Missed, "every change was told; none had to be found out");
    }

    [TestMethod]
    public void ATeleportIsShownOnceAndKeysPressedBeforeItDoNotMoveTheCharacterThere()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 20), new MovementNetWorld.Network { DelayMs = 200 });
        net.Run(1.5);
        client.Keys = new MoveAxes(1);
        net.Run(2);
        client.Of.TeleportWithinPlayfield(new Vector3(20, 0, 150));
        client.Keys = default;
        net.Run(0.35);
        Assert.AreEqual(150.0, client.Of.Position.z, 1e-3, "steps made in the old place are not taken in the new one");
        net.Run(1);
        Assert.AreEqual(2, client.States.Count(state => state.Reason == MovementStateReason.Placed), "the beginning and the teleport");
        Assert.IsTrue(net.Service.Metrics.Read().CommandsFromOldPlacement > 0);
        client.Keys = new MoveAxes(1);
        net.Run(1.5);
        Assert.IsTrue(client.Of.Position.z > 153, "and it plays on from there");
        AssertTogether(net, client, "after the teleport");
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed);
    }

    /// <summary>A GM moves by the server's rules like anyone, and its .tp, here into the air, puts it where it asked.</summary>
    [TestMethod]
    public void AGmsTeleportCommandMovesItWithoutACorrection()
    {
        using var net = new MovementNetWorld();
        Player gm = net.AddPlayer(100, 50, 20);
        gm.Stats.Set(CharacterStat.GmLevel, 1, StatDetail.Base);
        MovementNetWorld.Client client = net.Connect(gm, new MovementNetWorld.Network { DelayMs = 200 });
        net.Run(1.5);
        client.Keys = new MoveAxes(1);
        net.Run(2);
        new TeleportCommand(
                new Lazy<PlayfieldManager>(() => throw new InvalidOperationException("the playfield is this one")),
                new GameDataStore(new StubLogger()))
            .Execute(new GmCommandContext(gm.Session!, gm,
                ["20", "15", "150", MovementNetWorld.PlayfieldId.ToString(System.Globalization.CultureInfo.InvariantCulture)]));
        client.Keys = default;
        net.Run(0.3);
        Assert.AreEqual(20.0, gm.Position.x, 1e-3);
        Assert.AreEqual(150.0, gm.Position.z, 1e-3);
        Assert.IsTrue(gm.Position.y > 5, "in the air");
        net.Run(4);
        Assert.AreEqual(0.0, gm.Position.y, 0.05, "it came down");
        client.Keys = new MoveAxes(1);
        net.Run(1.5);
        Assert.IsTrue(gm.Position.z > 153, "and it plays on from there");
        AssertTogether(net, client, "after the teleport");
        Assert.AreEqual(2, client.States.Count(state => state.Reason == MovementStateReason.Placed), "the beginning and the teleport");
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed);
    }

    [TestMethod]
    public void AFollowIsTheServersUntilAKeyIsPressed()
    {
        using var net = new MovementNetWorld();
        Player leader = net.AddPlayer(200, 50, 60);
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 30), new MovementNetWorld.Network { DelayMs = 100 });
        client.Keys = new MoveAxes(1);
        net.Run(1.5);
        client.Of.Motor.BeginFollow(leader);
        net.Run(3);
        Assert.IsNotNull(client.Of.Motor.FollowTarget, "a key held since before does not end it");
        Assert.IsTrue(client.Predictor!.ServerMoves);
        Assert.IsTrue(client.Others.ContainsKey(100), "its own character comes with the snapshots meanwhile");
        Assert.IsTrue(FlatDistance(client.Of.Position, leader.Position) < 12, "it came to the leader");

        client.Keys = default;
        net.Run(0.5);
        Assert.IsNotNull(client.Of.Motor.FollowTarget, "letting go of a key does not end it");
        client.Keys = new MoveAxes(-1);
        net.Run(0.5);
        Assert.IsNull(client.Of.Motor.FollowTarget, "pressing one does");
        Assert.IsFalse(client.Predictor.ServerMoves);
        AssertTogether(net, client, "after the follow");
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed);
    }

    /// <summary>
    /// While it follows, the server has the character's heading: a follower that stands and fights is turned to its target
    /// there. Left to its client, whose turn every snapshot takes back, it twitched for as long as the fight went on.
    /// </summary>
    [TestMethod]
    public void AFollowerWhoFightsIsTurnedToItsTarget()
    {
        using var net = new MovementNetWorld();
        Player leader = net.AddPlayer(200, 50, 33);
        NpcCharacter mob = net.AddNpc(300, 44, 30);
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 30), new MovementNetWorld.Network { DelayMs = 60 });
        MovementNetWorld.Client watcher = net.Connect(net.AddPlayer(101, 53, 30));
        net.Run(1);
        client.Of.Motor.BeginFollow(leader);
        net.Run(0.5);
        client.Of.SetFightingTarget(mob.Identity);
        net.Run(2.5);
        AssertDrawnFacing(-MathF.PI / 2f, "the target at its left");

        // The target walks round it.
        mob.Position = new Vector3(56, 0, 30);
        net.Run(2.5);
        AssertDrawnFacing(MathF.PI / 2f, "the target went to its right");
        Assert.IsNotNull(client.Of.Motor.FollowTarget, "fighting does not end the follow");
        Assert.AreEqual(50.0, client.Of.Position.x, 0.01, "it turned on the spot");
        Assert.AreEqual(30.0, client.Of.Position.z, 0.01);

        // The player takes the controls back: the heading is the client's again.
        client.Yaw = 0f;
        client.Keys = new MoveAxes(-1);
        net.Run(0.3);
        client.Keys = default;
        net.Run(2.5);
        Assert.IsNull(client.Of.Motor.FollowTarget);
        Assert.AreEqual(0f, client.Of.Motor.YawRadians, 0.01f, "the server does not turn a character its player has");
        AssertTogether(net, client, "after the follow");

        void AssertDrawnFacing(float yaw, string when)
        {
            Assert.IsTrue(client.Predictor!.ServerMoves, when);
            foreach (MovementNetWorld.Client viewer in new[] { client, watcher })
            {
                Assert.IsTrue(viewer.Others[100].TrySample(viewer.ViewTime, viewer.Setup!.ExtrapolationMs, out CharacterPose pose), when);
                Assert.AreEqual(0f, CharacterMotor.NormalizeRadians(pose.Yaw - yaw), 0.02f, when + ", as client " + viewer.Of.Identity.Instance + " draws it");
            }
        }
    }

    /// <summary>
    /// A flyer follows a flyer to wherever it goes, up, down and round corners, and is drawn looking the way it flies. The
    /// heading it had as the follow began was put back on its body every tick, and it flew that way instead.
    /// </summary>
    [TestMethod]
    [DataRow(false, DisplayName = "a client with the new movement")]
    [DataRow(true, DisplayName = "a client with the old movement")]
    public void AFlyerFollowsAFlyer(bool old)
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client leader = net.Connect(net.AddPlayer(200, 40, 60, 700));
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 40, 30, 700), new MovementNetWorld.Network { DelayMs = 60 }, old);
        net.Run(1);
        net.GiveWings(leader.Of);
        net.GiveWings(client.Of);
        net.Run(1);
        leader.Of.Motor.Warp(new Vector3(60, 30, 60));
        client.Of.Motor.Warp(new Vector3(40, 15, 30));
        net.Run(1);
        Assert.AreEqual(MovementState.Fly, client.Of.Motor.State);
        client.Of.Motor.BeginFollow(leader.Of);
        net.Run(5);
        AssertBehind("the leader hangs above and to the side");

        leader.Yaw = MathF.PI / 2f;
        leader.Pitch = -0.3f;
        leader.Keys = new MoveAxes(1);
        net.Run(2);
        leader.Yaw = 0f;
        leader.Pitch = 0.3f;
        net.Run(2);
        leader.Keys = default;
        net.Run(4);
        AssertBehind("the leader flew a corner, down and up");

        if (old)
            return;
        client.Yaw = 1f;
        client.Keys = new MoveAxes(1);
        net.Run(1);
        Assert.IsNull(client.Of.Motor.FollowTarget, "a key ends it");
        client.Keys = default;
        net.Run(1);
        AssertTogether(net, client, "after the follow");
        Assert.AreEqual(1f, client.Of.Motor.YawRadians, 0.01f, "the heading is the client's again");

        void AssertBehind(string when)
        {
            Assert.IsNotNull(client.Of.Motor.FollowTarget, when);
            Vector3 at = client.Of.Position, to = leader.Of.Position;
            double dx = to.x - at.x, dy = to.y - at.y, dz = to.z - at.z;
            double meters = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            Assert.IsTrue(meters < 4.6, when + ": it is " + meters + " m off, at " + at + ", the leader at " + to);
            Assert.IsTrue(leader.Others[100].TrySample(leader.ViewTime, leader.Setup!.ExtrapolationMs, out CharacterPose pose), when);
            Assert.AreEqual(0f, CharacterMotor.NormalizeRadians(pose.Yaw - MathF.Atan2((float)dx, (float)dz)), 0.35f, when + ": drawn facing the leader");
        }
    }

    /// <summary>
    /// A follower whose client no longer shows the one it follows does not run or turn after it: not when that one is out
    /// of range, not when it hid.
    /// </summary>
    [TestMethod]
    [DataRow(false, DisplayName = "it outran the follower")]
    [DataRow(true, DisplayName = "it went out of sight on the spot")]
    public void AFollowEndsWhenItsTargetIsGoneFromTheFollowersClient(bool hides)
    {
        using var net = new MovementNetWorld(edges: true);
        MovementNetWorld.Client leader = net.Connect(net.AddPlayer(200, 30, 20, runSpeed: 2500));
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 30, 12, runSpeed: 0), new MovementNetWorld.Network { DelayMs = 60 });
        MovementNetWorld.Client watcher = net.Connect(net.AddPlayer(101, 33, 14), old: true);
        MovementNetWorld.Client oldFollower = net.Connect(net.AddPlayer(102, 27, 12, runSpeed: 0), old: true);
        PlayfieldLocality locality = net.Playfield.GetRequiredService<PlayfieldLocality>();
        net.Run(1);
        client.Of.Motor.BeginFollow(leader.Of);
        oldFollower.Of.Motor.BeginFollow(leader.Of);
        leader.Keys = new MoveAxes(1);
        net.Run(1);
        Assert.IsNotNull(client.Of.Motor.FollowTarget, "it is still in sight");
        Assert.IsNotNull(oldFollower.Of.Motor.FollowTarget);
        Assert.IsTrue(client.Predictor!.ServerMoves);

        if (hides)
            locality.DespawnForObservers(leader.Of);
        for (int i = 0; i < 400 && locality.IsVisibleTo(leader.Of, client.Of); i++)
            net.Run(0.05);
        Assert.IsFalse(locality.IsVisibleTo(leader.Of, client.Of), "fixture: it is gone from the follower's client");
        net.Run(0.5);
        Assert.IsNull(client.Of.Motor.FollowTarget);
        Assert.IsFalse(client.Predictor.ServerMoves, "the player has the character back");
        Assert.IsTrue(watcher.Legacy.OfType<FollowTargetMessage>().Any(stop => stop.Unknown1 == 21 && stop.Identity.Instance == 100),
            "and clients that walk the follower themselves hear that it stopped");
        Assert.IsNull(oldFollower.Of.Motor.FollowTarget, "a client with the old movement stops too");
        Assert.IsTrue(oldFollower.Legacy.OfType<FollowTargetMessage>().Any(stop => stop.Unknown1 == 21 && stop.Identity.Instance == 102),
            "and is told so");
        double z = client.Of.Position.z, x = client.Of.Position.x;
        AORebirth.Core.Vector.Quaternion facing = client.Of.Rotation;
        leader.Yaw = 1.5f;
        net.Run(2);
        Assert.AreEqual(z, client.Of.Position.z, 0.001, "it stands");
        Assert.AreEqual(x, client.Of.Position.x, 0.001);
        Assert.AreEqual(facing.yf, client.Of.Rotation.yf, 0.001, "and does not turn after it");

        client.Keys = new MoveAxes(1);
        net.Run(1);
        client.Keys = default;
        net.Run(1);
        AssertTogether(net, client, "it plays on");
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed);
    }

    [TestMethod]
    public void AChangeOfModeTheServerRefusesIsPutBackOnTheClient()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 30));
        net.Run(1);
        client.Action = MovementAction.SwitchToFly;
        net.Run(1);
        Assert.AreEqual(MovementState.Run, client.Of.Motor.State);
        Assert.AreEqual(MovementState.Run, client.Body.Mode, "standing still it would otherwise never notice");
    }

    /// <summary>The rules lift a body as it takes off. Standing still that is all that moves it, and the server has it there too.</summary>
    [TestMethod]
    public void ATakeOffFromStandingLeavesTheClientWhereItIs()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 30), new MovementNetWorld.Network { DelayMs = 60 });
        net.Run(1);
        client.Of.Stats.Set(CharacterStat.IsVehicle, 1, StatDetail.Base);
        net.Run(1);
        client.Action = MovementAction.LeaveFly;
        net.Run(2);
        Assert.AreEqual(MovementState.Run, client.Of.Motor.State);
        Assert.AreEqual(0.0, client.Of.Position.y, 0.05);
        int states = client.States.Count;
        byte placement = client.Of.Movement!.Placement;
        // The first take-off was the server's, and its lift was told.
        double worst = client.WorstCorrection;
        Assert.AreEqual(0.5, worst, 0.05);

        client.Action = MovementAction.SwitchToFly;
        net.Run(2);
        Assert.AreEqual(MovementState.Fly, client.Of.Motor.State);
        Assert.AreEqual(0.5, client.Of.Position.y, 0.05);
        Assert.AreEqual(placement, client.Of.Movement!.Placement, "nothing put it there but its own take-off");
        Assert.AreEqual(states, client.States.Count, "and there is nothing to tell it");
        Assert.AreEqual(worst, client.WorstCorrection);
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed);
        Assert.IsTrue(client.Apart < 0.001, client.Apart + " m apart");
    }

    /// <summary>
    /// Quantum Wings (120499) cast on the run, and gone in flight: the client runs on into the air and comes down on the run,
    /// and nothing it did in the meantime is thrown away. Only the speed it no longer had is taken back at the end.
    /// </summary>
    [TestMethod]
    [DataRow(30)]
    [DataRow(150)]
    public void WingsThatComeOrGoOnTheWayThrowNobodyBack(double delay)
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 30, 20, 700), new MovementNetWorld.Network { DelayMs = delay });
        net.Run(1);
        client.Keys = new MoveAxes(1);
        net.Run(1);
        byte placement = client.Of.Movement!.Placement;
        double back = 0.0, last = client.Body.Position.Z;
        void Watch()
        {
            back = Math.Max(back, last - client.Body.Position.Z);
            last = client.Body.Position.Z;
        }

        float run = client.Of.Motor.Vehicle.MaxVel;
        net.GiveWings(client.Of);
        net.Run(1.5, Watch);
        float fly = client.Of.Motor.Vehicle.MaxVel;
        Assert.AreEqual(MovementState.Fly, client.Of.Motor.State);
        Assert.AreEqual(MovementState.Fly, client.Body.Mode);
        Assert.IsTrue(back < 0.05, "thrown back " + back + " m as it took off");
        Assert.AreEqual(0.5, client.Of.Position.y, 0.05, "off the ground");
        Assert.AreEqual(0.5, client.Body.Position.Y, 0.05);

        net.TakeWings(client.Of);
        net.Run(1.5, Watch);
        Assert.AreEqual(MovementState.Run, client.Of.Motor.State);
        Assert.AreEqual(0.0, client.Of.Position.y, 0.05);
        Assert.AreEqual(placement, client.Of.Movement!.Placement, "nobody put it anywhere");
        // The way there and back, and the two ticks it waits for on the way.
        double tooFar = (fly - run) * ((2.0 * delay / 1000.0) + 0.0625);
        Assert.IsTrue(back <= tooFar + 0.05, "thrown back " + back + " m as it landed, for " + tooFar + " m too far");

        client.Keys = default;
        net.Run(1);
        Assert.AreEqual(client.Of.Position.z, client.Body.Position.Z, 0.01);
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed);
    }

    /// <summary>Every buff that comes or goes works the stats out anew. A climb or dive goes on through it as if nothing was.</summary>
    [TestMethod]
    [DataRow(1.3f)]
    [DataRow(0.4f)]
    [DataRow(-1.3f)]
    public void BuffsThatComeAndGoDoNotHoldAFlyerBack(float pitch)
    {
        static (double Way, double Back) Fly(float pitch, bool buffs)
        {
            using var net = new MovementNetWorld();
            MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 30, 20, 700), new MovementNetWorld.Network { DelayMs = 80 });
            net.Run(1);
            net.GiveWings(client.Of);
            client.Keys = new MoveAxes(1);
            client.Pitch = 1.3f;
            net.Run(5);
            client.Pitch = pitch;
            net.Run(1);
            double from = client.Of.Position.y, back = 0.0, last = client.Body.Position.Y;
            for (int i = 0; i < 12; i++)
            {
                if (buffs)
                    client.Of.Rebase();
                net.Run(0.25, () =>
                {
                    back += Math.Max(0.0, (last - client.Body.Position.Y) * Math.Sign(pitch));
                    last = client.Body.Position.Y;
                });
            }

            Assert.AreEqual(MovementState.Fly, client.Of.Motor.State);
            Assert.AreEqual(0, net.Service.Metrics.Read().Missed);
            return (Math.Abs(client.Of.Position.y - from), back);
        }

        (double way, _) = Fly(pitch, buffs: false);
        (double withBuffs, double back) = Fly(pitch, buffs: true);
        Assert.IsTrue(way > 5.0, "it climbs or dives: " + way);
        Assert.AreEqual(way, withBuffs, way * 0.02);
        Assert.IsTrue(back < 0.05, "pulled back " + back + " m on its way");
    }

    [TestMethod]
    public void AShortSilenceCostsNothingAndALongOneOnlyWhatIsTooOld()
    {
        using var net = new MovementNetWorld();
        var network = new MovementNetWorld.Network { DelayMs = 60 };
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 20), network);
        net.Run(3);
        client.Keys = new MoveAxes(1);
        net.Run(1);
        network.SilentUntilMs = net.NowMs + 1200;
        net.Run(3);
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed, "a stall of more than a second is made up whole");
        Assert.AreEqual(0.0, client.WorstCorrection);

        network.SilentUntilMs = net.NowMs + 3500;
        net.Run(6);
        Assert.IsTrue(net.Service.Metrics.Read().CommandsWithoutTime > 0, "past two seconds the oldest steps are lost");
        AssertTogether(net, client, "after the long silence");
    }

    /// <summary>A hitch just as it starts to run: its time standing, which it sends in lots, does not use up what it may catch up.</summary>
    [TestMethod]
    [DataRow(0.1)]
    [DataRow(0.45)]
    [DataRow(0.8)]
    public void AStallAsAPlayerStartsToRunIsMadeUp(double stoodSincePacket)
    {
        using var net = new MovementNetWorld();
        var network = new MovementNetWorld.Network { DelayMs = 60 };
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 20), network);
        net.Run(4 + stoodSincePacket);
        client.Keys = new MoveAxes(1);
        network.SilentUntilMs = net.NowMs + 800;
        net.Run(3);
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed);
        Assert.AreEqual(0, net.Service.Metrics.Read().CommandsWithoutTime);
        Assert.AreEqual(0.0, client.WorstCorrection);
        AssertTogether(net, client, "after the stall");
    }

    [TestMethod]
    public void AClientWhoseClockRunsFastIsSlowedNotPulledBack()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 20), new MovementNetWorld.Network { DelayMs = 40, JitterMs = 10 });
        client.ClockRate = 1.004;
        var random = new Random(1);
        client.BeforeStep = () =>
        {
            if (random.Next(30) == 0)
                client.Yaw = (float)(random.NextDouble() * 6.28);
            client.Keys = new MoveAxes(1);
        };
        net.Run(180);
        MovementMetricsReport metrics = net.Service.Metrics.Read();
        Assert.AreEqual(0, metrics.Missed);
        Assert.AreEqual(0, metrics.CommandsWithoutTime);
        AssertTogether(net, client, "after three minutes");
    }

    /// <summary>What a ClientHello's version is worth: the new movement, and no other for one this server does not know.</summary>
    [TestMethod]
    [DataRow(1, false, DisplayName = "today's client")]
    [DataRow(2, true, DisplayName = "one with the new movement")]
    [DataRow(3, false, DisplayName = "one from the future")]
    [DataRow(0, false)]
    [DataRow(-1, false)]
    [DataRow(int.MaxValue, false)]
    public void TheClientsHelloSaysWhetherItHasTheNewMovement(int version, bool has)
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 20), old: true);
        net.Run(1);
        Assert.IsNull(client.Setup, "nothing is sent that it did not ask for");
        client.Of.EnterOnline(client);
        client.Hello(version);
        net.Run(1);
        Assert.AreEqual(has, client.Setup != null);
        Assert.AreEqual(has, client.Of.Movement is { Decides: true });
        Assert.AreEqual(has, client.Snapshots.Count > 0);

        if (!has)
        {
            client.Move(MovementAction.ForwardStart, 50, 0, 20);
            net.Run(1);
            Assert.IsTrue(client.Of.Position.z > 21, "it runs by its own moves as before");
        }
    }

    /// <summary>A respawn rebuilds the client's character on the same connection: it says hello again and begins again.</summary>
    [TestMethod]
    public void AClientThatSaysHelloAgainStartsOver()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 20));
        net.Run(1);
        client.Keys = new MoveAxes(1);
        net.Run(1);
        MovementSetupMessage first = client.Setup!;
        MovementPredictor predictor = client.Predictor!;
        client.Hello(ClientHelloMessage.MovementVersion);
        net.Run(2);
        Assert.AreNotSame(first, client.Setup);
        Assert.AreNotSame(predictor, client.Predictor);
        double before = client.Of.Position.z;
        net.Run(1);
        Assert.IsTrue(client.Of.Position.z > before + 2, "and runs on");
        AssertTogether(net, client, "after the second hello");

        // Nobody leaves the server's movement by saying they are an old client after all.
        client.Hello(ClientHelloMessage.FirstVersion);
        net.Run(1);
        Assert.IsTrue(client.Of.Movement is { Decides: true });
    }

    [TestMethod]
    public void TheModeCanBeChangedWhilePeoplePlay()
    {
        using var net = new MovementNetWorld(ZoneEngine_New.Core.Configuration.GameplayMovementMode.Legacy);
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 50, 20));
        net.Run(1);
        Assert.AreEqual(MovementMode.Legacy, client.Setup!.Mode);
        Assert.IsFalse(client.Of.Movement!.Decides);

        net.Service.SetMode(MovementNetWorld.PlayfieldId, MovementMode.Authoritative);
        net.Run(1);
        client.Keys = new MoveAxes(1);
        net.Run(2);
        Assert.AreEqual(MovementMode.Authoritative, client.Setup.Mode);
        Assert.IsTrue(client.Of.Position.z > 25);
        AssertTogether(net, client, "authoritative");

        net.Service.SetMode(MovementNetWorld.PlayfieldId, null);
        net.Run(1);
        Assert.AreEqual(MovementMode.Legacy, client.Setup.Mode);
        Assert.AreEqual(0, net.Service.Metrics.Read().Missed);
        net.Service.SetMode(0, MovementMode.Authoritative);
        net.Run(1);
        client.Keys = new MoveAxes(-1);
        double before = client.Of.Position.z;
        net.Run(2);
        Assert.IsTrue(client.Of.Position.z < before - 3, "and back again on the same connection");
        AssertTogether(net, client, "the second time");
    }

    [TestMethod]
    public void AStateReadBackAndRestoredStepsOnExactlyAsTheBodyItCameFrom()
    {
        using var net = new MovementNetWorld();
        MovementNetWorld.Client client = net.Connect(net.AddPlayer(100, 75, 50));
        PlayWildly(client, 77);
        var copy = new MovementNetWorld.ClientBody(net);
        int steps = 0;
        for (int i = 0; i < 40; i++)
        {
            net.Run(0.37);
            copy.Restore(client.Body.Capture(), client.Of.Motor.CommandValues);
            var original = new MovementNetWorld.ClientBody(net);
            original.Restore(client.Body.Capture(), client.Of.Motor.CommandValues);
            for (int n = 0; n < 40; n++, steps++)
            {
                var command = new MoveCommand { Axes = new MoveAxes(1, n % 3 - 1), Yaw = (ushort)(n * 900), Jump = n == 5 };
                copy.Step(command, again: false);
                original.Step(command, again: true);
                if (n % 7 == 0)
                    copy.Restore(copy.Capture(), client.Of.Motor.CommandValues);
                Assert.AreEqual(original.Position.X, copy.Position.X);
                Assert.AreEqual(original.Position.Y, copy.Position.Y);
                Assert.AreEqual(original.Position.Z, copy.Position.Z);
            }
        }

        Assert.AreEqual(1600, steps);
    }
}
