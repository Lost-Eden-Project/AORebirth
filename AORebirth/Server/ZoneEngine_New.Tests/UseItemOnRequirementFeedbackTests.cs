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
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// An item used on another (GenericCmd UseItemOnItem) or on a character (UseItemOnCharacter) whose requirements the
/// player fails was refused in silence: the client got only the denial, so the player could not tell a wrong item from a
/// missing skill. The refusal now names the failing checks, as a plain use does.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class UseItemOnRequirementFeedbackTests
{
    const int RequiredLevel = 200;
    const int KeyLowId = 990101;
    const int StatueLowId = 990102;

    /// <summary>"Your Level is required to be at least 200!", the client's own requirement line.</summary>
    static readonly string LevelLine = ClientFeedback.FormatText(147700404,
        "Your", new ClientFeedback.TextReference(ClientFeedback.StatNameCategory, (int)CharacterStat.Level), RequiredLevel);

    [TestMethod]
    public void UsingAnItemOnAWorldItemWhoseRequirementsFailNamesTheFailingCheck()
    {
        using var rig = new Rig();
        Player player = rig.AddPlayer(4630001, level: 100);
        WorldItem statue = rig.PlaceWorldItem(StatueTemplate(ActionType.UseItemOnItem));
        Identity key = rig.GiveItem(player, new ItemTemplate { Id = KeyLowId, Quality = 1 });

        rig.OnTick(() => rig.UseItemOnItem(player, key, statue.Identity));

        Assert.IsTrue(rig.Sent(player).OfType<FormatFeedbackMessage>().Any(m => m.Message == LevelLine),
            "the player is told which requirement failed");
        Assert.IsTrue(rig.Sent(player).OfType<GenericCmdMessage>().Single().Temp1 != 1, "the use is still refused");
        Assert.IsTrue(player.Inventory.TryGetUseItem(key, out _), "the item stays");
    }

    [TestMethod]
    public void UsingAnItemOnAWorldItemWhoseRequirementsPassSaysNothingAboutRequirements()
    {
        using var rig = new Rig();
        Player player = rig.AddPlayer(4630002, level: RequiredLevel);
        WorldItem statue = rig.PlaceWorldItem(StatueTemplate(ActionType.UseItemOnItem));
        Identity key = rig.GiveItem(player, new ItemTemplate { Id = KeyLowId, Quality = 1 });

        rig.OnTick(() => rig.UseItemOnItem(player, key, statue.Identity));

        Assert.IsFalse(rig.Sent(player).OfType<FormatFeedbackMessage>().Any(), "no requirement line when the requirements pass");
        Assert.IsFalse(rig.Sent(player).OfType<FeedbackMessage>().Any(m => m.MessageId == ClientFeedback.CheckItemRequirements));
    }

    [TestMethod]
    public void UsingAnItemOnAnItemWithoutRequirementsSaysNothingAboutRequirements()
    {
        using var rig = new Rig();
        Player player = rig.AddPlayer(4630003, level: 100);
        WorldItem plain = rig.PlaceWorldItem(new ItemTemplate { Id = StatueLowId, Quality = 1 });
        Identity key = rig.GiveItem(player, new ItemTemplate { Id = KeyLowId, Quality = 1 });

        rig.OnTick(() => rig.UseItemOnItem(player, key, plain.Identity));

        Assert.IsFalse(rig.Sent(player).OfType<FormatFeedbackMessage>().Any());
        Assert.IsFalse(rig.Sent(player).OfType<FeedbackMessage>().Any(m => m.MessageId == ClientFeedback.CheckItemRequirements));
    }

    [TestMethod]
    public void UsingAnItemOnACharacterWhoseRequirementsFailNamesTheFailingCheck()
    {
        using var rig = new Rig();
        Player player = rig.AddPlayer(4630004, level: 100);
        Player other = rig.AddPlayer(4630005, level: 100);
        Identity item = rig.GiveItem(player, StatueTemplate(ActionType.UseItemOnCharacter));

        rig.OnTick(() => rig.UseItemOnCharacter(player, item, other.Identity));

        Assert.IsTrue(rig.Sent(player).OfType<FormatFeedbackMessage>().Any(m => m.Message == LevelLine),
            "the player is told which requirement failed");
        Assert.IsTrue(rig.Sent(player).OfType<GenericCmdMessage>().Single().Temp1 != 1, "the use is still refused");
        Assert.IsTrue(player.Inventory.TryGetUseItem(item, out _), "the item stays");
    }

    /// <summary>"Your Faction with Guardian of Shadow is required to be at least 1!".</summary>
    static readonly string GosLine = ClientFeedback.FormatText(147700404,
        "Your", new ClientFeedback.TextReference(ClientFeedback.StatNameCategory, (int)CharacterStat.GOS), 1);

    /// <summary>
    /// Live report: The Key to the Garden of Enel 226987 on a Shining Ancient Statue 229067 with 0 GOS. The statue's
    /// UseItemOnItem requirements pass; its Teleport for that key needs [GOS GreaterThan 0] in the function's own
    /// criteria, so nothing ran and nothing was said.
    /// </summary>
    [TestMethod]
    public void AKeyWhoseStatueFunctionNeedsMoreGosNamesTheGosCheck()
    {
        using var rig = new Rig();
        Player player = rig.AddPlayer(4630006, level: 200);
        WorldItem statue = rig.PlaceWorldItem(GardenStatue());
        Identity key = rig.GiveItem(player, new ItemTemplate { Id = KeyLowId, Quality = 1 });

        rig.OnTick(() => rig.UseItemOnItem(player, key, statue.Identity));

        Assert.IsTrue(rig.Sent(player).OfType<FormatFeedbackMessage>().Any(m => m.Message == GosLine),
            "the player is told the GOS standing the key needs");
        Assert.AreEqual(1, rig.Sent(player).OfType<FormatFeedbackMessage>().Count(), "only the failing check, not the key match");
        Assert.IsTrue(rig.Sent(player).OfType<GenericCmdMessage>().Single().Temp1 != 1, "the use is still refused");
        Assert.AreSame(rig.World, player.Playfield, "no teleport");
        Assert.IsTrue(player.Inventory.TryGetUseItem(key, out _), "the key stays");
    }

    [TestMethod]
    public void AnItemTheStatueHasNoFunctionForSaysNothingAboutRequirements()
    {
        using var rig = new Rig();
        Player player = rig.AddPlayer(4630007, level: 200);
        WorldItem statue = rig.PlaceWorldItem(GardenStatue());
        Identity other = rig.GiveItem(player, new ItemTemplate { Id = KeyLowId + 50, Quality = 1 });

        rig.OnTick(() => rig.UseItemOnItem(player, other, statue.Identity));

        Assert.IsFalse(rig.Sent(player).OfType<FormatFeedbackMessage>().Any());
        Assert.IsFalse(rig.Sent(player).OfType<FeedbackMessage>().Any(m => m.MessageId == ClientFeedback.CheckItemRequirements));
    }

    /// <summary>Statue 229067's shape: a Teleport only for <see cref="KeyLowId"/> with GOS above 0, as AODB writes it.</summary>
    static ItemTemplate GardenStatue() => new()
    {
        Id = StatueLowId,
        Quality = 1,
        SpellList =
        {
            [EventType.OnUseItemOn] =
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.Teleport,
                    Requirements =
                    {
                        new ItemRequirement
                        {
                            StatNumber = (int)CharacterStat.SecondaryItemTemplate, Operator = (int)Operator.EqualTo, Value = KeyLowId
                        },
                        new ItemRequirement { StatNumber = (int)CharacterStat.GOS, Operator = (int)Operator.GreaterThan, Value = 0 },
                        new ItemRequirement { StatNumber = 0, Operator = (int)Operator.And, Value = 0 }
                    }
                }
            ]
        }
    };

    /// <summary>A template with OnUseItemOn functions whose <paramref name="action"/> needs level 200.</summary>
    static ItemTemplate StatueTemplate(ActionType action) => new()
    {
        Id = StatueLowId,
        Quality = 1,
        SpellList = { [EventType.OnUseItemOn] = [] },
        Actions =
        {
            new ItemAction
            {
                ActionType = (int)action,
                Requirements =
                {
                    new ItemRequirement
                    {
                        StatNumber = (int)CharacterStat.Level, Operator = (int)Operator.GreaterThan, Value = RequiredLevel - 1
                    }
                }
            }
        }
    };

    sealed class Rig : IDisposable
    {
        const int PlayfieldId = 4631;
        static readonly Vector3 Here = new(150f, 50f, 250f);
        readonly Playfield _world = Blank<Playfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly DynelRegistry _registry = new();
        readonly PlayfieldLocality _locality;
        readonly Dictionary<int, Player> _players = new();
        readonly Dictionary<Player, Session> _sessions = new();
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly GenericCmdMessageHandler _handler;
        readonly Logger _log = new();
        int _nextSlot = 64;
        int _nextWorldItem = 1500000001;
        int _nextInstance = 720000;

        internal Rig()
        {
            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", _players);
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [PlayfieldId] = _world });
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = PlayfieldId });
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", _log);
            Set(_world, "_playfieldManager", _manager);
            _locality = new PlayfieldLocality(PlayfieldId, null);
            _services = new ServiceCollection().AddSingleton(_registry).AddSingleton(_locality).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);
            _handler = new GenericCmdMessageHandler(new StubInventoryRepository(), _items);
        }

        internal Player AddPlayer(int id, int level)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, _log, _items) { FirstName = "User" + id };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.Level, level);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.EnterOnline(session);
            session.BindPlayer(player);
            player.Playfield = _world;
            player.Position = new Vector3(Here.x + 1f, Here.y, Here.z);
            _registry.Register(player);
            _players[id] = player;
            _sessions[player] = session;
            OnTick(() =>
            {
                _locality.RegisterDynel(player);
                foreach (Player each in _players.Values)
                    _locality.ActivatePlayerVisibility(each);
            });
            return player;
        }

        internal WorldItem PlaceWorldItem(ItemTemplate template)
        {
            var item = new WorldItem(new Identity { Type = IdentityType.Terminal, Instance = _nextWorldItem++ }, template, template.Id,
                template.Id, 1) { Playfield = _world, Position = Here, SpawnSource = SpawnSource.ContentPlacement };
            OnTick(() =>
            {
                Assert.IsTrue(_registry.TryRegister(item));
                _locality.RegisterDynel(item);
            });
            return item;
        }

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
            => Handle(player, GenericCmdAction.UseItemOnItem, source, target);

        internal void UseItemOnCharacter(Player player, Identity source, Identity target)
            => Handle(player, GenericCmdAction.UseItemOnCharacter, source, target);

        void Handle(Player player, GenericCmdAction action, Identity source, Identity target)
        {
            _sessions[player].Sent.Clear();
            _handler.Handle(new GenericCmdMessage
            {
                Identity = player.Identity, Action = action, Count = 1, User = player.Identity, Source = source, Target = target
            }, _sessions[player]);
        }

        internal IReadOnlyList<MessageBody> Sent(Player player) => _sessions[player].Sent;

        internal Playfield World => _world;

        internal void OnTick(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        public void Dispose() => _services.Dispose();
    }

    sealed class StubInventoryRepository : IInventoryRepository
    {
        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => throw new NotSupportedException();
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => throw new NotSupportedException();
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => throw new NotSupportedException();
        public int LeaseInstanceIdBlock(int count) => throw new NotSupportedException();
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => throw new NotSupportedException();
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement) => throw new NotSupportedException();
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) => throw new NotSupportedException();
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates) => throw new NotSupportedException();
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

    sealed class Items : IItemBuilder
    {
        int _next = 710000;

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
