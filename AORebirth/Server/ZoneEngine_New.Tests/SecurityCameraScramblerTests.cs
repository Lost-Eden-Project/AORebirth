namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Team request #144 / bug #868: the Camera Scrambler (258760) used on a Security Camera (258761). Retail's camera carries
/// the whole behaviour in its own OnUseItemOn: <c>Set TimeExist 0</c> on itself when the used item (stat 83) is the
/// scrambler, the deactivation text for the scrambler and a refusal text for anything else; the scrambler has no events.
/// Driven as the client's UseItemOnItem reaches the handler on the tick: the camera, placed by a hash spawn point with a
/// 300 s respawn, leaves the playfield and its point respawns it on that timer; any other item is refused and the camera
/// stays.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class SecurityCameraScramblerTests
{
    const int CameraId = 258761;
    const int ScramblerId = 258760;
    const int OtherId = 258762;
    const int RespawnSeconds = 300;
    const string Deactivated = "Before the camera is deactivated, it turns to point directly at you.  An alarm can be heard in the distance.";
    const string Refused = "You can not use this item on the security camera.";

    [TestMethod]
    public void TheScramblerDeactivatesTheCameraAndItsPointRespawnsItOnItsTimer()
    {
        using var rig = new Rig();
        Player player = rig.AddPlayer(8680001);
        WorldItem camera = rig.SpawnCamera();
        Identity scrambler = rig.GiveItem(player, Scrambler());

        DateTime before = DateTime.UtcNow;
        rig.UseItemOnItem(player, scrambler, camera.Identity);
        DateTime after = DateTime.UtcNow;

        Assert.IsTrue(rig.Sent(player).OfType<FormatFeedbackMessage>().Any(line => line.Message == Text(Deactivated)),
            "the player is told the camera turns to them before it is deactivated");
        Assert.IsFalse(rig.Sent(player).OfType<FormatFeedbackMessage>().Any(line => line.Message == Text(Refused)),
            "the scrambler is not refused");
        Assert.AreEqual(1, rig.Sent(player).OfType<GenericCmdMessage>().Single().Temp1, "the use is acknowledged");
        Assert.IsNull(camera.Playfield, "the camera left the playfield");
        Assert.IsFalse(rig.Registry.TryGet(camera.Identity, out _), "the camera is gone from the registry");
        Assert.AreEqual(0, rig.Point.MemberCount, "the spawn point has no camera standing");
        Assert.AreEqual(HashSpawnState.Dead, rig.Point.State, "the point counts the camera as dead, not retired");
        Assert.IsFalse(rig.Point.Retired, "the point will respawn the camera");
        Assert.IsTrue(rig.Point.NextSpawnTime >= before.AddSeconds(RespawnSeconds) && rig.Point.NextSpawnTime <= after.AddSeconds(RespawnSeconds),
            "the camera is due back after its Spawns.json respawn time, not before: " + rig.Point.NextSpawnTime.ToString("O", CultureInfo.InvariantCulture));
        rig.TickPoint();
        Assert.AreEqual(0, rig.Point.MemberCount, "the point does not respawn the camera before its timer");
        Assert.IsTrue(player.Inventory.TryGetUseItem(scrambler, out _), "the scrambler has no events of its own and stays");
    }

    [TestMethod]
    public void AnyOtherItemIsRefusedAndTheCameraStays()
    {
        using var rig = new Rig();
        Player player = rig.AddPlayer(8680002);
        WorldItem camera = rig.SpawnCamera();
        Identity other = rig.GiveItem(player, new ItemTemplate { Id = OtherId, Name = "Not a scrambler", Quality = 1 });

        rig.UseItemOnItem(player, other, camera.Identity);

        Assert.IsTrue(rig.Sent(player).OfType<FormatFeedbackMessage>().Any(line => line.Message == Text(Refused)),
            "the player is told the item cannot be used on the camera");
        Assert.IsFalse(rig.Sent(player).OfType<FormatFeedbackMessage>().Any(line => line.Message == Text(Deactivated)));
        Assert.AreSame(rig.World, camera.Playfield, "the camera stays in the playfield");
        Assert.IsTrue(rig.Registry.TryGet(camera.Identity, out Dynel? standing) && ReferenceEquals(standing, camera));
        Assert.AreEqual(1, rig.Point.MemberCount);
        Assert.AreEqual(HashSpawnState.Alive, rig.Point.State);
        Assert.IsTrue(player.Inventory.TryGetUseItem(other, out _), "the refused item stays");
    }

    static string Text(string line) => ClientFeedback.FormatText(ClientFeedback.PlainText, line);

    /// <summary>Security Camera 258761 as retail writes it (items.dat OnUseItemOn, three rows on stat 83 = the used item).</summary>
    static ItemTemplate Camera() => new()
    {
        Id = CameraId, Name = "Security Camera", Quality = 1,
        SpellList = new Dictionary<EventType, List<ItemSpell>>
        {
            [EventType.OnUseItemOn] =
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.Set, Target = (int)ItemTarget.User,
                    Arguments = [(int)CharacterStat.TimeExist, 0],
                    Requirements = [Leaf(CharacterStat.SecondaryItemInstance, Operator.EqualTo, ScramblerId)]
                },
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.SystemText, Target = (int)ItemTarget.Self,
                    Arguments = [Deactivated, 0, 0, 0, 0, 0],
                    Requirements = [Leaf(CharacterStat.SecondaryItemInstance, Operator.EqualTo, ScramblerId)]
                },
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.SystemText, Target = (int)ItemTarget.Self,
                    Arguments = [Refused, 0, 0, 0, 0, 0],
                    Requirements = [Leaf(CharacterStat.SecondaryItemInstance, Operator.Unequal, ScramblerId)]
                }
            ]
        }
    };

    /// <summary>Camera Scrambler 258760: no events.</summary>
    static ItemTemplate Scrambler() => new() { Id = ScramblerId, Name = "Camera Scrambler", Quality = 1 };

    static ItemRequirement Leaf(CharacterStat stat, Operator op, int value)
        => new() { StatNumber = (int)stat, Operator = (int)op, Value = value };

    /// <summary>
    /// A playfield whose Spawns.json places one Security Camera at a hash spawn point (static binding, respawn 300 s),
    /// with the real spawn service, hash spawn system, locality and GenericCmd handler, as the engine wires them.
    /// </summary>
    sealed class Rig : IDisposable
    {
        const int PlayfieldId = 4631;
        static readonly Vector3 Here = new(41f, 8f, 93f);
        internal readonly Playfield World = Blank<Playfield>();
        internal readonly DynelRegistry Registry = new();
        internal readonly HashSpawnSystem Spawns;
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly PlayfieldLocality _locality;
        readonly Dictionary<int, Player> _players = new();
        readonly Dictionary<Player, Session> _sessions = new();
        readonly ServiceProvider _services;
        readonly StubItemBuilder _items;
        readonly GenericCmdMessageHandler _handler;
        readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-camera-" + Guid.NewGuid().ToString("N"));
        int _nextSlot = 64;
        int _nextInstance = 720000;

        internal Rig()
        {
            string playfieldFolder = Path.Combine(_root, "Playfields", PlayfieldId.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(playfieldFolder);
            File.WriteAllText(Path.Combine(_root, "ItemTemplates.json"), "{}");
            File.WriteAllText(Path.Combine(playfieldFolder, "Spawns.json"), JsonSerializer.Serialize(new PlayfieldSpawnsData
            {
                SchemaVersion = 1, PlayfieldId = PlayfieldId,
                Spawns =
                [
                    new PlayfieldSpawnEntry
                    {
                        HashText = "SYCM", Position = [41f, 8f, 93f], MinLevel = 1, MaxLevel = 1, StaticTemplateId = CameraId,
                        Angle = 90, AngleW = 0, Radius = 0, RespawnChance = 100, RespawnTime = RespawnSeconds,
                        Extensions = new() { Events = [] }
                    }
                ]
            }));

            var log = new StubLogger();
            var data = new GameDataStore(log, null, _root);
            _items = new StubItemBuilder().Add(Camera()).Add(Scrambler());
            var catalog = new StubCatalog().Add(CameraId, 1).Add(ScramblerId, 1).Add(OtherId, 1);

            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", _players);
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [PlayfieldId] = World });
            Set(World, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = PlayfieldId });
            Set(World, "<ResourceId>k__BackingField", PlayfieldId);
            Set(World, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(World, "_tickSync", new Lock());
            Set(World, "_lifecycleSync", new Lock());
            Set(World, "_inbound", new PlayfieldInboundQueue());
            Set(World, "_dynelRegistry", Registry);
            Set(World, "_logger", log);
            Set(World, "_playfieldManager", _manager);
            _locality = new PlayfieldLocality(PlayfieldId, data.GetPlayfieldMetaData(PlayfieldId));
            var minter = new HashItemMinter(data, catalog, _items);
            var moves = new InventoryMoveService(log, Blank<InventoryFlushService>(), Blank<InventoryActionService>());
            var activation = new NpcContentActivationService(World, Registry, _locality, _items, catalog, data);
            SpawnService? spawnService = null;
            HashSpawnSystem? spawns = null;
            // The spawn system and service are playfield services (the camera's end reaches them through the playfield).
            _services = new ServiceCollection()
                .AddSingleton(Registry).AddSingleton(_locality).AddSingleton<IGameData>(data)
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IItemBuilder>(_items).AddSingleton<IItemTemplateCatalog>(catalog).AddSingleton(new WorldSimulationAccess())
                .AddSingleton(moves).AddSingleton(activation)
                .AddSingleton(new GameplaySettings
                {
                    StuckLocation = new GameplayLocation { Playfield = 566, X = 1, Y = 2, Z = 3 },
                    Events = new GameplayEvents { Halloween = new GameplayHalloween { Enabled = false } }
                })
                .AddSingleton(_ => spawnService!).AddSingleton(_ => spawns!)
                .BuildServiceProvider();
            Set(World, "_serviceProvider", _services);
            spawnService = new SpawnService(_services, Registry, log, World, _manager, data, _items, minter,
                Blank<InventoryFlushService>(), Blank<TradeService>(), Blank<CharacterSnapshotService>());
            spawns = Spawns = new HashSpawnSystem(World, spawnService, data, log);
            Spawns.Initialize(_locality);
            Assert.AreEqual(1, Points.Count, "Spawns.json places the one camera point");
            Assert.IsTrue(Point.IsStatic);
            Assert.AreEqual(RespawnSeconds, Point.RespawnTimeSeconds);
            _handler = new GenericCmdMessageHandler(new StubInventoryRepository(), _items);
        }

        internal HashSpawnPoint Point => Points.Single();

        List<HashSpawnPoint> Points => (List<HashSpawnPoint>)Get(Spawns, "_allPoints");

        internal Player AddPlayer(int id)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new StubLogger(), _items) { FirstName = "Agent" + id };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.Level, 100);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.EnterOnline(session);
            session.BindPlayer(player);
            player.Playfield = World;
            player.Position = new Vector3(Here.x + 1f, Here.y, Here.z);
            Registry.Register(player);
            _players[id] = player;
            _sessions[player] = session;
            OnTick(() =>
            {
                _locality.RegisterDynel(player);
                _locality.ActivatePlayerVisibility(player);
            });
            return player;
        }

        /// <summary>The spawn point's cell ticks: the point is due at start, so it stands the camera up.</summary>
        internal WorldItem SpawnCamera()
        {
            TickPoint();
            var camera = (WorldItem)Point.MembersSnapshot().Single();
            Assert.AreEqual(CameraId, camera.LowId);
            Assert.AreSame(World, camera.Playfield);
            Assert.AreEqual(SpawnSource.HashSpawn, camera.SpawnSource);
            Assert.IsTrue(camera.Template.SpellList.ContainsKey(EventType.OnUseItemOn), "the spawned camera carries its retail events");
            return camera;
        }

        internal void TickPoint()
            => OnTick(() => typeof(HashSpawnSystem).GetMethod("OnCellTick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Spawns, [Point.CellId]));

        /// <summary>An item of <paramref name="template"/> in the player's main inventory; returns its slot.</summary>
        internal Identity GiveItem(Player player, ItemTemplate template)
        {
            int slot = _nextSlot++;
            var item = new Item
            {
                LowId = template.Id, HighId = template.Id, Quality = 1, Source = ItemSource.Loot, StackCount = 1,
                Identity = Identity.None, Definition = template
            };
            item.AssignInstanceId(_nextInstance++);
            OnTick(() => Assert.IsTrue(player.Inventory.Inventory.Add(slot, item)));
            return new Identity { Type = IdentityType.Inventory, Instance = slot };
        }

        internal void UseItemOnItem(Player player, Identity source, Identity target)
        {
            _sessions[player].Sent.Clear();
            OnTick(() => _handler.Handle(new GenericCmdMessage
            {
                Identity = player.Identity, Action = GenericCmdAction.UseItemOnItem, Count = 1, User = player.Identity, Source = source, Target = target
            }, _sessions[player]));
        }

        internal IReadOnlyList<MessageBody> Sent(Player player) => _sessions[player].Sent;

        void OnTick(Action work)
        {
            lock ((Lock)Get(World, "_tickSync"))
                work();
        }

        public void Dispose()
        {
            _services.Dispose();
            try
            {
                Directory.Delete(_root, true);
            }
            catch (IOException)
            {
                // Left behind in the temp folder.
            }
        }
    }

    sealed class Session : IZoneSession
    {
        internal readonly List<MessageBody> Sent = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => true;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static object Get(object target, string name) => Field(target.GetType(), name).GetValue(target)!;

    static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

    static FieldInfo Field(Type type, string name)
    {
        for (Type? at = type; at != null; at = at.BaseType)
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is FieldInfo field)
                return field;
        throw new MissingFieldException(type.Name, name);
    }
}
