namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Core.GameData;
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
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Pets;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using NVector3 = System.Numerics.Vector3;
using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #1015: after a mission lift a pet whose formation spot lay behind the wall beside the landing was put there. By the
/// walk back it was then too far from its owner, so it was warped to the same spot again and again, and a heal pet, whose
/// return comes before its healing, never healed. The room is 40 x 40 with a wall at x 20 whose only way round is 64 m.
/// </summary>
[TestClass]
public sealed class PetCutOffSpotTests
{
    const int PlayfieldId = 900084;
    const float Wall = 20f;
    static readonly Vector3 Landing = new(19.2, 0, 2);

    static NavMeshPathfinder? _finder;
    static PlayfieldCollisionSet? _scene;
    static GameDataStore? _data;
    static readonly string Root = Path.Combine(Path.GetTempPath(), "pet-cut-off-" + Guid.NewGuid().ToString("N"));

    [ClassInitialize]
    public static void Bake(TestContext _)
    {
        var settings = new NavMeshBuildSettings
        {
            CellSize = 0.13f, CellHeight = 0.15f, AgentRadius = 0.25f, AgentHeight = 0.5f, AgentMaxClimb = 0.3f, AgentMaxSlope = 60f
        };
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "NpcTemplates.json"), "{\"PETS\":{\"Templates\":[{\"Name\":\"N\",\"Level\":1,\"Stats\":{\"54\":1}}]}}");
        _data = new GameDataStore(new Logger(), null, Root);
        _scene = Scene();
        _finder = NavMeshPathfinder.FromBytes(PlayfieldId, NavMeshFile.ToBytes(NavMeshBaker.Bake(_scene, settings)), settings);
    }

    [ClassCleanup]
    public static void Cleanup()
    {
        _finder?.Dispose();
        Directory.Delete(Root, recursive: true);
    }

    [TestMethod]
    public void AfterTheLiftEveryPetStandsOnItsOwnersSideOfTheWallAndStaysPut()
    {
        for (int heading = 0; heading < 360; heading += 30)
        {
            using var world = new World();
            Player rider = world.Player(1, new Vector3(5, 0, 30), heading);
            NpcCharacter heal = world.Pet(rider, 11, new Vector3(6, 0, 30), PetTypes.Heal);
            NpcCharacter attack = world.Pet(rider, 12, new Vector3(4, 0, 30), PetTypes.Attack);
            world.Lift.Position = new Vector3(5, 0, 31);

            Assert.IsTrue(world.Lift.TryUse(rider), "the ride starts");

            foreach (NpcCharacter pet in new[] { heal, attack })
            {
                string which = "heading " + heading + ", pet " + pet.Identity.Instance;
                Assert.IsTrue(pet.Position.x < Wall, which + " is behind the wall at " + pet.Position);
                Assert.IsFalse(PetAi.ShouldRejoinOwner(pet.Brain!), which + " is warped again");
                Assert.IsTrue(PetAi.FollowPoint(pet.Brain!).x < Wall, which + " would walk round the wall");
            }
        }
    }

    [TestMethod]
    public void InTheOpenAPetKeepsItsFormationSpot()
    {
        using var world = new World();
        Player owner = world.Player(1, new Vector3(8, 0, 10), 40);
        NpcCharacter pet = world.Pet(owner, 11, new Vector3(9, 0, 10), PetTypes.Heal);
        Vector3 wanted = PetFormation.PointFor(owner, 0);

        Vector3 spot = PetAi.FollowPoint(pet.Brain!);

        Assert.AreEqual(wanted.x, spot.x, 0.2);
        Assert.AreEqual(wanted.z, spot.z, 0.2);
    }

    /// <summary>
    /// What it costs: the walk to the spot is measured once and kept while the owner stands still, not on every think.
    /// </summary>
    [TestMethod]
    public void AStandingOwnersPetMeasuresTheWalkOnce()
    {
        using var world = new World();
        Player owner = world.Player(1, new Vector3(8, 0, 10), 40);
        NpcCharacter pet = world.Pet(owner, 11, new Vector3(9, 0, 10), PetTypes.Heal);
        PetAi.FollowPoint(pet.Brain!);
        DateTime measured = pet.Pet!.FollowSpotUtc;

        for (int think = 0; think < 100; think++)
            PetAi.FollowPoint(pet.Brain!);

        Assert.AreEqual(measured, pet.Pet.FollowSpotUtc);
    }

    static PlayfieldCollisionSet Scene()
    {
        var vertices = new List<NVector3>();
        var triangles = new List<CollisionTriangle>();
        Quad(vertices, triangles, new(0, 0, 0), new(40, 0, 0), new(40, 0, 40), new(0, 0, 40));
        Quad(vertices, triangles, new(0, 0, 40), new(40, 0, 40), new(40, 0, 0), new(0, 0, 0));
        Quad(vertices, triangles, new(Wall, 0, 0), new(Wall, 5, 0), new(Wall, 5, 34), new(Wall, 0, 34));
        Quad(vertices, triangles, new(Wall, 0, 34), new(Wall, 5, 34), new(Wall, 5, 0), new(Wall, 0, 0));
        return new PlayfieldCollisionSet(PlayfieldId,
            new[] { new CollisionTriangleMesh(vertices.ToArray(), triangles.ToArray(), cellId: null, source: "wall") }, terrain: null);
    }

    static void Quad(List<NVector3> vertices, List<CollisionTriangle> triangles, NVector3 a, NVector3 b, NVector3 c, NVector3 d)
    {
        int start = vertices.Count;
        vertices.AddRange([a, b, c, d]);
        triangles.Add(new CollisionTriangle(start, start + 1, start + 3));
        triangles.Add(new CollisionTriangle(start + 1, start + 2, start + 3));
    }

    sealed class World : IDisposable
    {
        readonly DynelRegistry _registry = new();
        readonly PlayfieldWorldSimulation _world;
        readonly ServiceProvider _services;
        readonly Playfield _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));

        internal World()
        {
            _world = PlayfieldWorldSimulation.Create(PlayfieldId, new PlayfieldGeometryData { Collision = _scene }, null,
                DestinationsCatalog.Instance, _data!, new Logger());
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(new PlayfieldLocality(PlayfieldId, null))
                .AddSingleton(new WorldSimulationAccess { Instance = _world })
                .AddSingleton(new GameplaySettings())
                .BuildServiceProvider();
            Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
            Set("_serviceProvider", _services);
            Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set("_lifecycleSync", new System.Threading.Lock());
            Set("<FightModes>k__BackingField", DistrictFightModes.None);
            Set("_pathfinder", _finder!);
            Lift = new DungeonFloorTransitionDynel(_registry.AllocateStaticDynelIdentity(),
                new ItemTemplate { Id = 301143, Quality = 1 }, Landing)
            {
                Playfield = _playfield, Position = new Vector3(5, 0, 31)
            };
            Place(Lift);
        }

        internal DungeonFloorTransitionDynel Lift { get; }

        void Set(string field, object value)
            => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

        internal Player Player(int id, Vector3 at, double headingDegrees)
        {
            var items = new Items();
            double half = headingDegrees * Math.PI / 360.0;
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), items)
            {
                FirstName = "Rider" + id, Session = SilentProxy<IZoneSession>.Create()
            };
            player.Inventory.Apply(new CharacterHydrationResult(), id, items);
            player.Playfield = _playfield;
            player.Position = at;
            player.Rotation = new Quaternion(0, Math.Sin(half), 0, Math.Cos(half));
            Ready(player);
            return player;
        }

        internal NpcCharacter Pet(Player owner, int id, Vector3 at, int type)
        {
            var pet = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Items())
            {
                Playfield = _playfield, Attackable = true, Position = at
            };
            Ready(pet);
            var controller = new PetController(owner, type, "lift-pet", 60, expiresUtc: null);
            pet.BindPet(controller);
            NpcBrain.CreatePet(pet, controller);
            owner.OwnedPets.Add(pet);
            return pet;
        }

        void Ready(Character character)
        {
            character.Stats.Set(CharacterStat.Level, 60);
            character.Stats.Set(CharacterStat.MaxHealth, 100);
            character.Stats.Set(CharacterStat.Health, 100);
            Place(character);
        }

        void Place(Dynel dynel)
        {
            _registry.Register(dynel);
            _services.GetRequiredService<PlayfieldLocality>().RegisterDynel(dynel);
        }

        public void Dispose()
        {
            _services.Dispose();
            _world.Dispose();
        }
    }

    /// <summary>Answers every call with the default value: the session's sends go nowhere.</summary>
    class SilentProxy<T> : DispatchProxy where T : class
    {
        internal static T Create() => DispatchProxy.Create<T, SilentProxy<T>>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Type? returnType = targetMethod?.ReturnType;
            return returnType == null || returnType == typeof(void) || !returnType.IsValueType ? null : Activator.CreateInstance(returnType);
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
        int _next = 700000;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(++_next);
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
