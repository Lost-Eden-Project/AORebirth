namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Utility.GameData.Missions;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Cities;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.NpcScripts;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests.Dungeons;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Team request #169: a city raid ship's door used to stand its whole hour after the ship's boss (the Fleet Admiral or
/// the Recruitment Director) was dead, so the raid group could keep boarding a finished ship, and a login into a
/// released one rebuilt it with its boss alive again. The boss's Death handler now runs CloseRaidShip: the door comes
/// off the city at once and nobody boards, while those inside stay and still come out at the ship's landing.
/// </summary>
[TestClass]
public sealed class CityRaidShipBossCloseTests
{
    const int CityId = 4511;
    const int Member = 11;
    const int Inside = 12;
    const int Stranger = 13;

    /// <summary>A ship boss's Death handler as RaidShip_Admiral / RaidShip_Recruiter run it in a ship.</summary>
    const string BossProgram = """
        { "Id": "Test_RaidShipBoss", "Handlers": [ { "On": "Death", "Do": [
            { "SpawnWorldItem": { "Item": "ARLHAK", "LifetimeSeconds": 3600 } },
            { "CloseRaidShip": true }
        ] } ] }
        """;

    [TestMethod]
    [Timeout(10000)]
    public void TheBossDyingTakesTheDoorOffTheCityAndTheRaidGroupCanNoLongerBoard()
    {
        using var rig = new Rig();
        Player member = rig.CityPlayer(Member, atDoor: true);
        Player stranger = rig.CityPlayer(Stranger, atDoor: true);

        // The door stands and is a ship's door: someone outside the raid group is turned away by the roster, not the time.
        Assert.IsTrue(rig.DoorStands, "the ship's door stands on the city");
        Assert.IsTrue(rig.Ships.TryEnter(stranger, rig.Door));
        Assert.AreEqual("Only the team that brought the ship down can board it.", rig.LastText(stranger));

        rig.KillBoss();

        Assert.IsFalse(rig.DoorStands, "the door is off the city as soon as the boss dies");
        Assert.IsTrue(rig.Ships.TryEnter(member, rig.Door), "a use of the old door is still the ship service's to answer");
        Assert.AreEqual("The alien ship has left.", rig.LastText(member));
        Assert.AreSame(rig.City, member.Playfield, "the member stays on the city");
        Assert.AreEqual(1, rig.Log.Lines.Count(l => l.StartsWith("City raid ship closed city=" + CityId + " door=" + rig.Door.Instance
            + " dungeon=" + rig.DungeonId + ":", StringComparison.Ordinal)), string.Join(" | ", rig.Log.Lines));
        StringAssert.Contains(rig.Ships.Describe().Single(), "closed, door gone");
    }

    [TestMethod]
    [Timeout(10000)]
    public void APlayerInsideIsLeftThereAndComesOutAtTheShipsLandingNotIntoARebuiltShip()
    {
        using var rig = new Rig();
        Player inside = rig.ShipPlayer(Inside);

        rig.KillBoss();

        Assert.AreSame(rig.Dungeon, inside.Playfield, "the boss's death moves nobody out of the ship");
        Assert.IsNull(rig.Log.Problems, rig.Log.Problems);

        // The ship released while they were logged out: the login lands on the city at the ship's landing, where its exit
        // door puts them down, rather than rebuilding the ship (and its boss) from the seed.
        var login = rig.Login();
        Assert.IsNotNull(login, "a closed ship still answers for its logins");
        using (login.Value.Admission)
        {
            Assert.AreSame(rig.City, login.Value.Playfield);
            Assert.AreEqual(AcgDungeonPlayfield.ExitLanding(rig.Entrance, out _), login.Value.Position);
        }
        Assert.IsNull(rig.Log.Problems, "the login tried to rebuild the closed ship: " + rig.Log.Problems);

        // The minute sweep keeps a closed ship until its hour is up, so the landing holds for the rest of it.
        rig.Sweep();
        var later = rig.Login();
        Assert.IsNotNull(later, "the sweep forgot a closed ship before its hour was up");
        later.Value.Admission?.Dispose();
    }

    [TestMethod]
    [Timeout(10000)]
    public void ASecondCloseAndACloseOutsideAShipDoNothing()
    {
        using var rig = new Rig();
        rig.KillBoss();

        Assert.IsFalse(rig.Ships.Close(rig.DungeonId, "again"), "a ship closes once");
        Assert.IsFalse(rig.Ships.Close(CityId, "not a ship"), "an id that is not a ship's closes nothing");
        Assert.AreEqual(1, rig.Log.Lines.Count(l => l.StartsWith("City raid ship closed", StringComparison.Ordinal)));
    }

