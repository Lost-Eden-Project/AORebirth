#nullable enable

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
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

namespace ZoneEngine_New.Tests;

/// <summary>
/// Bug #1068: right-clicking a Steaming Hot Cup of Enhanced Coffee 157296 always answered "You're unable to perform this
/// action; please check the requirements of the item." Its ToUse is [Level GreaterThan 24, HasNcuFor 301124, And], and
/// HasNcuFor (operator 127: "Must have enough free NCU for: %s") was not implemented, so the check failed closed for
/// everyone. Driven with the real items.dat coffee and its buff through ItemUseService the way a client Use on the slot is.
/// </summary>
[TestClass]
public sealed class EnhancedCoffeeUseTests
{
    const int EnhancedCoffee = 157296;
    const int CoffeeBuff = 301124;
    const int CharacterId = 7468;
    const int InventoryPlacement = 64;

    [TestMethod]
    public void DrinkingTheCoffeeWithRoomInTheNcuGivesTheBuff()
    {
        using var rig = new Rig();
        rig.Player.Stats.Set(CharacterStat.MaxNCU, rig.BuffNcu + 20);
        Item coffee = rig.Carry();

        Assert.AreNotEqual(ItemUseStart.Rejected, rig.Use(coffee), rig.Log.Problems);
        rig.Uses.Tick(30);

        Assert.IsTrue(rig.Player.Buffs.Any(buff => buff.Id == CoffeeBuff), "the coffee's buff runs. " + rig.Log.Problems);
        Assert.IsFalse(rig.Session.Feedback.Contains(ClientFeedback.CheckItemRequirements), "no requirements refusal");
        Assert.IsFalse(rig.Carried().Any(item => ReferenceEquals(item, coffee)), "the cup is drunk");
    }

    [TestMethod]
    public void DrinkingAnotherCupWhileTheBuffRunsRefreshesItInTheSameNcu()
    {
        using var rig = new Rig();
        // Exactly the buff's own NCU: the running copy frees what the new one needs.
        rig.Player.Stats.Set(CharacterStat.MaxNCU, rig.BuffNcu);
        Assert.IsNotNull(rig.Player.TryRestoreBuff(rig.Buff, rig.Player.Identity, 1, DateTime.UtcNow.AddMinutes(1)));
        Item coffee = rig.Carry();

        Assert.AreNotEqual(ItemUseStart.Rejected, rig.Use(coffee), rig.Log.Problems);
        rig.Uses.Tick(30);

        Assert.AreEqual(1, rig.Player.Buffs.Count(buff => buff.Id == CoffeeBuff), "one copy of the buff");
        Assert.IsFalse(rig.Session.Feedback.Contains(ClientFeedback.CheckItemRequirements), "no requirements refusal");
        Assert.IsFalse(rig.Carried().Any(item => ReferenceEquals(item, coffee)), "the cup is drunk");
    }

    [TestMethod]
    public void DrinkingTheCoffeeWithAFullNcuIsRefusedAndKeepsTheCup()
    {
        using var rig = new Rig();
        rig.Player.Stats.Set(CharacterStat.MaxNCU, rig.BuffNcu - 1);
        Item coffee = rig.Carry();

        Assert.AreEqual(ItemUseStart.Rejected, rig.Use(coffee));
        rig.Uses.Tick(30);

        Assert.IsFalse(rig.Player.Buffs.Any(buff => buff.Id == CoffeeBuff), "no buff");
        Assert.IsTrue(rig.Carried().Any(item => ReferenceEquals(item, coffee)), "the cup stays");
        Assert.AreEqual(1, coffee.StackCount, "nothing spent");
        Assert.IsTrue(rig.Session.Texts.Any(text => text.Contains("free NCU", StringComparison.Ordinal)),
            "the player is told the NCU is the problem: " + string.Join(" | ", rig.Session.Texts));
    }

    [TestMethod]
    public void DrinkingTheCoffeeBelowLevel25IsStillRefused()
    {
        using var rig = new Rig();
        rig.Player.Stats.Set(CharacterStat.Level, 24);
        rig.Player.Stats.Set(CharacterStat.MaxNCU, rig.BuffNcu + 20);
        Item coffee = rig.Carry();

        Assert.AreEqual(ItemUseStart.Rejected, rig.Use(coffee));
        rig.Uses.Tick(30);

        Assert.IsFalse(rig.Player.Buffs.Any(buff => buff.Id == CoffeeBuff), "no buff");
        Assert.IsTrue(rig.Carried().Any(item => ReferenceEquals(item, coffee)), "the cup stays");
    }

