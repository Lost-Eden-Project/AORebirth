namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Core.GameData;
using AORebirth.World.Collision;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests.Dungeons;
using ZoneEngine_New.Core.WorldSimulation;

using MovementAction = ZoneEngine_New.Core.Movement.MovementAction;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #865: in the Alien Mothership a player killed the boss "from the floor below" after riding the lift up to it and
/// back down. A stacked dungeon's floors stand straight above each other and are joined only by lifts, and the client
/// move checks measured only the horizontal travel and the floor at the reported height, so a client position on another
/// floor at the lift's own spot (a modified client, or a position from before the ride arriving after it) was taken:
/// the server then held the player on a floor the player's client had left. A client move may no longer change floor;
/// only the server does that (the lift's warp). Driven through the CharDCMove handler as the engine runs it.
/// </summary>
[TestClass]
public sealed class DungeonFloorCrossingTests
{
    /// <summary>Where a lift lands on the lower floor, and where its twin lands on the floor above (128 units up).</summary>
    static readonly Vector3 LowerLanding = new(238.8, 8.0, 178.2);

    static readonly Vector3 UpperLanding = new(237.8, 136.0, 175.2);

    /// <summary>Three floors 128 apart as the Mothership places them: each room box starts 1 below its floor's level.</summary>
    static DungeonFloorBands Stacked() => DungeonFloorBands.FromRooms(128f, [(0, 7f), (0, 7f), (1, 135f), (1, 135f), (2, 263f)])!;

    [TestMethod]
    public void AClientMoveOntoTheFloorAboveIsRefusedAndPulledBack()
    {
        var rig = new Rig(Stacked(), LowerLanding);

        rig.Move(UpperLanding);

        AssertAt(LowerLanding, rig.Player.Position, "the server keeps the player on the lower floor");
        Assert.AreEqual(ClientMoveRefusal.Floor, rig.Player.Motor.CorrectionRefusal);
        Assert.AreEqual(1, rig.Session.Teleports.Count, "the client is pulled back to the server's position");
        AssertAt(LowerLanding, rig.Session.Teleports[0], "pulled back to where the server holds it");
    }

    [TestMethod]
    public void AClientMoveOntoTheFloorBelowIsRefused()
    {
        var rig = new Rig(Stacked(), UpperLanding);

        rig.Move(LowerLanding);

        AssertAt(UpperLanding, rig.Player.Position, "the server keeps the player on the floor above");
        Assert.AreEqual(ClientMoveRefusal.Floor, rig.Player.Motor.CorrectionRefusal);
    }

    [TestMethod]
    public void AClientMoveUpTheShaftOrAboveTheTopFloorIsRefused()
    {
        var rig = new Rig(Stacked(), LowerLanding);

        rig.Move(new Vector3(LowerLanding.x, 115, LowerLanding.z));
        AssertAt(LowerLanding, rig.Player.Position, "most of the way up the shaft is the next floor's storey");

        rig.Player.Motor.Warp(UpperLanding);
        rig.Player.Motor.Warp(new Vector3(UpperLanding.x, 264, UpperLanding.z));
        var sky = new Vector3(UpperLanding.x, 1000, UpperLanding.z);
        rig.Move(sky);
        Assert.AreEqual(264, rig.Player.Position.y, 0.01, "above the top floor is no floor at all");
    }

    [TestMethod]
    public void WalkingAndJumpingOnTheSameFloorAreTaken()
    {
        var rig = new Rig(Stacked(), LowerLanding);

        var stairTop = new Vector3(LowerLanding.x + 3, LowerLanding.y + 2.5, LowerLanding.z + 1);
        rig.Move(stairTop);
        AssertAt(stairTop, rig.Player.Position, "a move on the same floor is taken");

        // The Mothership hangar of floor 0 reaches 101: high in it is still floor 0.
        var hangarDeck = new Vector3(stairTop.x + 2, 90, stairTop.z);
        rig.Player.Motor.Warp(new Vector3(hangarDeck.x, 89, hangarDeck.z));
        rig.Move(hangarDeck);
        AssertAt(hangarDeck, rig.Player.Position, "anywhere in a floor's own rooms is that floor");
        Assert.AreEqual(0, rig.Session.Teleports.Count, "nothing on the player's own floor is pulled back");
    }

