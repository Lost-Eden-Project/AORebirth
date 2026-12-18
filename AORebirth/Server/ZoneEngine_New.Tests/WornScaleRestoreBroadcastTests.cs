namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #996 (team request #175): a Yalmaha's OnWear TempChange (ChangeVariable 53110) sets Scale 20. The client undoes it
/// on the TemplateAction Remove only where the TempChange ran, so a watcher that saw the rider spawn already mounted (Scale
/// 20 in the SimpleCharFullUpdate) kept the rider at 20 % after the dismount. The server now tells the players around the
/// restored Scale after the Remove. Each test drives the engine's move handler the way a client request reaches it.
/// </summary>
[TestClass]
public sealed class WornScaleRestoreBroadcastTests
{
    const int PlayfieldId = 4996;
    const int RiderId = 52996001;
    const int WatcherId = 52996002;
    const int MountSlot = 3;
    const int MountedScale = 20;
    const int NormalScale = 100;

    [TestMethod]
    public void WatcherIsToldTheRestoredScaleAfterTheDismountRemove()
    {
        using var rig = new Rig();
        Item mount = rig.Mount(64, 52996101);
        rig.Equip(64);
        Assert.AreSame(mount, rig.WornArmor());
        Assert.AreEqual(MountedScale, rig.Rider.Stats.GetOrZero(CharacterStat.Scale), "the rider is mounted");

        // The watcher meets the rider already mounted: from here it only knows Scale 20, with no TempChange to undo.
        rig.WatcherSession.Bodies.Clear();
        rig.Unequip(70);

        Assert.AreSame(mount, rig.Rider.Inventory.Inventory.Content[70], "the mount came back to the inventory");
        Assert.AreEqual(NormalScale, rig.Rider.Stats.GetOrZero(CharacterStat.Scale));
        List<MessageBody> seen = rig.WatcherSession.Bodies;
        int remove = seen.FindIndex(b => b is TemplateActionMessage t && t.Identity == rig.Rider.Identity
            && t.Action == TemplateActionType.Remove);
        Assert.IsTrue(remove >= 0, "the watcher sees the TemplateAction Remove");
        int restored = seen.FindIndex(b => b is StatMessage s && s.Identity == rig.Rider.Identity
            && s.Stats.Any(p => (int)p.Value1 == (int)CharacterStat.Scale && p.Value2 == NormalScale));
        Assert.IsTrue(restored > remove, "the restored Scale reaches the watcher after the Remove, so nothing undoes it");
        Assert.AreEqual(NormalScale, LastSeenScale(rig.RiderSession, rig.Rider), "the rider's own client ends on 100 too");
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void MountingLeavesTheWatcherOnTheMountedScale()
    {
        using var rig = new Rig();
        rig.Mount(64, 52996102);
        rig.WatcherSession.Bodies.Clear();

        rig.Equip(64);

        Assert.AreEqual(MountedScale, LastSeenScale(rig.WatcherSession, rig.Rider));
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void ARebaseThatLeavesScaleAloneSendsNoScale()
    {
        using var rig = new Rig();
        rig.WatcherSession.Bodies.Clear();

        rig.Owner(() => rig.Rider.Rebase());

        Assert.IsFalse(rig.WatcherSession.Bodies.OfType<StatMessage>().Any(s => s.Identity == rig.Rider.Identity
            && s.Stats.Any(p => (int)p.Value1 == (int)CharacterStat.Scale)));
    }

    static int LastSeenScale(CaptureSession session, Dynel subject)
        => (int)session.Bodies.OfType<StatMessage>().Where(m => m.Identity == subject.Identity)
            .SelectMany(m => m.Stats).Last(s => (int)s.Value1 == (int)CharacterStat.Scale).Value2;

    static Identity Inventory(int slot) => new() { Type = IdentityType.Inventory, Instance = slot };

    sealed class Rig : IDisposable
    {
        readonly Logger _log = new();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly Playfield _world = Blank<Playfield>();
        readonly DynelRegistry _registry = new();
        readonly PlayfieldLocality _locality = new(PlayfieldId, null);
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly Store _store = new();
        readonly InventoryFlushService _flush;
        readonly InventoryMoveService _moves;

        internal readonly CaptureSession RiderSession = new();
        internal readonly CaptureSession WatcherSession = new();
        internal readonly Player Rider;
        internal readonly Player Watcher;

        internal Rig()
        {
            Rider = AddPlayer(RiderId, "Rider", RiderSession, new Vector3(10, 0, 10));
            Watcher = AddPlayer(WatcherId, "Watcher", WatcherSession, new Vector3(12, 0, 10));

            Player rider = Rider;
            _flush = new InventoryFlushService(_ => null, () => [rider], _store, _log);
            var actions = new InventoryActionService(_store, _flush, new Ids(), _log);
            _moves = new InventoryMoveService(_log, _flush, actions);

            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", new Dictionary<int, Player>());
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [PlayfieldId] = _world });
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = PlayfieldId });
            Set(_world, "<ResourceId>k__BackingField", PlayfieldId);
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", _log);
            Set(_world, "_playfieldManager", _manager);
            Set(_world, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            _services = new ServiceCollection().AddSingleton(_registry).AddSingleton(_locality).AddSingleton(_flush)
                .AddSingleton(actions).AddSingleton(_moves).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);

