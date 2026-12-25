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
/// A client that crashed and logged back in before its character left the playfield reconnects into the retained
/// player (<see cref="SpawnService.CompletePendingReconnect"/>). That client is new: it knows none of the bags the old
/// one was shown. The first Use on a bag (GenericCmd Use on its inventory slot, through the real handler) must introduce
/// the bag again (ChestFullUpdate + InventoryUpdate), not only send an open or close action for a bag the client never
/// got; before the fix the bags did not open until the player zoned. Real playfield and items.dat from the runtime
/// GameData (AO_REBIRTH_GAMEDATA_PATH); only the network and persistence are doubles.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class BackpackCrashReconnectTests
{
    const int RubiKa = 100;
    const int BagLowId = 99228;
    const int BagId = 51770100;

    [TestMethod]
    public void A_bag_left_open_at_the_crash_opens_with_its_contents_after_the_relog()
        => AssertBagIntroducedAfterCrash(closeBeforeCrash: false);

    [TestMethod]
    public void A_bag_closed_before_the_crash_opens_with_its_contents_after_the_relog()
        => AssertBagIntroducedAfterCrash(closeBeforeCrash: true);

    [TestMethod]
    public void A_bag_opened_twice_in_one_session_is_introduced_once()
    {
        using var w = new Rig();
        Player player = w.Player(2);
        w.Enter(player, w.Playfield(RubiKa));
        Identity slot = w.CarryBag(player);

        w.Use(player, slot);
        w.Use(player, slot);
        w.Sent(player).Clear();
        w.Use(player, slot);

        Assert.AreEqual(0, w.Sent(player).OfType<ChestFullUpdateMessage>().Count(),
            "a bag the client already knows only opens; its contents are not sent again");
    }

    /// <summary>
    /// Team request 221: every world entry tells the client how long a temporary item has left, after the character's own
    /// SimpleCharFullUpdate (the item needs its owner) and before the FullCharacter whose slot names it.
    /// </summary>
    [TestMethod]
    public void A_temporary_item_is_announced_between_the_character_and_its_inventory_on_every_entry()
    {
        using var w = new Rig();
        Player player = w.Player(3);
        Playfield rubiKa = w.Playfield(RubiKa);
        Item pass = w.CarryPass(player, TimeSpan.FromSeconds(60));

        w.Enter(player, rubiKa);
        AssertAnnounced(w.Sent(player));
        AssertAnnounced(w.Crash(player, rubiKa).Sent);

        void AssertAnnounced(List<MessageBody> sent)
        {
            SimpleItemFullUpdateMessage update = sent.OfType<SimpleItemFullUpdateMessage>().Single(message => message.Identity == pass.Identity);
            int at = sent.IndexOf(update);
            Assert.IsTrue(sent.FindIndex(message => message is SimpleCharFullUpdateMessage) is var self and >= 0 && self < at);
            Assert.IsTrue(at < sent.FindIndex(message => message is FullCharacterMessage), "before FullCharacter");
            Assert.IsTrue(update.Stats.Single(stat => (int)stat.Value1 == 8).Value2 is > 4000 and <= 6000);
        }
    }

    /// <summary>
    /// Reconnecting with only a pet in the fight brought the zone-in protection back, and the pet shares it: it fought
    /// on and could not be hurt, for as long as its owner kept reconnecting.
    /// </summary>
    [TestMethod]
    public void Reconnecting_while_a_pet_fights_brings_no_protection()
    {
        using var w = new Rig();
        Player player = w.Player(2);
        Playfield playfield = w.Playfield(RubiKa);
        w.Enter(player, playfield);
        w.Crash(player, playfield);
        Assert.IsTrue(player.InZoneInGrace(DateTime.UtcNow), "out of combat a loading client is protected");

        var items = new StubItemBuilder();
        var pet = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 6001 }, items);
        var mob = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 7001 }, items);
        foreach (CharacterStat stat in new[] { CharacterStat.MaxHealth, CharacterStat.Health })
            pet.Stats.Set(stat, 1000, StatDetail.Base);
        pet.BindPet(new ZoneEngine_New.Core.Pets.PetController(player, ZoneEngine_New.Core.Pets.PetTypes.Attack, "EMEN", 60, expiresUtc: null));
        player.OwnedPets.Add(pet);
        typeof(Character).GetMethod("AddAttacker", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(pet, [mob]);
        Assert.IsTrue(pet.IsInCombat);
        Assert.IsFalse(player.IsInCombat);
        w.Crash(player, playfield);
        Assert.IsFalse(player.InZoneInGrace(DateTime.UtcNow));
        player.OwnedPets.Remove(pet);
    }

    static void AssertBagIntroducedAfterCrash(bool closeBeforeCrash)
    {
        using var w = new Rig();
        Player player = w.Player(1);
        Playfield rubiKa = w.Playfield(RubiKa);
        w.Enter(player, rubiKa);
        Identity slot = w.CarryBag(player);

        w.Use(player, slot);
        Assert.AreEqual(1, w.Sent(player).OfType<ChestFullUpdateMessage>().Count(), "the first open introduces the bag");
        if (closeBeforeCrash)
            w.Use(player, slot);

        Session fresh = w.Crash(player, rubiKa);
        Assert.AreEqual(SessionState.InPlay, fresh.State, "the relog completes");
        Assert.AreSame(fresh, player.Session, "the new connection owns the character");

        fresh.Sent.Clear();
        w.Use(player, slot);

        Assert.AreEqual(1, fresh.Sent.OfType<ChestFullUpdateMessage>().Count(),
            "the new client is given the bag again on its first use");
        Assert.IsTrue(fresh.Sent.OfType<InventoryUpdateMessage>().Any(), "and the bag's inventory, so its window opens");
        Assert.IsTrue(player.Inventory.TryGetBackpackPage(new Identity { Type = IdentityType.Container, Instance = BagId },
            out Container page) && page.IsOpen, "the server sees the bag open");
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static object Field(object target, string name)
        => typeof(Playfield).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    sealed class Rig : IDisposable
    {
        readonly Dictionary<Player, Session> _sessions = new();
        readonly ItemBuilder _items;
        readonly GenericCmdMessageHandler _handler;

        internal PlayfieldManager Manager { get; }

        internal Rig()
        {
            var logger = new StubLogger();
            var data = new GameDataStore(logger);
            if (!Directory.Exists(Path.Combine(data.RootPath, GameDataPaths.PlayfieldRelativeDirectory(RubiKa))))
                Assert.Inconclusive("The runtime GameData at " + data.RootPath + " lacks playfield " + RubiKa + ".");
            var templates = new ItemTemplateCatalog(data, logger);
            if (!templates.TryGet(BagLowId, out _))
                Assert.Inconclusive("The runtime items.dat lacks the backpack " + BagLowId + ".");
            var ids = new InstanceIds();
            _items = new ItemBuilder(templates, ids, logger);
            PlayfieldManager? manager = null;
            var lazy = new Lazy<PlayfieldManager>(() => manager ?? throw new InvalidOperationException("The manager is not built yet."));
            var persistence = new Persistence();
            var flush = new InventoryFlushService(lazy, persistence, logger);
            var actions = new InventoryActionService(persistence, flush, ids, logger);
            var minter = new HashItemMinter(data, templates, _items);
            var teams = new TeamService(dispatchOnOwner: (player, action) => player.Playfield?.DispatchPlayerProjection(player, action));
            var inventory = new Inventory();
            manager = new PlayfieldManager(logger, new MessageRouter([], logger), new PlayerHydrator(_items, data), data, _items, minter,
                inventory, ids, new InventoryMoveService(logger, flush, actions), flush,
                new TradeService(logger, data, templates, minter, ids, flush, persistence), Blank<CharacterSnapshotService>(),
                new PlayfieldMetricsRegistry(), teams, templates, summons: new SummonService(lazy));
            Manager = manager;
            _handler = new GenericCmdMessageHandler(inventory, _items);
        }

        internal Playfield Playfield(int id) => Manager.GetOrCreate(id);

        /// <summary>A level 60 player in play, on no playfield yet.</summary>
        internal Player Player(int id)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new StubLogger(), _items)
            {
                FirstName = "Bagger" + id,
                Name = "Bagger" + id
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

        /// <summary>A stored backpack in the player's inventory; returns its inventory slot.</summary>
        internal Identity CarryBag(Player player)
        {
            var bagIdentity = new Identity { Type = IdentityType.Container, Instance = BagId };
            Container inventory = player.Inventory.Inventory;
            int slot = inventory.FindFreeSlot();
            Item bag = _items.Create(BagLowId, BagLowId, 1, ItemSource.Loot, instanceId: BagId, identity: bagIdentity);
            bag.IsPersisted = true;
            Assert.IsTrue(inventory.Add(slot, bag));
            if (!bag.IsBackpackUse)
                Assert.Inconclusive("Item " + BagLowId + " in the runtime items.dat is not a usable backpack.");
            return new Identity { Type = IdentityType.Inventory, Instance = slot };
        }

        /// <summary>An Inner Sanctum Pass (207108) in the player's inventory that lasts <paramref name="left"/> more.</summary>
        internal Item CarryPass(Player player, TimeSpan left)
        {
            Item pass = _items.CreateWithNewInstance(207108, 207108, 1, ItemSource.Loot);
            pass.IsPersisted = true;
            pass.ExpiresAtUtc = DateTime.UtcNow + left;
            Assert.IsTrue(player.Inventory.Inventory.Add(player.Inventory.Inventory.FindFreeSlot(), pass));
            return pass;
        }

        internal List<MessageBody> Sent(Player player) => ((Session)player.Session!).Sent;

        /// <summary>The client's GenericCmd Use on an inventory slot, handled on the playfield's tick.</summary>
        internal void Use(Player player, Identity slot)
        {
            Session session = (Session)player.Session!;
            OnTick(player.Playfield!, () => _handler.Handle(new GenericCmdMessage
            {
                Identity = player.Identity, Action = GenericCmdAction.Use, Count = 1, User = player.Identity, Target = slot
            }, session));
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

        /// <summary>The client crashes and logs in again: a new connection reconnects to the retained player.</summary>
        internal Session Crash(Player player, Playfield playfield)
        {
            var fresh = new Session { State = SessionState.Loading };
            Reconnect(player, playfield, fresh);
            _sessions[player] = fresh;
            return fresh;
        }

        static void Reconnect(Player player, Playfield playfield, Session session)
        {
            session.State = SessionState.Loading;
            OnTick(playfield, () => playfield.GetRequiredService<SpawnService>().CompletePendingReconnect(session,
                new PendingReconnectInboundItem { Session = session, CharacterId = player.Identity.Instance }));
        }

        static void OnTick(Playfield playfield, Action work)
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

    /// <summary>Opening a bag writes nothing durable.</summary>
    sealed class Persistence : ICharacterCoalesceCommit, IInventoryMutationPersistence, ITradePersistence
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks)
        {
            if (inserts.Count > 0)
                throw new AssertFailedException("Opening a bag grants no items.");
        }
        public void Persist(InventoryMutationBatch batch) => throw new AssertFailedException("Opening a bag moves no items.");
        public void Persist(TradePersistenceBatch batch) => throw new AssertFailedException("Opening a bag trades nothing.");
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

    /// <summary>The bag is empty in storage; nothing is written.</summary>
    sealed class Inventory : IInventoryRepository
    {
        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => [];
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => [];
        public int LeaseInstanceIdBlock(int count) => throw new NotSupportedException();
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => throw new AssertFailedException("Opening a bag grants no items.");
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement)
            => throw new AssertFailedException("Opening a bag moves no items.");
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) => throw new AssertFailedException("Opening a bag moves no items.");
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates)
            => throw new AssertFailedException("Opening a bag grants no items.");
    }

    sealed class InstanceIds : IItemInstanceIdAllocator
    {
        int _next = 710000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }
}