    /// <summary>
    /// The reported sequence: up the lift to the boss, back down, stand still. A move the client sent from the boss floor
    /// that reaches the server after the ride down used to put the player back on the boss floor while the client stood
    /// below. It is refused; the player stays where the lift put it, and moving on the lower floor is taken.
    /// </summary>
    [TestMethod]
    public void Bug865_AMoveFromTheBossFloorArrivingAfterTheRideDownIsRefused()
    {
        var rig = new Rig(Stacked(), LowerLanding);

        rig.Player.TeleportWithinPlayfield(UpperLanding);
        AssertAt(UpperLanding, rig.Player.Position, "the lift takes the player up to the boss floor");
        rig.Player.TeleportWithinPlayfield(LowerLanding);
        AssertAt(LowerLanding, rig.Player.Position, "and back down");

        rig.Move(new Vector3(UpperLanding.x + 0.5, UpperLanding.y, UpperLanding.z));
        AssertAt(LowerLanding, rig.Player.Position, "a position from the boss floor no longer puts the player back up there");
        Assert.AreEqual(ClientMoveRefusal.Floor, rig.Player.Motor.CorrectionRefusal);

        var step = new Vector3(LowerLanding.x + 1, LowerLanding.y, LowerLanding.z - 1);
        rig.Move(step);
        AssertAt(step, rig.Player.Position, "moving on the floor the lift put the player on is taken");
    }

    [TestMethod]
    public void TheLiftStillChangesFloor()
    {
        var rig = new Rig(Stacked(), LowerLanding);

        rig.Player.TeleportWithinPlayfield(UpperLanding);
        var step = new Vector3(UpperLanding.x + 2, UpperLanding.y, UpperLanding.z + 1);
        rig.Move(step);

        AssertAt(step, rig.Player.Position, "after the ride the player moves about the new floor");
        Assert.AreEqual(1, rig.Session.Teleports.Count, "the ride itself, and no pull-back");
    }

    [TestMethod]
    public void AGameMasterIsJudgedToo()
    {
        var rig = new Rig(Stacked(), LowerLanding);
        rig.Player.Stats.Set(CharacterStat.GmLevel, 1);

        rig.Move(UpperLanding);

        AssertAt(LowerLanding, rig.Player.Position, "a GM is held to its floor like any player");

        rig.Player.TeleportWithinPlayfield(UpperLanding);
        rig.Move(UpperLanding);
        AssertAt(UpperLanding, rig.Player.Position, "a teleport (.tp) takes it there");
    }

    [TestMethod]
    public void WithoutStackedFloorsNothingChanges()
    {
        Assert.IsNull(DungeonFloorBands.FromRooms(128f, [(0, 7f), (0, 135f)]), "one floor has no storeys");
        Assert.IsNull(DungeonFloorBands.FromRooms(0f, [(0, 7f), (1, 7f)]), "FloorHeight 0 lays floors side by side");
        var rig = new Rig(bands: null, LowerLanding);

        rig.Move(UpperLanding);

        AssertAt(UpperLanding, rig.Player.Position, "a playfield without stacked floors keeps the existing checks only");
    }

    [TestMethod]
    public void ARoomSetLowerStillBelongsToItsFloor()
    {
        // Mothership QL 215 seed 1: floor 2's room 28 is set 6.4 below the floor's other rooms (box from 256.6).
        DungeonFloorBands bands = DungeonFloorBands.FromRooms(128f,
            [(0, 7f), (0, 7f), (1, 135f), (1, 135f), (2, 263f), (2, 256.6f), (3, 391f)])!;
        Assert.IsTrue(bands.TryGetFloor(258f, out int floor) && floor == 2, "the lower room is floor 2");
        Assert.IsTrue(bands.TryGetFloor(101f, out floor) && floor == 0, "the top of floor 0's hangar is floor 0");
        Assert.IsTrue(bands.TryGetFloor(8f, out floor) && floor == 0);
        Assert.IsTrue(bands.TryGetFloor(392f, out floor) && floor == 3);

        var level = new Vector3(100, 264, 100);
        var rig = new Rig(bands, level);
        var down = new Vector3(103, 258, 101);
        rig.Move(down);
        AssertAt(down, rig.Player.Position, "walking into the lower room of the same floor is taken");
    }