    /// <summary>
    /// EXPLOIT: a ship left empty for ten minutes was released, and boarding it again built it anew with its boss, crew and
    /// chests back, for as long as its door stood. It stays loaded until the door closes, and goes after that.
    /// </summary>
    [TestMethod]
    public void AnEmptyShipIsNotRebuiltWhileItsDoorStands()
    {
        using var rig = new Rig();
        QuestDungeonPlayfield ship = rig.LoadedShip();
        DateTime now = DateTime.UtcNow;

        rig.SweepEmpty(now);
        rig.SweepEmpty(now.AddMinutes(11));
        rig.SweepEmpty(now.AddMinutes(22));
        Assert.AreSame(ship, rig.Loaded(), "the ship its raid group left is the one they come back to");
        Assert.IsFalse(rig.IsCountedEmpty(), "and its empty time does not count");

        Assert.IsTrue(rig.Ships.Close(rig.DungeonId, "test"));
        rig.SweepEmpty(now.AddMinutes(23));
        Assert.IsTrue(rig.IsCountedEmpty(), "a closed ship is released like any empty dungeon");
    }

    [TestMethod]
    public void CloseRaidShipCompilesOnlyAsTrue()
    {
        Assert.IsNotNull(Compile(BossProgram, out List<string> problems), string.Join("; ", problems));
        Assert.AreEqual(0, problems.Count, string.Join("; ", problems));
        Compile("""{ "Id": "T", "Handlers": [ { "On": "Death", "Do": [ { "CloseRaidShip": 1 } ] } ] }""", out problems);
        Assert.IsTrue(problems.Any(p => p.Contains("CloseRaidShip", StringComparison.Ordinal)), "CloseRaidShip: 1 must not compile quietly");
    }

