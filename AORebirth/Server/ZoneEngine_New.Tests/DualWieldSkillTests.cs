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

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// A second weapon goes into the other hand only when the character's Multi Ranged (ranged weapons) or Multi Melee
/// (melee weapons) reaches the lower of the two weapons' values, as the client's dual-wield check does (Gamecode.dll
/// 0x1006914e): a 400 Multi Ranged pistol with another 400 one needs 400, with a 250 one only 250. One-handed weapons
/// carry the value as an item stat (Special Edition Kyr'Ozch Energy Rapier 288287: Multi Melee 101 = 400).
/// Each refused move leaves the weapon in the inventory and the worn one in its hand.
/// </summary>
[TestClass]
public sealed class DualWieldSkillTests
{
    const int PlayerId = 52400001;
    const int RightHand = (int)WeaponSlots.Righthand;
    const int LeftHand = (int)WeaponSlots.LeftHand;

    [TestMethod]
    public void TwoEqualPistolsNeedTheirFullMultiRanged()
    {
        using var rig = new Rig();
        rig.Player.Stats.Set(CharacterStat.MultiRanged, 399);
        Item first = rig.Pistol(64, 52410001, multiRanged: 400);
        Item second = rig.Pistol(65, 52410002, multiRanged: 400);
        rig.Wield(64, RightHand);
        Assert.AreSame(first, rig.Hand(RightHand), "one pistol needs no Multi Ranged");

        rig.Wield(65, LeftHand);
        Assert.IsNull(rig.Hand(LeftHand), "399 Multi Ranged does not dual wield two 400 pistols");
        Assert.AreSame(second, rig.Player.Inventory.Inventory.Content[65]);
        Assert.IsFalse(second.Locked);

        rig.Player.Stats.Set(CharacterStat.MultiRanged, 400);
        rig.Wield(65, LeftHand);
        Assert.AreSame(second, rig.Hand(LeftHand), "400 Multi Ranged does");
        Assert.AreSame(first, rig.Hand(RightHand));
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void TheLowerPistolSetsTheRequirementInEitherHand()
    {
        using var rig = new Rig();
        rig.Player.Stats.Set(CharacterStat.MultiRanged, 249);
        Item high = rig.Pistol(64, 52410003, multiRanged: 400);
        Item low = rig.Pistol(65, 52410004, multiRanged: 250);
        rig.Wield(64, RightHand);

        rig.Wield(65, LeftHand);
        Assert.IsNull(rig.Hand(LeftHand), "249 is below the lower pistol's 250");

        rig.Player.Stats.Set(CharacterStat.MultiRanged, 250);
        rig.Wield(65, LeftHand);
        Assert.AreSame(low, rig.Hand(LeftHand), "250 reaches the lower of 400 and 250");
        Assert.AreSame(high, rig.Hand(RightHand));
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void LowWeaponWieldedFirstStillLetsTheHighOneJoinAtTheLowerValue()
    {
        using var rig = new Rig();
        rig.Player.Stats.Set(CharacterStat.MultiRanged, 250);
        Item low = rig.Pistol(64, 52410005, multiRanged: 250);
        Item high = rig.Pistol(65, 52410006, multiRanged: 400);
        rig.Wield(64, LeftHand);

        rig.Wield(65, RightHand);

        Assert.AreSame(high, rig.Hand(RightHand));
        Assert.AreSame(low, rig.Hand(LeftHand));
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void SwappingAHigherPistolIntoAHandRechecksThePair()
    {
        using var rig = new Rig();
        rig.Player.Stats.Set(CharacterStat.MultiRanged, 250);
        Item right = rig.Pistol(64, 52410007, multiRanged: 400);
        Item left = rig.Pistol(65, 52410008, multiRanged: 250);
        Item upgrade = rig.Pistol(66, 52410009, multiRanged: 400);
        rig.Wield(64, RightHand);
        rig.Wield(65, LeftHand);
        Assert.AreSame(left, rig.Hand(LeftHand));

        // Dropping the 400 pistol onto the 250 one swaps them: the pair would be 400 and 400.
        rig.Wield(66, LeftHand);

        Assert.AreSame(left, rig.Hand(LeftHand), "the 250 pistol stays wielded");
        Assert.AreSame(right, rig.Hand(RightHand));
        Assert.AreSame(upgrade, rig.Player.Inventory.Inventory.Content[66], "the 400 pistol stays in the inventory");
        Assert.IsFalse(upgrade.Locked);
        Assert.IsFalse(left.Locked);
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void MeleeWeaponsUseMultiMelee()
    {
        using var rig = new Rig();
        rig.Player.Stats.Set(CharacterStat.MultiRanged, 1000);
        rig.Player.Stats.Set(CharacterStat.MultiMelee, 299);
        Item first = rig.Sword(64, 52410010, multiMelee: 400);
        Item second = rig.Sword(65, 52410011, multiMelee: 300);
        rig.Wield(64, RightHand);

        rig.Wield(65, LeftHand);
        Assert.IsNull(rig.Hand(LeftHand), "Multi Ranged does not count for swords");

        rig.Player.Stats.Set(CharacterStat.MultiMelee, 300);
        rig.Wield(65, LeftHand);
        Assert.AreSame(second, rig.Hand(LeftHand));
        Assert.AreSame(first, rig.Hand(RightHand));
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void UnequippingOneWeaponNeedsNoMultiSkill()
    {
        using var rig = new Rig();
        rig.Player.Stats.Set(CharacterStat.MultiRanged, 400);
        Item right = rig.Pistol(64, 52410012, multiRanged: 400);
        Item left = rig.Pistol(65, 52410013, multiRanged: 400);
        rig.Wield(64, RightHand);
        rig.Wield(65, LeftHand);
        Assert.AreSame(left, rig.Hand(LeftHand));

        rig.Player.Stats.Set(CharacterStat.MultiRanged, 0);
        rig.Move(new Identity { Type = IdentityType.WeaponPage, Instance = LeftHand }, 70);
        rig.Tick(1.0);

        Assert.IsNull(rig.Hand(LeftHand));
        Assert.AreSame(left, rig.Player.Inventory.Inventory.Content[70]);
        Assert.AreSame(right, rig.Hand(RightHand));
        rig.AssertNoFailure();
    }

    sealed class Rig : IDisposable
    {
        internal readonly Logger Log = new();
        internal readonly Session Session = new();
        internal readonly Player Player;
        internal readonly InventoryFlushService Flush;
        internal readonly InventoryMoveService Moves;
        internal readonly Playfield Playfield;
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly Store _store = new();

        internal Rig()
        {
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = PlayerId }, Log, _items) { FirstName = "Wielder" };
            Player.Inventory.Apply(new CharacterHydrationResult(), PlayerId, _items);
            Player.Stats.Set(CharacterStat.Level, 60);
            Player.Stats.Set(CharacterStat.Profession, 3);
            Player.EnterOnline(Session);

            Player wielder = Player;
            Flush = new InventoryFlushService(_ => null, () => [wielder], _store, Log);
            var actions = new InventoryActionService(_store, Flush, new Ids(), Log);
            Moves = new InventoryMoveService(Log, Flush, actions);

            Playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            _services = new ServiceCollection().AddSingleton(new DynelRegistry()).AddSingleton(Flush)
                .AddSingleton(actions).AddSingleton(Moves).BuildServiceProvider();
            SetField("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = 4582 });
            SetField("<ResourceId>k__BackingField", 4582);
            SetField("_serviceProvider", _services);
            Player.Playfield = Playfield;
        }

        void SetField(string name, object value)
            => typeof(Playfield).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Playfield, value);

        /// <summary>A one-handed ranged weapon (AmmoType 1) that fits either hand, as 288287's placement 321 does.</summary>
        internal Item Pistol(int slot, int instanceId, int multiRanged)
            => Weapon(slot, instanceId, ammoType: 1, CharacterStat.RangedInit, CharacterStat.MultiRanged, multiRanged);

        /// <summary>A one-handed melee weapon (no AmmoType).</summary>
        internal Item Sword(int slot, int instanceId, int multiMelee)
            => Weapon(slot, instanceId, ammoType: 0, CharacterStat.MeleeInit, CharacterStat.MultiMelee, multiMelee);

        Item Weapon(int slot, int instanceId, int ammoType, CharacterStat initiative, CharacterStat multi, int multiValue)
        {
            Item item = _items.Create(5400 + slot, 5400 + slot, 100, ItemSource.Loot, instanceId: instanceId);
            item.Definition.Stats[CharacterStat.ItemClass] = (int)ItemClass.Weapon;
            item.Definition.Stats[CharacterStat.Slot] = (1 << RightHand) | (1 << LeftHand);
            item.Definition.Stats[CharacterStat.EquipDelay] = 0;
            item.Definition.Stats[CharacterStat.InitiativeType] = (int)initiative;
            if (ammoType > 0)
                item.Definition.Stats[CharacterStat.AmmoType] = ammoType;
            item.Definition.Stats[multi] = multiValue;
            item.IsPersisted = true;
            Assert.IsTrue(Player.Inventory.Inventory.Add(slot, item));
            _store.Seed(item.InstanceId);
            return item;
        }

        internal Item? Hand(int hand) => Player.Inventory.Equipment.Content.GetValueOrDefault(hand);

        /// <summary>The client drags the inventory item in <paramref name="slot"/> onto <paramref name="hand"/>.</summary>
        internal void Wield(int slot, int hand)
        {
            Move(new Identity { Type = IdentityType.Inventory, Instance = slot }, hand);
            Tick(1.0);
        }

        /// <summary>The client drags an item, through the engine's move handler.</summary>
        internal void Move(Identity source, int targetPlacement)
            => Moves.Handle(Player, new ClientMoveItemToInventory
            {
                Identity = Player.Identity, SourceContainer = source, Slot = targetPlacement
            });

        internal void Tick(double seconds) => Moves.Tick(Playfield, seconds);

        internal void AssertNoFailure()
        {
            Assert.AreEqual(string.Empty, Log.Problems);
            Assert.IsFalse(Player.IsPersistenceQuarantined);
        }

        public void Dispose()
        {
            Flush.Dispose();
            _services.Dispose();
        }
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

    sealed class Session : IZoneSession
    {
        internal readonly ConcurrentQueue<MessageBody> Sent = new();
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Enqueue(body);
        public void Send(MessageBody body, int sender, int receiver) => Sent.Enqueue(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Items : IItemBuilder
    {
        int _next = 51422700;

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
        int _next = 51430000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }
}