    sealed class Rig : IDisposable
    {
        internal readonly Player Player;
        internal readonly Logger Log = new();
        internal readonly ItemUseService Uses;
        internal readonly Session Session = new();
        internal readonly ItemTemplate Coffee;
        internal readonly NanoSpell Buff;
        readonly Playfield _world = Blank<Playfield>();
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;

        internal Rig()
        {
            var data = new GameDataStore(Log);
            var catalog = new ItemTemplateCatalog(data, Log);
            if (!catalog.TryGet(EnhancedCoffee, out ItemTemplate coffee))
                Assert.Inconclusive("The runtime items.dat lacks " + EnhancedCoffee + ".");
            if (!catalog.TryGet(CoffeeBuff, out ItemTemplate buff))
                Assert.Inconclusive("The runtime items.dat lacks " + CoffeeBuff + ".");
            Coffee = coffee;
            Buff = NanoSpell.From(buff);
            if (!Buff.IsBuff || !Buff.ConsumesNcu || Buff.NcuCost <= 0)
                Assert.Inconclusive("Nano " + CoffeeBuff + " is not an NCU buff in this items.dat.");
            var items = new Items(catalog);

            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = CharacterId }, Log, items) { FirstName = "Drinker" };
            Player.Inventory.Apply(new CharacterHydrationResult(), CharacterId, items);
            Player.Stats.Set(CharacterStat.Level, 30);
            Player.Stats.Set(CharacterStat.Health, 100);
            Player.Stats.Set(CharacterStat.MaxHealth, 100);
            Player.EnterOnline(Session);

            var registry = new DynelRegistry();
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 4582 });
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_dynelRegistry", registry);
            Set(_world, "_logger", Log);
            Set(_world, "_pendingStatRebases", new System.Collections.Concurrent.ConcurrentDictionary<Character, byte>());
            Player.Playfield = _world;
            Player.Position = new Vector3(100f, 10f, 100f);
            registry.Register(Player);

            var persistence = new Persistence();
            _flush = new InventoryFlushService(id => id == CharacterId ? Player : null, () => [Player], persistence, Log);
            var moves = new InventoryMoveService(Log, _flush, new InventoryActionService(persistence, _flush, new Ids(), Log));
            Uses = new ItemUseService(_world, Log, moves, Fake<IInventoryRepository>(), items);
            _services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton(new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(4582, null))
                .AddSingleton(_flush)
                .AddSingleton(moves)
                .AddSingleton(Uses)
                .AddSingleton<IGameData>(data)
                .AddSingleton<IItemTemplateCatalog>(catalog)
                .AddSingleton<IItemBuilder>(items)
                .BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);
        }

        internal int BuffNcu => Buff.NcuCost;

        internal Item Carry()
        {
            var cup = new Item { LowId = Coffee.Id, HighId = Coffee.Id, Quality = Coffee.Quality, StackCount = 1, Definition = Coffee };
            cup.AssignInstanceId(650010);
            Assert.IsTrue(Player.Inventory.Inventory.Add(InventoryPlacement, cup));
            return cup;
        }

        internal ItemUseStart Use(Item cup)
        {
            Identity slot = new() { Type = IdentityType.Inventory, Instance = InventoryPlacement };
            Assert.IsTrue(Player.Inventory.TryGetUseItem(slot, out Item used));
            Assert.AreSame(cup, used);
            return Uses.TryBegin(Player, slot, used);
        }

        internal IEnumerable<Item> Carried()
            => Player.Inventory.Inventory.Content.Values.Concat(Player.Inventory.Overflow.Content.Values);

        public void Dispose()
        {
            _flush.Dispose();
            _services.Dispose();
        }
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
        internal readonly List<string> Texts = [];
        internal readonly List<int> Feedback = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body)
        {
            switch (body)
            {
                case ChatTextMessage chat:
                    Texts.Add(chat.Text);
                    break;
                case FormatFeedbackMessage format:
                    Texts.Add(format.Message);
                    break;
                case FeedbackMessage feedback:
                    Feedback.Add(feedback.MessageId);
                    break;
            }
        }
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Persistence : ICharacterCoalesceCommit, IInventoryMutationPersistence
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }
        public void Persist(InventoryMutationBatch batch) { }
    }

    sealed class Items(IItemTemplateCatalog catalog) : IItemBuilder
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

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality)
            => catalog.TryGet(lowId, out ItemTemplate template) ? template : new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 800000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }

    /// <summary>An interface stub: every call goes to <see cref="Handler"/>, or fails the test when there is none.</summary>
    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler != null ? Handler(targetMethod!, args) : throw new AssertFailedException("Unexpected call " + targetMethod!.Name);
    }

    static T Fake<T>(Func<MethodInfo, object?[]?, object?>? handler = null) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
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
