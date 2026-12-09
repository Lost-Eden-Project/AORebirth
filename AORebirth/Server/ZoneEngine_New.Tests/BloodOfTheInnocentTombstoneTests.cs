namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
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
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Inventory.Dat;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Inferno spirit quest step QK5M "Chasing legends" (team request #115). One Who Asks The Unasked hands out Blood Of The
/// Innocent 262642 (Can 553: no target flags). Its OnUse tests the target: on the family-229 Ancient Tombstone it says the
/// hill was disturbed and spawns the Spirit of Malice SMOI (QL 210, TimeExist 600) where the tombstone stands; on a
/// family-228 tombstone it was the wrong one; on anything else "You have not chosen wisely". Live (capture 2026-12-08,
/// Inferno 4005): SMOI appeared at the tombstone's exact position. Ours ignored a selected character for an item without
/// target flags, so the use ran on the player: no spawn on any tombstone and QK5M could never be finished. Driven with the
/// stock items.dat template through ItemUseService, as a client Use on the inventory slot is (Inconclusive without the
/// private GameData's items.dat).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class BloodOfTheInnocentTombstoneTests
{
    const int Inferno = 4005;
    const int BloodOfTheInnocent = 262642;
    const int SpiritFamily = 229;
    const int WrongFamily = 228;
    const int CharacterId = 4940001;
    static readonly Vector3 GraveAt = new(2328.88f, 45.28f, 1385.17f);

    // Each stock line is longer than one FormatFeedback text argument carries (ClientFeedback.MaxTextArgumentLength
    // 126), so each is matched on a part inside that length that tells it from the other two.
    const string Disturbed = "you seem have disturbed something";
    const string WrongTombstone = "nothing does. Perhaps this was";
    const string NotChosenWisely = "nothing does. You have not chosen";

    [TestMethod]
    public void TheBloodOnTheFamily229TombstoneSpawnsTheSpiritOfMaliceWhereItStands()
    {
        using var rig = new Rig();
        NpcCharacter tombstone = rig.Tombstone(SpiritFamily, GraveAt);
        Identity slot = rig.GiveBlood(count: 1);

        rig.UseBloodOn(slot, tombstone);

        NpcCharacter spirit = rig.Spawned("SMOI").Single();
        Assert.AreEqual(210, spirit.Stats.GetOrZero(CharacterStat.Level), "the function's QL is the spirit's level");
        Assert.AreEqual(GraveAt.xf, spirit.Position.xf, 0.5f, "the spirit comes at the tombstone, not the player");
        Assert.AreEqual(GraveAt.zf, spirit.Position.zf, 0.5f, "the spirit comes at the tombstone, not the player");
        Assert.AreEqual(SpawnSource.ItemSpawn, spirit.SpawnSource);
        long left = spirit.DespawnAtMs - Environment.TickCount64;
        Assert.IsTrue(left is > 590_000 and <= 600_000, "it leaves after TimeExist 600 s (" + left + " ms left)");
        Assert.IsTrue(rig.Told(Disturbed), "the player is told the hill was disturbed");
        Assert.IsFalse(rig.Told(WrongTombstone) || rig.Told(NotChosenWisely), "only the matching line is said");
        Assert.IsFalse(rig.HoldsBlood(slot), "the blood is used up");
        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
    }

    [TestMethod]
    public void TheBloodOnAFamily228TombstoneSpawnsNothingAndSaysItWasTheWrongOne()
    {
        using var rig = new Rig();
        NpcCharacter tombstone = rig.Tombstone(WrongFamily, GraveAt);
        Identity slot = rig.GiveBlood(count: 1);

        rig.UseBloodOn(slot, tombstone);

        Assert.AreEqual(0, rig.Spawned("SMOI").Count, "no spirit from a wrong tombstone");
        Assert.IsTrue(rig.Told(WrongTombstone));
        Assert.IsFalse(rig.Told(Disturbed) || rig.Told(NotChosenWisely));
        Assert.IsFalse(rig.HoldsBlood(slot), "the blood is poured out all the same");
    }

    [TestMethod]
    public void TheBloodOnAnyOtherCharacterSpawnsNothingAndSaysItWasNotChosenWisely()
    {
        using var rig = new Rig();
        NpcCharacter other = rig.Tombstone(170, GraveAt);
        Identity slot = rig.GiveBlood(count: 1);

        rig.UseBloodOn(slot, other);

        Assert.AreEqual(0, rig.Spawned("SMOI").Count);
        Assert.IsTrue(rig.Told(NotChosenWisely));
        Assert.IsFalse(rig.Told(Disturbed) || rig.Told(WrongTombstone));
    }

    [TestMethod]
    public void ATombstoneOutOfTheBloodsReachIsRefusedAndTheBloodIsKept()
    {
        using var rig = new Rig();
        NpcCharacter tombstone = rig.Tombstone(SpiritFamily, new Vector3(GraveAt.xf + 40f, GraveAt.yf, GraveAt.zf));
        Identity slot = rig.GiveBlood(count: 1);

        rig.UseBloodOn(slot, tombstone, expectRefused: true);

        Assert.AreEqual(0, rig.Spawned("SMOI").Count, "AttackRange 15: a tombstone 40 m away is out of reach");
        Assert.IsTrue(rig.HoldsBlood(slot), "a refused use keeps the blood");
    }

    /// <summary>Exploit: one vial must not bring two spirits, however fast the client repeats the use.</summary>
    [TestMethod]
    public void OneVialUsedTwiceOnOneTickSpawnsOneSpirit()
    {
        using var rig = new Rig();
        NpcCharacter tombstone = rig.Tombstone(SpiritFamily, GraveAt);
        Identity slot = rig.GiveBlood(count: 1);

        rig.OnTick(() =>
        {
            rig.Begin(slot, tombstone);
            rig.Begin(slot, tombstone);
        });
        rig.Finish();

        Assert.AreEqual(1, rig.Spawned("SMOI").Count, "one vial, one spirit");
        Assert.IsFalse(rig.HoldsBlood(slot));
    }

    // ---- Inferno: the stock Blood template, the real use service, the spawn service over a fixture SMOI.

    sealed class Rig : IDisposable
    {
        internal readonly Logger Log = new();
        readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-blood-" + Guid.NewGuid().ToString("N"));
        readonly Playfield _world = Blank<Playfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly DynelRegistry _registry = new();
        readonly PlayfieldLocality _locality;
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly Session _session = new();
        readonly ItemUseService _uses;
        readonly Player _player;
        int _nextNpc = 9100;

        internal Rig()
        {
            Directory.CreateDirectory(Path.Combine(_root, "Playfields", Inferno.ToString()));
            File.WriteAllText(Path.Combine(_root, "NpcTemplates.json"),
                "{\"SMOI\":{\"Templates\":[{\"Name\":\"Spirit of Malice\",\"Level\":210,\"Stats\":{\"0\":1,\"54\":210,\"1\":374255,\"27\":374255,\"455\":170}}]}}");
            File.WriteAllText(Path.Combine(_root, "Playfields", Inferno.ToString(), "Spawns.json"),
                "{\"SchemaVersion\":1,\"PlayfieldId\":" + Inferno + ",\"Spawns\":[]}");

            var data = new GameDataStore(Log, null, _root);
            var players = new Dictionary<int, Player>();
            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", players);
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [Inferno] = _world });
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = Inferno });
            Set(_world, "<ResourceId>k__BackingField", Inferno);
            Set(_world, "<FightModes>k__BackingField", DistrictFightModes.None);
            Set(_world, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            _locality = new PlayfieldLocality(Inferno, null);

            var persistence = new Persistence();
            _flush = new InventoryFlushService(id => players.GetValueOrDefault(id), () => players.Values.ToArray(), persistence, Log);
            var moves = new InventoryMoveService(Log, _flush, new InventoryActionService(persistence, _flush, new Ids(), Log));
            _uses = new ItemUseService(_world, Log, moves, new NullInventory(), _items);
            var templates = new NoTemplates();
            var minter = new HashItemMinter(data, templates, _items);
            var activation = new NpcContentActivationService(_world, _registry, _locality, _items, templates, data);
            _services = new ServiceCollection()
                .AddSingleton(_registry).AddSingleton(_locality).AddSingleton<IGameData>(data)
                .AddSingleton<IInventoryRepository>(new NullInventory()).AddSingleton<IItemBuilder>(_items)
                .AddSingleton<IItemTemplateCatalog>(templates).AddSingleton(new WorldSimulationAccess()).AddSingleton(minter)
                .AddSingleton(moves).AddSingleton(_uses).AddSingleton(activation).AddSingleton(new GameplaySettings())
                .AddSingleton(_flush)
                .AddSingleton(services => new SpawnService(services, _registry, Log, _world, _manager, data, _items, minter, _flush,
                    Blank<TradeService>(), Blank<CharacterSnapshotService>()))
                .BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);

            _player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = CharacterId }, Log, _items) { FirstName = "Jodellyn" };
            _player.Inventory.Apply(new CharacterHydrationResult(), CharacterId, _items);
            _player.Stats.Set(CharacterStat.Level, 200);
            _player.Stats.Set(CharacterStat.Health, 100);
            _player.Stats.Set(CharacterStat.MaxHealth, 100);
            _player.EnterOnline(_session);
            _session.BindPlayer(_player);
            _player.Playfield = _world;
            _player.Position = new Vector3(GraveAt.xf + 3f, GraveAt.yf, GraveAt.zf);
            players[CharacterId] = _player;
            // The fixture GameData has no organizations, weapons or combo names: what loading it says is not under test.
            Log.Reset();
            OnTick(() =>
            {
                _registry.Register(_player);
                _locality.RegisterDynel(_player);
                _locality.ActivatePlayerVisibility(_player);
            });
        }

        /// <summary>An Ancient Tombstone (body 262645, level 100) of NPC family <paramref name="family"/>.</summary>
        internal NpcCharacter Tombstone(int family, Vector3 at)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = _nextNpc++ }, _items)
            {
                Playfield = _world, Position = at, Name = "Ancient Tombstone"
            };
            npc.Stats.Set(CharacterStat.Level, 100);
            npc.Stats.Set(CharacterStat.MaxHealth, 1000);
            npc.Stats.Set(CharacterStat.Health, 1000);
            npc.Stats.Set(CharacterStat.NPCFamily, family);
            OnTick(() =>
            {
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
            });
            return npc;
        }

        internal Identity GiveBlood(int count)
        {
            if (RealBloodTemplate.Value == null)
                Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (items.dat with template " + BloodOfTheInnocent + ").");
            Item blood = _items.CreateWithNewInstance(BloodOfTheInnocent, BloodOfTheInnocent, 250, ItemSource.Loot, count);
            OnTick(() => Assert.IsTrue(_player.Inventory.Inventory.Add(64, blood)));
            return new Identity { Type = IdentityType.Inventory, Instance = 64 };
        }

        /// <summary>The player selects <paramref name="target"/> and uses the vial in <paramref name="slot"/>, its use time runs out.</summary>
        internal void UseBloodOn(Identity slot, Character target, bool expectRefused = false)
        {
            ItemUseStart start = ItemUseStart.Rejected;
            OnTick(() => start = Begin(slot, target));
            Assert.AreEqual(expectRefused, start == ItemUseStart.Rejected, Log.Problems);
            Finish();
        }

        internal ItemUseStart Begin(Identity slot, Character target)
        {
            _player.SetTarget(target.Identity);
            return _player.Inventory.TryGetUseItem(slot, out Item item) ? _uses.TryBegin(_player, slot, item) : ItemUseStart.Rejected;
        }

        internal void Finish()
        {
            OnTick(() => _uses.Tick(30));
            _flush.HardFlush(_player);
        }

        internal bool HoldsBlood(Identity slot) => _player.Inventory.TryGetUseItem(slot, out Item item) && item.LowId == BloodOfTheInnocent;

        internal List<NpcCharacter> Spawned(string hash)
            => _registry.Dynels().OfType<NpcCharacter>().Where(npc => npc.SpawnHash == hash).ToList();

        internal bool Told(string text)
            => _session.Sent.OfType<FormatFeedbackMessage>().Any(message => message.Message.Contains(text, StringComparison.Ordinal));

        internal void OnTick(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        public void Dispose()
        {
            _flush.Dispose();
            _services.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>The stock Blood Of The Innocent template, read once from the private items.dat.</summary>
    static readonly Lazy<ItemTemplate?> RealBloodTemplate = new(() =>
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        string path = string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, "items.dat");
        if (!File.Exists(path))
            return null;
        foreach (DatItemTemplate entry in ItemsDatReader.Read(path))
            if (entry.ID == BloodOfTheInnocent)
                return DatItemMapper.ToTemplate(entry, entry.Name ?? string.Empty);
        return null;
    });

    sealed class Items : IItemBuilder
    {
        int _next = 810000;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(Interlocked.Increment(ref _next));
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality)
            => lowId == BloodOfTheInnocent && RealBloodTemplate.Value is { } blood ? blood : new ItemTemplate { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class NoTemplates : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = null!;
            return false;
        }

        public ItemTemplate Require(int aoid) => throw new KeyNotFoundException(aoid.ToString());
    }

    sealed class NullInventory : IInventoryRepository
    {
        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => [];
        public int LeaseInstanceIdBlock(int count) => 1;
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => item;
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement) { }
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) { }
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates) { }
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 820000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }

    sealed class Logger : IZoneLogger
    {
        readonly object _sync = new();
        string _problems = string.Empty;

        internal string Problems { get { lock (_sync) return _problems; } }

        internal void Reset()
        {
            lock (_sync)
                _problems = string.Empty;
        }

        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { lock (_sync) _problems += "WARN " + message + Environment.NewLine; }
        public void Error(string message) { lock (_sync) _problems += "ERROR " + message + Environment.NewLine; }
        public void Error(Exception exception, string message) { lock (_sync) _problems += "ERROR " + message + " " + exception + Environment.NewLine; }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        internal readonly List<MessageBody> Sent = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => true;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing, AORebirth.Core.Vector.Quaternion heading) => true;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    /// <summary>Accepts every write: these tests are about what the tick decides, not what is stored.</summary>
    sealed class Persistence : ICharacterCoalesceCommit, IInventoryMutationPersistence, ITradePersistence
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }
        public void Persist(InventoryMutationBatch batch) { }
        public void Persist(TradePersistenceBatch batch) { }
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