    static NpcScriptProgram? Compile(string json, out List<string> problems)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        problems = new List<string>();
        return new NpcScriptCompiler(AnyGameData.Create(System.IO.Path.GetTempPath())).CompileProgram("Test.json", document.RootElement, problems);
    }

    sealed class Rig : IDisposable
    {
        internal readonly Logger Log = new();
        internal readonly CityRaidShipService Ships;
        internal readonly Playfield City;
        internal readonly Playfield Dungeon;
        internal readonly int DungeonId;
        internal readonly Identity Door;
        internal readonly MissionEntrancePlacement Entrance;
        readonly Vector3 _doorAt = new(500, 20, 600);
        readonly QuestDungeonService _dungeons = Blank<QuestDungeonService>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly DynelRegistry _cityRegistry = new();
        readonly DynelRegistry _shipRegistry = new();
        readonly NpcCharacter _boss;
        readonly NpcScriptRunner _runner;
        readonly List<ServiceProvider> _providers = new();

        internal Rig()
        {
            Set(typeof(PlayfieldManager), _manager, "_sync", new Lock());
            Set(typeof(PlayfieldManager), _manager, "_playfields", new Dictionary<int, Playfield>());
            Set(typeof(PlayfieldManager), _manager, "_playersByCharacterId", new Dictionary<int, Player>());
            Set(typeof(PlayfieldManager), _manager, "_dungeonEmptySince", new Dictionary<int, long>());
            Set(typeof(PlayfieldManager), _manager, "_building", new ConcurrentDictionary<int, Lazy<Task<Playfield>>>());
            Ships = new CityRaidShipService(Blank<DungeonLayoutGenerator>(), _dungeons, new Ids(), new Lazy<PlayfieldManager>(() => _manager), Log);

            City = NewPlayfield(new Identity { Type = IdentityType.Playfield, Instance = CityId }, _cityRegistry);
            Assert.IsTrue(QuestDungeonIds.TryCreate(4242, out string questId, out DungeonId));
            Dungeon = NewPlayfield(new Identity { Type = IdentityType.Playfield2, Instance = DungeonId }, _shipRegistry);
            Playfields[CityId] = City;
            Playfields[DungeonId] = Dungeon;

            // The ship a won raid opens (Open plans the dungeon and then stands this door).
            Door = new Identity { Type = IdentityType.Door, Instance = _cityRegistry.AllocateStaticDynelIdentity().Instance };
            Entrance = MissionEntrancePlacement.FromPlacedDynel(unchecked((uint)Door.Type), unchecked((uint)Door.Instance), CityId,
                _doorAt.xf, _doorAt.yf, _doorAt.zf, 0f, 0f, 0f, 1f, "Alien ship");
            var parameters = new QuestDungeonParameters
            {
                Seed = 1, Mission = "cityRaidShip", DungeonPlayfield = DungeonId, Quality = 220,
                EntranceType = (int)Door.Type, EntranceInstance = Door.Instance, EntrancePlayfield = CityId,
                EntranceX = _doorAt.xf, EntranceY = _doorAt.yf, EntranceZ = _doorAt.zf
            };
            using (EnterTick(City))
                Ships.StandDoor(City, Door, ZoneEngine_New.Core.Entities.Door.OpenFlag, _doorAt, new[] { Member, Inside }, questId, parameters, Entrance, TimeSpan.FromHours(1));

            // The ship's boss, its program the boss scripts' Death handler.
            var items = new StubItemBuilder();
            _boss = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 9001 }, items)
            {
                Name = "Fleet Admiral",
                SpawnHash = "A_AM",
                Playfield = Dungeon,
                Position = new Vector3(10, 0, 42)
            };
            _boss.Stats.Set(CharacterStat.Level, 273);
            _boss.Stats.Set(CharacterStat.MaxHealth, 1000);
            _boss.Stats.Set(CharacterStat.Health, 1000);
            _shipRegistry.Register(_boss);
            NpcScriptProgram? program = Compile(BossProgram, out List<string> problems);
            Assert.IsNotNull(program, string.Join("; ", problems));
            _runner = new NpcScriptRunner(program, ScriptArgs.Empty, _boss);
            _boss.AttachScript(_runner);
            Log.Lines.Clear();
        }

        Dictionary<int, Playfield> Playfields
            => (Dictionary<int, Playfield>)typeof(PlayfieldManager).GetField("_playfields", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_manager)!;

        /// <summary>The ship's dungeon as boarding it loads it, with nobody inside.</summary>
        internal QuestDungeonPlayfield LoadedShip()
        {
            var dungeon = Blank<QuestDungeonPlayfield>();
            ServiceProvider services = new ServiceCollection().AddSingleton(new DynelRegistry()).BuildServiceProvider();
            _providers.Add(services);
            Set(typeof(Playfield), dungeon, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = DungeonId });
            Set(typeof(Playfield), dungeon, "_serviceProvider", services);
            var ships = (System.Collections.IDictionary)typeof(CityRaidShipService)
                .GetField("_byDungeon", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Ships)!;
            typeof(CityRaidShipService).GetMethod("KeepWhileOpen", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [ships[DungeonId], dungeon]);
            Playfields[DungeonId] = dungeon;
            return dungeon;
        }

        internal Playfield? Loaded() => Playfields.GetValueOrDefault(DungeonId);

        /// <summary>The manager's minute sweep at <paramref name="now"/>, with the dungeon service's ten minutes.</summary>
        internal void SweepEmpty(DateTime now) => _manager.SweepQuestDungeons(now, TimeSpan.FromMinutes(10));

        internal bool IsCountedEmpty()
            => ((Dictionary<int, long>)typeof(PlayfieldManager).GetField("_dungeonEmptySince", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(_manager)!).ContainsKey(DungeonId);

        internal bool DoorStands
            => _cityRegistry.TryGet(Door, out Dynel? door) && door is ZoneEngine_New.Core.Entities.Door && ReferenceEquals(door.Playfield, City);

        /// <summary>
        /// The boss dies in the ship (health 0: NpcCharacter.OnDeath raises its Death trigger) and its runner's next ticks
        /// run the handler, on the ship's tick while the city's tick runs on its own thread (the door comes off on the city's).
        /// </summary>
        internal void KillBoss()
        {
            using (EnterTick(Dungeon))
            {
                _boss.Stats.Set(CharacterStat.Health, 0);
                Assert.IsTrue(_boss.IsDead, "the boss is dead");
                long now = Environment.TickCount64;
                for (int i = 1; i <= 3; i++)
                    _runner.Tick(now + i * 100);
            }

            DrainCity();
        }

        /// <summary>Runs what other threads queued for the city's tick, as its next tick does.</summary>
        void DrainCity()
        {
            object inbound = typeof(Playfield).GetField("_inbound", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(City)!;
            var channel = (System.Threading.Channels.Channel<PlayfieldInboundItem>)typeof(PlayfieldInboundQueue)
                .GetField("_channel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(inbound)!;
            using (EnterTick(City))
            {
                while (channel.Reader.TryRead(out PlayfieldInboundItem? item))
                    if (item is PlayfieldActionInboundItem action)
                        action.Action();
            }
        }

        internal (Playfield Playfield, Vector3? Position, PlayfieldAdmission? Admission)? Login()
            => _dungeons.OtherDungeonLogin!.Invoke(DungeonId);

        internal void Sweep()
            => typeof(CityRaidShipService).GetMethod("Sweep", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Ships, null);

        /// <summary>
        /// A player on the city; at the door means close enough to use it (7 m) but not where walking in takes them
        /// (4 m), so only the test's own use of the door asks to board.
        /// </summary>
        internal Player CityPlayer(int id, bool atDoor)
            => NewPlayer(id, City, _cityRegistry, atDoor ? new Vector3(_doorAt.x + 7, _doorAt.y, _doorAt.z) : new Vector3(0, 20, 0));

        internal Player ShipPlayer(int id) => NewPlayer(id, Dungeon, _shipRegistry, new Vector3(10, 0, 40));

        Player NewPlayer(int id, Playfield playfield, DynelRegistry registry, Vector3 at)
        {
            Player player = TestWorld.CreatePlayer(id);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            session.BindPlayer(player);
            player.Session = session;
            player.Playfield = playfield;
            player.Position = at;
            registry.Register(player);
            ((Dictionary<int, Player>)typeof(PlayfieldManager).GetField("_playersByCharacterId", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(_manager)!)[id] = player;
            return player;
        }

        internal string? LastText(Player player)
            => ((RecordingZoneSession)player.Session!).Sent.OfType<ChatTextMessage>().LastOrDefault()?.Text;

        Playfield NewPlayfield(Identity identity, DynelRegistry registry)
        {
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            ServiceProvider services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton(new PlayfieldLocality(identity.Instance, null))
                .AddSingleton(Ships)
                .AddSingleton<WorldSimulationAccess>()
                .AddSingleton<IItemBuilder>(new StubItemBuilder())
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IZoneLogger>(Log)
                .AddSingleton(MoveService())
                .BuildServiceProvider();
            _providers.Add(services);
            Set(typeof(Playfield), playfield, "<Identity>k__BackingField", identity);
            Set(typeof(Playfield), playfield, "_serviceProvider", services);
            Set(typeof(Playfield), playfield, "_lifecycleSync", new Lock());
            Set(typeof(Playfield), playfield, "_tickSync", new Lock());
            Set(typeof(Playfield), playfield, "_inbound", Activator.CreateInstance(
                typeof(Playfield).GetField("_inbound", BindingFlags.Instance | BindingFlags.NonPublic)!.FieldType, nonPublic: true)!);
            Set(typeof(Playfield), playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            return playfield;
        }

        /// <summary>A death cancels pending equips: the move service needs only its gate and pending map for that.</summary>
        static InventoryMoveService MoveService()
        {
            var service = Blank<InventoryMoveService>();
            const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(InventoryMoveService).GetField("_gate", Private)!.SetValue(service, new object());
            FieldInfo pending = typeof(InventoryMoveService).GetField("_pending", Private)!;
            pending.SetValue(service, Activator.CreateInstance(pending.FieldType));
            return service;
        }

        static Lock.Scope EnterTick(Playfield playfield)
            => ((Lock)typeof(Playfield).GetField("_tickSync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(playfield)!).EnterScope();

        public void Dispose()
        {
            Ships.Dispose();
            foreach (ServiceProvider provider in _providers)
                provider.Dispose();
        }
    }

    sealed class Logger : IZoneLogger
    {
        internal readonly List<string> Lines = new();
        internal string? Problems;

        public void Debug(string message) { }
        public void Info(string message) { lock (Lines) Lines.Add(message); }
        public void Warn(string message) { lock (Lines) Lines.Add(message); }
        public void Error(string message) => Problems += message + " | ";
        public void Error(Exception exception, string message) => Problems += message + ": " + exception.Message + " | ";
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 800000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }

    /// <summary>An <see cref="IGameData"/> that has every template and a root path, for compiling programs.</summary>
    public class AnyGameData : DispatchProxy
    {
        string _root = string.Empty;

        public static IGameData Create(string root)
        {
            IGameData proxy = Create<IGameData, AnyGameData>();
            ((AnyGameData)(object)proxy)._root = root;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_" + nameof(IGameData.RootPath))
                return _root;
            if (targetMethod != null && targetMethod.ReturnType == typeof(bool)
                && (targetMethod.Name.StartsWith("Has", StringComparison.Ordinal) || targetMethod.Name.StartsWith("CanResolve", StringComparison.Ordinal)))
                return true;
            throw new NotSupportedException("Compiling touched IGameData." + targetMethod?.Name);
        }
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Set(Type type, object target, string field, object value)
        => (type.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(type.Name, field)).SetValue(target, value);
}
