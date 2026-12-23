namespace ZoneEngine_New.Tests;

using System;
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

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Metrics;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Teams;
using ZoneEngine_New.Core.Trade;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// A player uses the ICC shop terminals as placed in the world, with no SQL stock behind them: every terminal opens on
/// stock from its own list, and a purchase and a sale move exactly the shown credits and one item each way, once. Real
/// playfield, items.dat and hashes from the runtime GameData (AO_REBIRTH_GAMEDATA_PATH); only the network and
/// persistence are doubles.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ShopTerminalTradeTests
{
    const int Icc = 655;
    const int Wallet = 500_000_000;

    [TestMethod]
    public void EveryIccTerminalOpensAndABoughtItemSellsBackForLess()
    {
        using var rig = new Rig();
        Playfield icc = rig.Playfield(Icc);
        Player player = rig.Player(880101);
        rig.Enter(player, icc);
        player.Stats.Set(CharacterStat.Cash, Wallet, StatDetail.Base);
        player.Stats.Set(CharacterStat.ComputerLiteracy, 3000, StatDetail.Base);

        VendingMachine[] shops = icc.GetRequiredService<DynelRegistry>().Dynels().OfType<VendingMachine>()
            .Where(machine => machine.OwnerNpc == null && machine.Template.ShopInventory.Count > 0).ToArray();
        Assert.IsTrue(shops.Length >= 10, "Only " + shops.Length + " terminals are placed.");

        int traded = 0;
        foreach (VendingMachine shop in shops)
        {
            Rig.OnTick(icc, () =>
            {
                player.Position = shop.Position;
                Assert.IsTrue(rig.Trade.TryOpenShop(player, shop), shop.Template.Name + " did not open.");
                int pick = shop.Stock.Slots.ToList().FindIndex(slot => slot.Quality < 100);
                if (shop.CurrencyStat == CharacterStat.Cash && pick >= 0 && traded < 5 && BuyAndSellBack(rig, player, shop, pick))
                    traded++;
                rig.Trade.Cancel(player, "next shop");
            });
        }

        Assert.AreEqual(5, traded, "Too few terminals could be traded with.");
    }

    [TestMethod]
    public void AShopWithoutPricesDoesNotOpen()
    {
        using var rig = new Rig();
        Playfield icc = rig.Playfield(Icc);
        Player player = rig.Player(880102);
        rig.Enter(player, icc);
        VendingMachine shop = icc.GetRequiredService<DynelRegistry>().Dynels().OfType<VendingMachine>()
            .First(machine => machine.OwnerNpc == null && machine.Template.ShopInventory.Count > 0);
        Rig.OnTick(icc, () =>
        {
            player.Position = shop.Position;
            shop.Stats.Set(CharacterStat.SellModifier, 0);
            Assert.IsFalse(rig.Trade.TryOpenShop(player, shop), "Everything in it would be free.");
            Assert.IsFalse(rig.Trade.TryGetSession(player, out _));
        });
    }

    /// <summary>The Organization registration shop (81799) charges 2 and names 100: held to its own price it pays 0.</summary>
    [TestMethod]
    public void AShopThatPaysNothingTakesNoItem()
    {
        using var rig = new Rig();
        Playfield icc = rig.Playfield(Icc);
        Player player = rig.Player(880103);
        rig.Enter(player, icc);
        player.Stats.Set(CharacterStat.Cash, Wallet, StatDetail.Base);
        VendingMachine[] shops = icc.GetRequiredService<DynelRegistry>().Dynels().OfType<VendingMachine>()
            .Where(machine => machine.OwnerNpc == null && machine.Template.ShopInventory.Count > 0
                && machine.CurrencyStat == CharacterStat.Cash).ToArray();
        bool offered = false;
        foreach (VendingMachine shop in shops)
        {
            Rig.OnTick(icc, () =>
            {
                player.Position = shop.Position;
                Assert.IsTrue(rig.Trade.TryOpenShop(player, shop));
                HashSet<int> held = player.Inventory.Inventory.Content.Keys.ToHashSet();
                int pick = shop.Stock.Slots.ToList().FindIndex(slot => slot.Quality < 100);
                if (pick >= 0)
                {
                    Send(rig, player, shop.ShopIdentity, TradeAction.AddItem, new Identity { Type = IdentityType.ShopInventory, Instance = pick });
                    Send(rig, player, player.Identity, TradeAction.Accept, default);
                    Send(rig, player, player.Identity, TradeAction.Accept, default);
                }

                rig.Trade.Cancel(player, "bought");
                int[] added = player.Inventory.Inventory.Content.Keys.Where(slot => !held.Contains(slot)).ToArray();
                if (added.Length != 1 || TradeRules.IsNoDrop(player.Inventory.Inventory.Content[added[0]]))
                    return;

                Item item = player.Inventory.Inventory.Content[added[0]];
                Assert.IsTrue(SpinWait.SpinUntil(() => item.IsPersisted, 5000), "The purchase was never stored.");
                shop.Stats.Set(CharacterStat.SellModifier, 2);
                shop.Stats.Set(CharacterStat.BuyModifier, 100);
                int before = Cash(player);
                Assert.IsTrue(rig.Trade.TryOpenShop(player, shop));
                Send(rig, player, player.Identity, TradeAction.AddItem, new Identity { Type = IdentityType.Inventory, Instance = added[0] });
                Send(rig, player, player.Identity, TradeAction.Accept, default);
                Send(rig, player, player.Identity, TradeAction.Accept, default);
                rig.Trade.Cancel(player, "refused");
                Assert.IsTrue(player.Inventory.Inventory.Content.Values.Contains(item), "The shop took the item for nothing.");
                Assert.AreEqual(before, Cash(player));
                Assert.AreEqual(0, rig.Stored.UpdatesOf(item.InstanceId), "Nothing was sold, so nothing is stored.");
                offered = true;
            });
            if (offered)
                break;
        }

        Assert.IsTrue(offered, "No terminal sold an item that can be sold back.");
    }

    /// <summary>Buys one line and sells it back at the same shop. False when the player may not hold or sell the item.</summary>
    static bool BuyAndSellBack(Rig rig, Player player, VendingMachine shop, int pick)
    {
        ShopStockSlot line = shop.Stock.Slots[pick];
        HashSet<int> held = player.Inventory.Inventory.Content.Keys.ToHashSet();
        int before = Cash(player);
        Send(rig, player, shop.ShopIdentity, TradeAction.AddItem, new Identity { Type = IdentityType.ShopInventory, Instance = pick });
        Send(rig, player, player.Identity, TradeAction.Accept, default);
        Send(rig, player, player.Identity, TradeAction.Accept, default);

        int[] added = player.Inventory.Inventory.Content.Keys.Where(slot => !held.Contains(slot)).ToArray();
        if (added.Length == 0)
            return false;
        Assert.AreEqual(1, added.Length, "One purchase, accepted twice, gives one item.");
        Item bought = player.Inventory.Inventory.Content[added[0]];
        Assert.AreEqual((line.LowId, line.HighId, line.Quality), (bought.LowId, bought.HighId, bought.Quality));
        Assert.IsTrue(SpinWait.SpinUntil(() => rig.Stored.InsertsOf(bought.InstanceId) > 0, 5000), "The purchase was never stored.");
        int paid = before - Cash(player);
        Assert.IsTrue(paid >= 0);
        if (TradeRules.IsNoDrop(bought))
            return false;

        SpinWait.SpinUntil(() => bought.IsPersisted, 5000);
        Assert.IsTrue(rig.Trade.TryOpenShop(player, shop));
        Send(rig, player, player.Identity, TradeAction.AddItem, new Identity { Type = IdentityType.Inventory, Instance = added[0] });
        Send(rig, player, player.Identity, TradeAction.Accept, default);
        Send(rig, player, player.Identity, TradeAction.Accept, default);
        Assert.IsFalse(player.Inventory.Inventory.Content.Values.Contains(bought), "The sold item stayed with the player.");
        Assert.IsTrue(Cash(player) <= before, shop.Template.Name + " paid more than it charged.");
        Assert.IsTrue(SpinWait.SpinUntil(() => rig.Stored.UpdatesOf(bought.InstanceId) > 0, 5000), "The sale was never stored.");
        Assert.AreEqual((1, 1), (rig.Stored.InsertsOf(bought.InstanceId), rig.Stored.UpdatesOf(bought.InstanceId)), "Each side is stored once.");
        return true;
    }

    static int Cash(Player player) => player.Stats.GetOrZero(CharacterStat.Cash);

    static void Send(Rig rig, Player player, Identity target, TradeAction action, Identity container)
        => rig.Trade.Handle(player, new TradeMessage { Identity = player.Identity, Target = target, Action = action, Container = container });

    static object Field(object target, string name)
        => typeof(Playfield).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    sealed class Rig : IDisposable
    {
        readonly Dictionary<Player, Session> _sessions = new();
        readonly ItemBuilder _items;

        internal PlayfieldManager Manager { get; }

        internal TradeService Trade { get; }

        internal Persistence Stored { get; } = new();

        internal Rig()
        {
            var logger = new StubLogger();
            var data = new GameDataStore(logger);
            if (!Directory.Exists(Path.Combine(data.RootPath, GameDataPaths.PlayfieldRelativeDirectory(Icc))))
                Assert.Inconclusive("The runtime GameData at " + data.RootPath + " lacks playfield " + Icc + ".");
            var templates = new ItemTemplateCatalog(data, logger);
            var ids = new InstanceIds();
            _items = new ItemBuilder(templates, ids, logger);
            PlayfieldManager? manager = null;
            var lazy = new Lazy<PlayfieldManager>(() => manager ?? throw new InvalidOperationException("The manager is not built yet."));
            Persistence persistence = Stored;
            var flush = new InventoryFlushService(lazy, persistence, logger);
            var actions = new InventoryActionService(persistence, flush, ids, logger);
            var minter = new HashItemMinter(data, templates, _items);
            var teams = new TeamService(dispatchOnOwner: (player, action) => player.Playfield?.DispatchPlayerProjection(player, action));
            var inventory = new Inventory();
            manager = new PlayfieldManager(logger, new MessageRouter([], logger), new PlayerHydrator(_items, data), data, _items, minter,
                inventory, ids, new InventoryMoveService(logger, flush, actions), flush,
                Trade = new TradeService(logger, data, templates, minter, ids, flush, persistence), Blank<CharacterSnapshotService>(),
                new PlayfieldMetricsRegistry(), teams, templates, summons: new SummonService(lazy));
            Manager = manager;
        }

        internal Playfield Playfield(int id) => Manager.GetOrCreate(id);

        /// <summary>A player in play, on no playfield yet.</summary>
        internal Player Player(int id)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new StubLogger(), _items)
            {
                FirstName = "Shopper" + id,
                Name = "Shopper" + id
            };
            player.LastName = "Tester";
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            foreach (CharacterStat stat in CharacterHydrationValidator.RequiredSpawnStats)
                player.Stats.Set(stat, 100, StatDetail.Base);
            player.Stats.Set(CharacterStat.Flags, 0, StatDetail.Base);
            player.Stats.Set(CharacterStat.VisualFlags, 0, StatDetail.Base);
            player.Stats.Set(CharacterStat.Expansion, 0, StatDetail.Base);
            player.Stats.Set(CharacterStat.Breed, 1, StatDetail.Base);
            player.Stats.Set(CharacterStat.Sex, 1, StatDetail.Base);
            player.Stats.Set(CharacterStat.Race, 1, StatDetail.Base);
            player.Stats.Set(CharacterStat.Profession, 1, StatDetail.Base);
            player.Stats.Set(CharacterStat.Side, 1, StatDetail.Base);
            player.Stats.Set(CharacterStat.TitleLevel, 1, StatDetail.Base);
            player.Stats.Set(CharacterStat.HeadMesh, 40683, StatDetail.Base);
            player.Stats.Set(CharacterStat.MaxNCU, 1200, StatDetail.Base);
            player.Stats.Set(CharacterStat.Level, 60, StatDetail.Base);
            player.Rebase();
            player.Session = session;
            session.BindPlayer(player);
            Manager.RegisterPlayer(player);
            _sessions[player] = session;
            return player;
        }

        /// <summary>
        /// A zone change into <paramref name="destination"/>: the destination registers the player on its tick, then
        /// the client finishes loading and reconnects.
        /// </summary>
        internal void Enter(Player player, Playfield destination)
        {
            Session session = _sessions[player];
            session.State = SessionState.Loading;
            OnTick(destination, () => destination.GetRequiredService<SpawnService>()
                .ArriveFromTransfer(player, destination.SnapFeetToFloor(new Vector3(200, 10, 200))));
            Reconnect(player, destination, session);
        }

        static void Reconnect(Player player, Playfield playfield, Session session)
        {
            session.State = SessionState.Loading;
            OnTick(playfield, () => playfield.GetRequiredService<SpawnService>().CompletePendingReconnect(session,
                new PendingReconnectInboundItem { Session = session, CharacterId = player.Identity.Instance }));
        }

        internal static void OnTick(Playfield playfield, Action work)
        {
            lock ((Lock)Field(playfield, "_tickSync"))
                work();
        }

        public void Dispose()
        {
            foreach (Player player in _sessions.Keys)
            {
                player.Playfield?.GetService<DynelRegistry>()?.UnregisterExact(player);
                Manager.UnregisterPlayer(player);
            }
        }
    }

    sealed class Session : IZoneSession
    {
        internal readonly List<MessageBody> Sent = new();
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing, AORebirth.Core.Vector.Quaternion heading) => false;
        public void SendIntrazoneTeleport(Vector3 landing, AORebirth.Core.Vector.Quaternion heading, int destinationKey) { }
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Sent.Add(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    /// <summary>Records what each shop trade stores.</summary>
    sealed class Persistence : ICharacterCoalesceCommit, IInventoryMutationPersistence, ITradePersistence
    {
        readonly List<TradePersistenceBatch> _trades = new();

        internal int InsertsOf(int item) { lock (_trades) return _trades.Sum(batch => batch.Inserts.Count(row => row.InstanceId == item)); }

        internal int UpdatesOf(int item) { lock (_trades) return _trades.Sum(batch => batch.Updates.Count(row => row.InstanceId == item)); }

        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }
        public void Persist(InventoryMutationBatch batch) { }
        public void Persist(TradePersistenceBatch batch) { lock (_trades) _trades.Add(batch); }
    }

    sealed class StubLogger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) => throw new AssertFailedException(message, exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    /// <summary>Nothing is stored before the trade.</summary>
    sealed class Inventory : IInventoryRepository
    {
        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => [];
        public int LeaseInstanceIdBlock(int count) => throw new NotSupportedException();
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => throw new AssertFailedException("A shop trade does not write here.");
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement)
            => throw new AssertFailedException("A shop trade does not write here.");
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) => throw new AssertFailedException("A shop trade does not write here.");
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates)
            => throw new AssertFailedException("A shop trade does not write here.");
    }

    sealed class InstanceIds : IItemInstanceIdAllocator
    {
        int _next = 710000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }
}