            foreach (Player player in new[] { Rider, Watcher })
            {
                player.Playfield = _world;
                _manager.RegisterPlayer(player);
                _registry.Register(player);
                _locality.RegisterDynel(player);
            }

            Owner(() =>
            {
                _locality.ActivatePlayerVisibility(Rider);
                _locality.ActivatePlayerVisibility(Watcher);
            });
            Assert.IsTrue(_locality.IsVisibleTo(Rider, Watcher));
        }

        Player AddPlayer(int id, string name, CaptureSession session, Vector3 at)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, _log, _items) { FirstName = name };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.Level, 60);
            player.Stats.Set(CharacterStat.Profession, 3);
            player.Stats.Set(CharacterStat.Scale, NormalScale);
            player.Position = at;
            player.EnterOnline(session);
            return player;
        }

        int ArmorSlot => Rider.Inventory.Armor.Offset + MountSlot - 1;

        internal Item? WornArmor() => Rider.Inventory.Armor.Content.GetValueOrDefault(ArmorSlot);

        /// <summary>A worn mount whose OnWear is the Yalmaha's TempChange: ChangeVariable Scale 20.</summary>
        internal Item Mount(int slot, int instanceId)
        {
            int lowId = 5400 + slot;
            Item item = _items.Create(lowId, lowId, 50, ItemSource.Loot, instanceId: instanceId);
            item.Definition.Stats[CharacterStat.ItemClass] = (int)ItemClass.Armor;
            item.Definition.Stats[CharacterStat.Slot] = 1 << MountSlot;
            item.Definition.Stats[CharacterStat.Can] = unchecked((int)CanFlags.Wear);
            item.Definition.Stats[CharacterStat.EquipDelay] = 50;
            item.Definition.SpellList[EventType.OnWear] =
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.ChangeVariable,
                    Arguments = [(int)CharacterStat.Scale, MountedScale]
                }
            ];
            item.IsPersisted = true;
            Assert.IsTrue(Rider.Inventory.Inventory.Add(slot, item));
            _store.Seed(item.InstanceId);
            return item;
        }

        internal void Equip(int inventorySlot)
        {
            Move(Inventory(inventorySlot), ArmorSlot);
            Tick(1.0);
        }

        internal void Unequip(int inventorySlot)
        {
            Move(new Identity { Type = IdentityType.ArmorPage, Instance = ArmorSlot }, inventorySlot);
            Tick(1.0);
        }

        void Move(Identity source, int targetPlacement) => Owner(() => _moves.Handle(Rider, new ClientMoveItemToInventory
        {
            Identity = Rider.Identity, SourceContainer = source, Slot = targetPlacement
        }));

        void Tick(double seconds) => Owner(() => _moves.Tick(_world, seconds));

        internal void Owner(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        internal void AssertNoFailure()
        {
            Assert.AreEqual(string.Empty, _log.Problems);
            Assert.IsFalse(Rider.IsPersistenceQuarantined);
            Assert.IsFalse(_moves.HasPending(RiderId), "no equip is left pending");
        }

        public void Dispose()
        {
            _flush.Dispose();
            _services.Dispose();
        }

        static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

        static object Get(object target, string name)
            => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

        static void Set(object target, string name, object value)
            => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    }

    sealed class Store : ICharacterCoalesceCommit, ITradePersistence, IInventoryMutationPersistence
    {
        readonly ConcurrentDictionary<int, bool> _rows = new();

        internal void Seed(int instanceId) => _rows[instanceId] = true;

        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks)
        {
            foreach (ItemInstanceRecord insert in inserts)
                _rows[insert.InstanceId] = true;
        }

        public void Persist(TradePersistenceBatch batch) { }

        public void Persist(InventoryMutationBatch batch) { }
    }

    sealed class Logger : IZoneLogger
    {
        readonly object _sync = new();
        string _problems = string.Empty;

        internal string Problems { get { lock (_sync) return _problems; } }

        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { lock (_sync) _problems += "WARN " + message + Environment.NewLine; }
        public void Error(string message) { lock (_sync) _problems += "ERROR " + message + Environment.NewLine; }
        public void Error(Exception exception, string message) { lock (_sync) _problems += "ERROR " + message + " " + exception + Environment.NewLine; }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    internal sealed class CaptureSession : IZoneSession
    {
        internal readonly List<MessageBody> Bodies = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => throw new NotSupportedException();
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Bodies.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Items : IItemBuilder
    {
        int _next = 52996700;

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

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 52996900;
        public int Allocate() => Interlocked.Increment(ref _next);
    }
}