    /// <summary>
    /// The Mothership's own layouts: every lift joins two different floors, each landing lies in its own floor's band
    /// and not in the other's. Needs the private GameData (AO_REBIRTH_GAMEDATA_PATH).
    /// </summary>
    [TestMethod]
    public void EveryMothershipLiftJoinsTwoDifferentFloorsByBand()
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !File.Exists(Path.Combine(root, "Missions", "Missions.json")))
        {
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (Missions.json, Dungeons).");
            return;
        }

        var data = new GameDataStore(new StubLogger(), null, root);
        var generator = new DungeonLayoutGenerator(data, new StubLogger());
        if (!generator.IsAvailable || generator.Mission("alienMothership") is not { } mothership)
        {
            Assert.Inconclusive("The dungeon generator or the alienMothership mission is unavailable in this GameData.");
            return;
        }

        int lifts = 0;
        foreach (int quality in new[] { 60, 215 })
        {
            ResolvedDungeon resolved = generator.Resolve(mothership.Dungeon, quality, out string? problem)
                ?? throw new AssertFailedException(problem ?? "The Mothership dungeon does not resolve.");
            for (int seed = 1; seed <= 3; seed++)
            {
                var parameters = new QuestDungeonParameters { Seed = seed, Quality = quality, EntranceInstance = unchecked((int)0xC00010F4) };
                Assert.IsTrue(generator.ConfigureNewDungeon(parameters, resolved, tokenReward: false, playerSide: 0, out problem), problem);
                Assert.IsTrue(generator.TryGenerate(parameters, out DungeonLayout layout));
                DungeonWorldLayout dungeon = DungeonCollisionBuilder.BuildLayout(root, layout.Generator);
                DungeonFloorBands bands = DungeonFloorBands.TryCreate(dungeon, layout.Generator)
                    ?? throw new AssertFailedException("QL " + quality + " seed " + seed + ": a team Mothership has stacked floors.");
                foreach (AORebirth.DungeonGenerator.DungeonFloorTransition lift in layout.FloorTransitions)
                {
                    Assert.IsTrue(bands.TryGetFloor(lift.From.Position.Y, out int from), "a lift's lower end is on one floor");
                    Assert.IsTrue(bands.TryGetFloor(lift.To.Position.Y, out int to), "a lift's upper end is on one floor");
                    Assert.AreEqual((int)layout.Generator.Rooms[lift.From.RoomIndex].Floor, from, "the lower landing is its room's floor");
                    Assert.AreEqual((int)layout.Generator.Rooms[lift.To.RoomIndex].Floor, to, "the upper landing is its room's floor");
                    Assert.AreNotEqual(from, to, "a lift changes floor");
                    Assert.IsFalse(bands.Holds(from, lift.To.Position.Y), "the far landing is not on the near landing's floor");
                    lifts++;
                }
            }
        }

        Assert.IsTrue(lifts > 0, "No Mothership layout had a lift.");
    }

    static void AssertAt(Vector3 expected, Vector3 actual, string because)
    {
        Assert.AreEqual(expected.x, actual.x, 0.01, because);
        Assert.AreEqual(expected.y, actual.y, 0.01, because);
        Assert.AreEqual(expected.z, actual.z, 0.01, because);
    }

    /// <summary>A player in play in a quest dungeon with the given floor bands, without collision.</summary>
    sealed class Rig
    {
        const int PlayfieldId = 0x0FF00865;

        internal readonly Session Session = new();
        internal readonly Player Player;
        readonly CharDCMoveMessageHandler _moves = new();

        internal Rig(DungeonFloorBands? bands, Vector3 at)
        {
            var registry = new DynelRegistry();
            var locality = new PlayfieldLocality(PlayfieldId, null);
            ServiceProvider services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton(locality)
                .AddSingleton(new WorldSimulationAccess())
                .BuildServiceProvider();
            var playfield = (QuestDungeonPlayfield)RuntimeHelpers.GetUninitializedObject(typeof(QuestDungeonPlayfield));
            Set(typeof(Playfield), playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = PlayfieldId });
            Set(typeof(Playfield), playfield, "_serviceProvider", services);
            Set(typeof(Playfield), playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(typeof(Playfield), playfield, "_lifecycleSync", new System.Threading.Lock());
            playfield.FloorBands = bands;

            var items = new StubItemBuilder();
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 8650 }, new StubLogger(), items)
            {
                FirstName = "Climber"
            };
            Player.Inventory.Apply(new CharacterHydrationResult(), 8650, items);
            Player.Stats.Set(CharacterStat.Level, 60);
            Player.Playfield = playfield;
            Player.EnterOnline(Session);
            Player.MarkClientInPlay(DateTime.UtcNow);
            registry.Register(Player);
            locality.RegisterDynel(Player);
            Player.Motor.Warp(at);
        }

        /// <summary>A running client reports <paramref name="to"/>: only a moving client's position counts.</summary>
        internal void Move(Vector3 to)
        {
            Send(Player.Position, MovementAction.ForwardStart);
            Send(to, MovementAction.Update);
        }

        void Send(Vector3 to, MovementAction action) => _moves.Handle(
            new CharDCMoveMessage
            {
                Identity = Player.Identity,
                MoveType = (LostEden.Protocol.GameData.MovementAction)(byte)action,
                Position = new LostEden.Protocol.GameData.Vector3 { X = to.xf, Y = to.yf, Z = to.zf },
                Heading = new LostEden.Protocol.GameData.Quaternion
                {
                    X = (float)Player.Rotation.x, Y = (float)Player.Rotation.y, Z = (float)Player.Rotation.z, W = (float)Player.Rotation.w
                }
            },
            Session);

        static void Set(Type type, object target, string field, object value)
            => (type.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingFieldException(type.Name, field)).SetValue(target, value);
    }

    sealed class Session : IZoneSession
    {
        internal readonly List<Vector3> Teleports = new();
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void SendIntrazoneTeleport(Vector3 landing, AORebirth.Core.Vector.Quaternion heading, int destinationKey)
            => Teleports.Add(new Vector3(landing.x, landing.y, landing.z));
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }
}
