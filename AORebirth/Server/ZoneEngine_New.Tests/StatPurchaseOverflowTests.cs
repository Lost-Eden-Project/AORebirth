namespace ZoneEngine_New.Tests;

using System;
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
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Trade;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// A purchase for a stat at a terminal (the ICC Commendations shop's <c>player.purchase</c>, run by
/// <see cref="TradeService.BuyForStat"/> on the tick) when the inventory is full: the item goes to overflow, the stat
/// is paid, the item is stored where memory holds it, and the client is shown its overflow window, so the item is not
/// lost from view (rubi-ka.org bug 842: two NCUs bought with one free slot cost two but showed one). With overflow
/// full too, nothing is paid and nothing is sent.
/// </summary>
[TestClass]
public sealed class StatPurchaseOverflowTests
{
    const int CharacterId = 7101;
    const int PlayfieldId = 4582;
    const int TerminalTemplate = 303217;
    const int TerminalInstance = 0x7C000101;
    const int NcuLowId = 161979;
    const int Price = 20;
    const int OverflowWindowHandle = 0x6E;
    static readonly CharacterStat Commendations = (CharacterStat)695;

    [TestMethod]
    public void ASecondPurchaseWithOneFreeSlotLandsInOverflowAndTheWindowIsShown()
    {
        using var rig = new Rig();
        rig.Fill(rig.Player.Inventory.Inventory, leaveFree: 1);
        rig.Player.Stats.Set(Commendations, 100, StatDetail.Base);

        Assert.AreEqual(PurchaseStatus.Bought, rig.Buy(), "the first NCU takes the free slot");
        Assert.AreEqual(PurchaseStatus.Bought, rig.Buy(), "the second NCU goes to overflow");

        Assert.AreEqual(100 - 2 * Price, rig.Player.Stats.GetOrZero(Commendations, StatDetail.Base), "both are paid for, once each");
        Item first = rig.Player.Inventory.Inventory.Content.Values.Single(item => item.LowId == NcuLowId);
        (int overflowSlot, Item second) = rig.Player.Inventory.Overflow.Content.Select(entry => (entry.Key, entry.Value)).Single();
        Assert.AreEqual(NcuLowId, second.LowId);
        Assert.IsTrue(first.IsPersisted && second.IsPersisted);

        MessageBody[] sent = rig.Session.Sent.ToArray();
        int arrival = Array.FindIndex(sent, m => m is TemplateActionMessage { Action: TemplateActionType.Overflow });
        Assert.IsTrue(arrival >= 0, "the overflow arrival is announced");
        int window = Array.FindIndex(sent, m => m is InventoryUpdateMessage { Handle: OverflowWindowHandle });
        Assert.IsTrue(window > arrival, "the overflow window is sent after the arrival; without it the client shows nothing (bug 842)");
        var shown = (InventoryUpdateMessage)sent[window];
        Assert.AreEqual(rig.Player.Identity, shown.InventoryIdentity);
        Assert.IsTrue(shown.Items.Any(slot => slot.Placement == overflowSlot && slot.ItemLowId == NcuLowId), "the window holds the second NCU");

        rig.Store();
        rig.Db.AssertRow(first, (int)IdentityType.Inventory, CharacterId, rig.Player.Inventory.Inventory.Content.Single(e => ReferenceEquals(e.Value, first)).Key);
        rig.Db.AssertRow(second, (int)IdentityType.OverflowWindow, CharacterId, overflowSlot);
        Assert.AreEqual(100 - 2 * Price, rig.Db.Stat(CharacterId, Commendations), "storage holds the paid balance");
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    [TestMethod]
    public void NoRoomInInventoryOrOverflowPaysNothingAndSendsNothing()
    {
        using var rig = new Rig();
        rig.Fill(rig.Player.Inventory.Inventory);
        rig.Fill(rig.Player.Inventory.Overflow);
        rig.Player.Stats.Set(Commendations, 100, StatDetail.Base);
        int before = rig.Session.Sent.Count;

        Assert.AreEqual(PurchaseStatus.NoRoom, rig.Buy());

        Assert.AreEqual(100, rig.Player.Stats.GetOrZero(Commendations, StatDetail.Base), "nothing is paid for an item that cannot be delivered");
        Assert.IsFalse(rig.Player.Inventory.Inventory.Content.Values.Concat(rig.Player.Inventory.Overflow.Content.Values).Any(i => i.LowId == NcuLowId));
        Assert.AreEqual(before, rig.Session.Sent.Count, "the client is told nothing");
        rig.Store();
        Assert.IsFalse(rig.Db.Rows().Any(row => row.Key >= Ids.First), "no row was written");
    }

    [TestMethod]
    public void TooFewCommendationsPaysNothing()
    {
        using var rig = new Rig();
        rig.Player.Stats.Set(Commendations, Price - 1, StatDetail.Base);

        Assert.AreEqual(PurchaseStatus.Insufficient, rig.Buy());

        Assert.AreEqual(Price - 1, rig.Player.Stats.GetOrZero(Commendations, StatDetail.Base));
        Assert.AreEqual(0, rig.Player.Inventory.Inventory.Content.Count + rig.Player.Inventory.Overflow.Content.Count);
    }

    sealed class Rig : IDisposable
    {
        internal readonly Player Player;
        internal readonly Session Session = new();
        internal readonly Store Db = new();
        internal readonly Logger Log = new();
        internal readonly TradeService Trades;
        readonly InventoryFlushService _flush;
        readonly Items _items = new();
        readonly Playfield _world = Blank<Playfield>();
        readonly DynelRegistry _registry = new();
        readonly Lock _tick = new();
        readonly Terminal _terminal;

        internal Rig()
        {
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
            Set(_world, "<ResourceId>k__BackingField", PlayfieldId);
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", Log);
            Set(_world, "_tickSync", _tick);
            var locality = new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(PlayfieldId, null);
            Set(_world, "_serviceProvider", new ServiceCollection().AddSingleton(_registry).AddSingleton(locality).BuildServiceProvider());

            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = CharacterId }, Log, _items) { FirstName = "Buyer", Name = "Buyer" };
            Player.Inventory.Apply(new CharacterHydrationResult(), CharacterId, _items);
            Player.Stats.Set(CharacterStat.Level, 100);
            Player.Stats.Set(CharacterStat.Health, 100);
            Player.Stats.Set(CharacterStat.MaxHealth, 100);
            Player.Stats.Set(CharacterStat.Cash, 1000, StatDetail.Base);
            Player.EnterOnline(Session);
            Session.BindPlayer(Player);
            Player.Playfield = _world;
            Player.Position = new Vector3(101, 10, 100);
            _registry.Register(Player);

            _terminal = new Terminal(new Identity { Type = IdentityType.VendingMachine, Instance = TerminalInstance },
                new ItemTemplate { Id = TerminalTemplate, Quality = 1, Name = "ICC Reward Terminal" }) { Playfield = _world, Position = new Vector3(100, 10, 100) };
            _registry.Register(_terminal);

            _flush = new InventoryFlushService(id => id == CharacterId ? Player : null, () => [Player], Db, Log);
            IGameData data = DispatchProxy.Create<IGameData, Refuse>();
            var templates = new Templates();
            Trades = new TradeService(Log, data, templates, new HashItemMinter(data, templates, _items), new Ids(), _flush, Db);
        }

