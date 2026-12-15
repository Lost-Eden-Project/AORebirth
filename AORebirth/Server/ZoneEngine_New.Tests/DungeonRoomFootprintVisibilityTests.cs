namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;

using AORebirth.Core.GameData;
using AORebirth.DungeonGenerator;
using AORebirth.World.Collision;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;

using NVector3 = System.Numerics.Vector3;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Request #151 (bug #1048): a monster in the dungeon room a player stands in must reach that player's client, also
/// when the player came in from a bigger room (an L-shaped main hall) whose box takes in the whole room. The player's
/// cell follows the room whose own floor tiles it stands on, not the hall's box.
/// </summary>
[TestClass]
public sealed class DungeonRoomFootprintVisibilityTests
{
    const int PlayfieldId = 0x0FF00151;
    const int Hall = 0;
    const int SideRoom = 5;

    [TestMethod]
    public void PlayerWalkingFromTheHallIntoASideRoomInsideItsBoxSeesTheMonstersThere()
    {
        var (locality, player, session) = Rig(new Vector3(5f, 0.5f, 5f));
        Assert.AreEqual(Hall, player.Cell!.Id, "the player starts on the hall's floor");

        // The side room is out of reach from the hall by door links: from the hall nothing in it is sent.
        var reach = new List<int>();
        locality.Grid.CollectNeighbors(Hall, 2, reach);
        Assert.IsFalse(reach.Contains(SideRoom), "the rig no longer puts the side room out of the hall's sight");

        var monster = new Mob(1674883, new Vector3(16f, 0.5f, 16f));
        locality.RegisterDynel(monster);
        Assert.AreEqual(SideRoom, monster.Cell!.Id, "a spawn on the side room's floor is in the side room");

        // Walk across the hall's floor, then into the side room, which lies wholly inside the hall's box.
        Walk(locality, player, new Vector3(5f, 0.5f, 9f));
        Assert.AreEqual(Hall, player.Cell!.Id);
        Walk(locality, player, new Vector3(14f, 0.5f, 13f));

        Assert.AreEqual(SideRoom, player.Cell!.Id, "standing on the side room's floor, the player is in the side room");
        Assert.IsTrue(locality.IsVisibleTo(monster, player), "the monster in the player's room must be sent to the player");
        Assert.IsTrue(session.Bodies.Any(body => ReferenceEquals(body, monster.Body)), "the monster's spawn reached the client");
    }

    [TestMethod]
    public void MonsterSpawnedInTheSideRoomAfterThePlayerWalkedInReachesThePlayer()
    {
        var (locality, player, session) = Rig(new Vector3(5f, 0.5f, 5f));
        Walk(locality, player, new Vector3(15f, 0.5f, 15f));
        Assert.AreEqual(SideRoom, player.Cell!.Id);

        // As .spawn at the GM's own position: three monsters at the player's feet.
        var spawned = new[]
        {
            new Mob(1674883, new Vector3(15.2f, 0.5f, 15.1f)),
            new Mob(1674902, new Vector3(15.5f, 0.5f, 16.0f)),
            new Mob(1675022, new Vector3(16.2f, 0.5f, 15.8f))
        };
        foreach (Mob mob in spawned)
        {
            locality.RegisterDynel(mob);
            Assert.IsTrue(locality.IsVisibleTo(mob, player), "monster " + mob.Identity.Instance + " was not sent");
        }

        Assert.AreEqual(3, session.Bodies.Count(body => spawned.Any(mob => ReferenceEquals(mob.Body, body))));
    }

    [TestMethod]
    public void RoomKeepsThePlayerOffEveryRoomsTilesAndLetsGoOnTheHallsFloor()
    {
        var (locality, player, _) = Rig(new Vector3(5f, 0.5f, 5f));
        Walk(locality, player, new Vector3(15f, 0.5f, 15f));
        Assert.AreEqual(SideRoom, player.Cell!.Id);

        // On the side room's one floorless tile (a pillar's spot), on no room's tiles: the side room keeps the player.
        Walk(locality, player, new Vector3(19f, 0.5f, 19f));
        Assert.AreEqual(SideRoom, player.Cell!.Id, "off every room's tiles the room the player was in keeps it");

        // Back on the hall's own floor: the hall again.
        Walk(locality, player, new Vector3(15f, 0.5f, 5f));
        Assert.AreEqual(Hall, player.Cell!.Id);
    }

    /// <summary>
    /// The live repro against the runtime GameData (AO_REBIRTH_GAMEDATA_PATH): mission D173010327's layout (style 324,
    /// seed 1341663261, 19 rooms). A player who reached item room 18 still in main hall 1's cell (whose box holds all of
    /// room 18, 3 door links away) is put in room 18, and the three leets spawned at the GM's feet reach the client.
    /// </summary>
    [TestMethod]
    public void LiveRepro_ItemRoomInsideTheMainHallsBoxIsThePlayersRoom()
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !DungeonStyleCatalog.TryLoad(root, 324, out _))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (style 324 rooms).");

        DungeonGenerationResult generated = new DungeonGenerator(root!).Generate(new DungeonGenerationRequest
        {
            StyleId = 324, Seed = 1341663261, FloorCount = 1, FloorSize = 3, UseFloorTransitions = true,
            BuildingInstance = -1073282337, Layout = DungeonLayoutKind.Planned
        });
        DungeonWorldLayout layout = DungeonCollisionBuilder.BuildLayout(root!, generated.Generator);
        DungeonRoomBounds mainHall = layout.Rooms.Single(room => room.Index == 1);
        DungeonRoomBounds itemRoom = layout.Rooms.Single(room => room.Index == 18);
        Assert.AreEqual(new NVector3(10, 4, 10), mainHall.Min, "the layout is no longer the reported one");
        Assert.AreEqual(new NVector3(70, 4, 30), itemRoom.Min, "the layout is no longer the reported one");

        var locality = new PlayfieldLocality(PlayfieldId, null);
        locality.ApplyDungeonRooms(layout);
        var player = TestWorld.CreatePlayer(1817);
        var session = new RecordingSession();
        player.Session = session;
        session.BindPlayer(player);
        player.Position = new Vector3(74.5f, 5.01f, 40f);
        locality.RegisterDynel(player, 1);
        locality.ActivatePlayerVisibility(player);

        var leets = new[]
        {
            new Mob(1674883, new Vector3(74.261696f, 5.01f, 42.5017f)),
            new Mob(1674902, new Vector3(74.52829f, 5.01f, 43.453697f)),
            new Mob(1675022, new Vector3(75.240616f, 5.01f, 43.217724f))
        };
        foreach (Mob leet in leets)
        {
            locality.RegisterDynel(leet);
            Assert.AreEqual(18, leet.Cell!.Id);
        }

        Walk(locality, player, new Vector3(74.6f, 5.01f, 41f));

        Assert.AreEqual(18, player.Cell!.Id, "standing in item room 18, the player is in room 18, not main hall 1");
        foreach (Mob leet in leets)
            Assert.IsTrue(locality.IsVisibleTo(leet, player), "leet " + leet.Identity.Instance + " was not sent");
    }

    static void Walk(PlayfieldLocality locality, Player player, Vector3 to)
    {
        player.Position = to;
        locality.Tick(0.1);
    }

    /// <summary>
    /// Style tile map 40 x 20 tiles of 2 m. The hall (rect x 0-20, z 0-10) is an L: a strip along low z and a column
    /// along high x; placed at (20, 0, 10) its box is x 0-40, z 0-20 and its floor leaves the corner x 0-30, z 10-20
    /// empty. The side room (rect x 25-30, z 0-5, floor but for its far corner tile) is placed in that corner, x 10-20,
    /// z 10-20, its floorless tile at x 18-20, z 18-20. Doors: hall -
    /// 1 - 2 - 3 - side room, with rooms 1-3 far away, so the side room is beyond the hall's sight by links.
    /// </summary>
    static (PlayfieldLocality Locality, Player Player, RecordingSession Session) Rig(Vector3 playerAt)
    {
        const int mapWidth = 40, mapHeight = 20;
        var dcga = new byte[mapWidth * mapHeight];
        for (int z = 0; z < 10; z++)
        {
            for (int x = 0; x < 20; x++)
            {
                if (z < 5 || x >= 15)
                    dcga[(z * mapWidth) + x] = 10;
            }
        }

        for (int z = 0; z < 5; z++)
        {
            for (int x = 25; x < 30; x++)
            {
                if (x != 29 || z != 4)
                    dcga[(z * mapWidth) + x] = 5;
            }
        }

        var hallTemplate = new StyleRoomTemplate(53, 0, 0, 20, 10, NVector3.Zero);
        var sideTemplate = new StyleRoomTemplate(33, 25, 0, 30, 5, NVector3.Zero);
        var rooms = new List<DungeonRoomBounds>
        {
            DungeonRoomBounds.FromPlaced(Hall, hallTemplate, new NVector3(20, 0, 10), 0, 2f, 64f, dcga, mapWidth, mapHeight),
            new(1, new NVector3(200, -1, 0), new NVector3(220, 63, 20)),
            new(2, new NVector3(220, -1, 0), new NVector3(240, 63, 20)),
            new(3, new NVector3(240, -1, 0), new NVector3(260, 63, 20)),
            DungeonRoomBounds.FromPlaced(SideRoom, sideTemplate, new NVector3(16, 0, 16), 0, 2f, 64f, dcga, mapWidth, mapHeight)
        };
        Assert.IsTrue(rooms[0].HasFootprint && rooms[4].HasFootprint);
        Assert.AreEqual(new NVector3(0, -1, 0), rooms[0].Min);
        Assert.AreEqual(new NVector3(40, 64, 20), rooms[0].Max);
        Assert.AreEqual(new NVector3(10, -1, 10), rooms[4].Min);
        Assert.AreEqual(new NVector3(20, 64, 20), rooms[4].Max);

        var links = DungeonWorldLayout.SymmetricLinks(new[]
        {
            new KeyValuePair<int, IReadOnlyList<int>>(Hall, new[] { 1 }),
            new KeyValuePair<int, IReadOnlyList<int>>(1, new[] { 2 }),
            new KeyValuePair<int, IReadOnlyList<int>>(2, new[] { 3 }),
            new KeyValuePair<int, IReadOnlyList<int>>(3, new[] { SideRoom })
        });
        var layout = new DungeonWorldLayout(
            new PlayfieldCollisionSet(PlayfieldId, Array.Empty<CollisionTriangleMesh>(), null), rooms, roomLinks: links);
        var locality = new PlayfieldLocality(PlayfieldId, null);
        locality.ApplyDungeonRooms(layout);

        var player = TestWorld.CreatePlayer(1817);
        var session = new RecordingSession();
        player.Session = session;
        session.BindPlayer(player);
        player.Position = playerAt;
        locality.RegisterDynel(player);
        locality.ActivatePlayerVisibility(player);
        return (locality, player, session);
    }

    sealed class Mob : Dynel
    {
        public Mob(int instance, Vector3 at)
            : base(new Identity { Type = IdentityType.SimpleChar, Instance = instance })
            => Position = at;

        internal MessageBody Body { get; } = new DespawnMessage();

        public override MessageBody BuildSpawnMessage() => Body;
    }

    sealed class RecordingSession : IZoneSession
    {
        internal readonly List<MessageBody> Bodies = [];

        public SessionState State { get; set; } = SessionState.InPlay;

        public Player? Player { get; private set; }

        public void BindPlayer(Player player) => Player = player;

        public void UnbindPlayer() => Player = null;

        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => throw new NotSupportedException();

        public void Send(byte[] packet)
        {
        }

        public void Send(MessageBody body) => Bodies.Add(body);

        public void Send(MessageBody body, int sender, int receiver) => Send(body);

        public void SendInitiateCompression() => throw new NotSupportedException();

        public void Close() => State = SessionState.Closed;
    }
}