        /// <summary>One purchase as the module's <c>player.purchase</c> runs it: on the playfield tick, at the ICC terminal.</summary>
        internal PurchaseStatus Buy()
        {
            lock (_tick)
                return Trades.BuyForStat(Player, _terminal.Identity, NcuLowId, NcuLowId, 100, Commendations, Price, new[] { TerminalTemplate });
        }

        /// <summary>Stored items in every slot of <paramref name="page"/> but <paramref name="leaveFree"/>.</summary>
        internal void Fill(Container page, int leaveFree = 0)
        {
            while (Enumerable.Range(page.Offset, page.Capacity).Count(slot => !page.Content.ContainsKey(slot)) > leaveFree)
            {
                int slot = page.FindFreeSlot();
                Item item = _items.CreateWithNewInstance(5000, 5000, 1, ItemSource.Loot);
                item.IsPersisted = true;
                Assert.IsTrue(page.Add(slot, item), "slot " + slot + " is free");
                Db.Seed(item, (int)page.Identity.Type, CharacterId, slot);
            }
        }

        /// <summary>Runs the player's write-behind lane.</summary>
        internal void Store() => _flush.HardFlush(Player);

        public void Dispose() => _flush.Dispose();
    }

    /// <summary>A shop terminal: a static dynel made from an item template, as the ICC terminals are.</summary>
    sealed class Terminal(Identity identity, ItemTemplate template) : StaticDynel(identity, template);

    /// <summary>item_instances and the character's currency as the DAO writes them in the purchase's one transaction.</summary>
    sealed class Store : ICharacterCoalesceCommit, ITradePersistence, IInventoryMutationPersistence
    {
        readonly object _sync = new();
        readonly Dictionary<int, (int Type, int Owner, int Slot)> _rows = new();
        readonly Dictionary<(int Character, CharacterStat Stat), int> _stats = new();

        internal KeyValuePair<int, (int Type, int Owner, int Slot)>[] Rows()
        {
            lock (_sync)
                return [.. _rows];
        }

        internal int Stat(int character, CharacterStat stat)
        {
            lock (_sync)
                return _stats.TryGetValue((character, stat), out int value) ? value : -1;
        }

        internal void Seed(Item item, int type, int owner, int slot)
        {
            lock (_sync)
                _rows.Add(item.InstanceId, (type, owner, slot));
        }

        internal void AssertRow(Item item, int type, int owner, int slot)
        {
            lock (_sync)
            {
                Assert.IsTrue(_rows.TryGetValue(item.InstanceId, out var row), "No row for item " + item.InstanceId + ".");
                Assert.AreEqual((type, owner, slot), row, "Row of item " + item.InstanceId);
            }
        }

        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks)
            => Write(inserts, updates);

        public void Persist(TradePersistenceBatch batch)
        {
            lock (_sync)
            {
                Write(batch.Inserts, batch.Updates);
                foreach (TradeCharacterWrite character in batch.Characters)
                {
                    _stats[(character.CharacterId, CharacterStat.Cash)] = character.Cash;
                    if (character.CurrencyStat != 0)
                        _stats[(character.CharacterId, (CharacterStat)character.CurrencyStat)] = character.CurrencyValue;
                }
            }
        }

        public void Persist(InventoryMutationBatch batch) => Write(batch.Inserts, batch.Locations);

        void Write(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates)
        {
            lock (_sync)
            {
                foreach (ItemLocationUpdate update in updates)
                    if (!_rows.ContainsKey(update.InstanceId))
                        throw new InvalidOperationException("UpdateLocations found no row for InstanceId=" + update.InstanceId);
                foreach (ItemInstanceRecord insert in inserts)
                    if (_rows.ContainsKey(insert.InstanceId))
                        throw new InvalidOperationException("Duplicate insert for InstanceId=" + insert.InstanceId);
                foreach (ItemInstanceRecord insert in inserts)
                    _rows[insert.InstanceId] = (insert.ContainerType, insert.ContainerInstance, insert.ContainerPlacement);
                foreach (ItemLocationUpdate update in updates)
                    _rows[update.InstanceId] = (update.ContainerType, update.ContainerInstance, update.ContainerPlacement);
            }
        }
    }

    /// <summary>Game data the purchase never reads; any read fails the test.</summary>
    public class Refuse : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new NotSupportedException("Game data is not part of this test: " + targetMethod?.Name);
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

    sealed class Session : IZoneSession
    {
        /// <summary>What the client was told, in order.</summary>
        internal readonly List<MessageBody> Sent = [];

        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { lock (Sent) Sent.Add(body); }
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Items : IItemBuilder
    {
        int _next = 51222700;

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

    sealed class Templates : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = null!;
            return false;
        }

        public ItemTemplate Require(int aoid) => throw new KeyNotFoundException(aoid.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        internal const int First = 51300001;
        int _next = First - 1;
        public int Allocate() => Interlocked.Increment(ref _next);
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

    static FieldInfo Field(Type type, string name)
    {
        for (Type? at = type; at != null; at = at.BaseType)
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is FieldInfo field)
                return field;
        throw new MissingFieldException(type.Name, name);
    }
}
