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
using AORebirth.Database.Domain.Quests;
using AORebirth.Enums;
using AORebirth.Interfaces.Persistence.Missions;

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
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// The crashed alien ship in Sector 7 (6123, team request #93), with the stock items.dat templates (Inconclusive without
/// the private GameData's items.dat). Live (capture 2026-12-05): the Strange Device 287902 spawns its Prison Leet POLT at
/// the world point (17, 1, 13) and leaves; the Power Core 287978 used on the Empty Power Core Slot 287981 goes in once,
/// the four towers and the Kyr'Ozch Technician appear at their points at level 200 / 210, and the slot leaves; the slot
/// gives C1QG only while neither C1QG nor Z604 is held (operator 117), again after both are done. Ours ran the items'
/// own "Set TimeExist 0" on the player, spawned everything at the player's feet, never took the Power Core (the slot
/// tests stat 83) and let the slot hand C1QG out over a held step. Team request #107: the items.dat built before the
/// extractor kept SpawnMonster2's Flags and Rel (53063=1h,9n) carried only hash, QL and TimeExist, so every spawn still
/// came at the player; the position asserts below fail on such an items.dat.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class Sector7ShipItemTests
{
    const int Ship = 6123;
    const int StrangeDevice = 287902;
    const int PowerCoreSlot = 287981;
    const int PowerCore = 287978;
    const int PlayerTimeExist = 12345;
    static readonly Vector3 DeviceAt = new(117.01f, 5.035f, 205.01f);
    static readonly Vector3 SlotAt = new(287.01f, 5.035f, 195.01f);

    [TestMethod]
    public void TheStrangeDeviceSpawnsThePrisonLeetOnceAndLeaves()
    {
        using var rig = new ShipRig();
        WorldItem device = rig.Place(StrangeDevice, DeviceAt);
        Player player = rig.AddPlayer(4930001, DeviceAt);

        rig.Use(player, device);

        NpcCharacter leet = rig.Spawned("POLT").Single();
        Assert.AreEqual(1, leet.Stats.GetOrZero(CharacterStat.Level), "QL 1 is its level");
        AssertAt(new Vector3(17, 1, 13), leet, "the Leet stands at the device's world point (Flags 1), not on the player");
        Assert.IsFalse(rig.IsInWorld(device), "the device's own Set TimeExist 0 takes it out of the world");
        Assert.AreEqual(PlayerTimeExist, player.Stats.GetOrZero(CharacterStat.TimeExist), "the device's own Set never lands on the user");
        GfxTriggerMessage gfx = rig.Sent(player).OfType<GfxTriggerMessage>().Single();
        Assert.AreEqual(71214, gfx.GfxId);
        Assert.AreEqual(GfxTriggerMessage.TypeAtPosition, gfx.Type);
        Assert.AreEqual(DeviceAt.xf, gfx.Position.X, 0.01f, "the effect plays at the device");

        rig.Use(player, device);
        Assert.AreEqual(1, rig.Spawned("POLT").Count, "the device is gone: a second use frees nobody again");
        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
    }

    [TestMethod]
    public void TwoPlayersUsingTheDeviceOnOneTickSpawnOneLeet()
    {
        using var rig = new ShipRig();
        WorldItem device = rig.Place(StrangeDevice, DeviceAt);
        Player first = rig.AddPlayer(4930001, DeviceAt);
        Player second = rig.AddPlayer(4930002, DeviceAt);

        rig.OnTick(() =>
        {
            rig.Send(first, device);
            rig.Send(second, device);
        });

        Assert.AreEqual(1, rig.Spawned("POLT").Count);
        Assert.IsFalse(rig.IsInWorld(device));
    }

    [TestMethod]
    public void ThePowerCoreGoesInOnceTheFightSpawnsAtItsPointsAndTheSlotLeaves()
    {
        using var rig = new ShipRig();
        WorldItem slot = rig.Place(PowerCoreSlot, SlotAt);
        Player player = rig.AddPlayer(4930001, SlotAt);
        Identity firstCore = rig.Give(player, PowerCore);
        Identity secondCore = rig.Give(player, PowerCore);

        rig.UseItemOn(player, firstCore, slot);

        Assert.IsFalse(player.Inventory.TryGetUseItem(firstCore, out _), "the Power Core went into the slot");
        (string Hash, int Level, Vector3 At)[] fight =
        [
            ("ADRO", 200, new Vector3(268, 5, 204)), ("AICH", 200, new Vector3(268, 5, 186)),
            ("AIPC", 200, new Vector3(286, 5, 204)), ("AUFW", 200, new Vector3(286, 5, 186)),
            ("KYTE", 210, new Vector3(277, 5, 195))
        ];
        foreach ((string hash, int level, Vector3 at) in fight)
        {
            NpcCharacter spawned = rig.Spawned(hash).Single();
            Assert.AreEqual(level, spawned.Stats.GetOrZero(CharacterStat.Level), hash + "'s QL is its level");
            AssertAt(at, spawned, hash + " stands at its world point (Flags 1), not on the player (team request #107)");
        }

        Assert.IsFalse(rig.IsInWorld(slot), "the slot's own Set TimeExist 0 takes it out of the world");
        Assert.AreEqual(PlayerTimeExist, player.Stats.GetOrZero(CharacterStat.TimeExist));
        Assert.AreEqual(72336, rig.Sent(player).OfType<GfxTriggerMessage>().Single().GfxId);

        rig.UseItemOn(player, secondCore, slot);
        Assert.IsTrue(player.Inventory.TryGetUseItem(secondCore, out _), "the second core is kept: there is no slot to take it");
        Assert.AreEqual(5, rig.Spawned().Count, "the fight is spawned once");
        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
    }

    [TestMethod]
    public void TheSlotGivesItsStepOnlyWhileNeitherStepIsHeldAndAgainOnceBothAreDone()
    {
        using var rig = new ShipRig(repeatable: true);
        WorldItem slot = rig.Place(PowerCoreSlot, SlotAt);
        Player player = rig.AddPlayer(4930001, SlotAt);

        rig.Use(player, slot);
        Assert.IsTrue(rig.Quest(player, "C1QG").IsActive, "the slot gives C1QG");

        rig.Use(player, slot);
        Assert.AreEqual(1, rig.Assigned("C1QG"), "C1QG is held: the slot refuses");

        rig.Complete(player, "C1QG");
        Assert.IsTrue(rig.Quest(player, "Z604").IsActive, "C1QG moves on to Z604");
        rig.Use(player, slot);
        Assert.AreEqual(1, rig.Assigned("C1QG"), "Z604 is held: the slot refuses");

        rig.Complete(player, "Z604");
        rig.Use(player, slot);
        Assert.AreEqual(2, rig.Assigned("C1QG"), "both done: the repeatable step is given again");
        Assert.IsTrue(rig.Quest(player, "C1QG").IsActive);
        Assert.IsTrue(rig.IsInWorld(slot), "a plain use never ends the slot");
        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
    }

    [TestMethod]
    public void AStepThatIsNotRepeatableIsGivenOnce()
    {
        using var rig = new ShipRig(repeatable: false);
        WorldItem slot = rig.Place(PowerCoreSlot, SlotAt);
        Player player = rig.AddPlayer(4930001, SlotAt);

        rig.Use(player, slot);
        rig.Complete(player, "C1QG");
        rig.Complete(player, "Z604");
        rig.Use(player, slot);

        Assert.AreEqual(1, rig.Assigned("C1QG"), "a step without Repeatable is never given twice");
        Assert.AreEqual(QuestState.Completed, rig.Quest(player, "C1QG").State);
    }

    /// <summary>
    /// The stock SpawnMonster2 row in full (hash, QL, TimeExist, Flags, RelX, RelY, RelZ, Unk2, Unk1, Unk3), as the RDB
    /// extractor writes it: Flags 1 puts the NPC at Rel as a world point (the Strange Device's POLT at (17, 1, 13), the
    /// beacon's 1KSD at the ship's corners); Flags 0 leaves it at the user, as the Scheol spider trap's GASD.
    /// </summary>
    [TestMethod]
    public void SpawnMonster2FlagsOnePlacesTheNpcAtItsWorldPoint()
    {
        using var rig = new ShipRig();
        WorldItem atPoint = rig.Place(rig.Register(SpawnerTemplate(990001, "POLT", flags: 1)), DeviceAt);
        WorldItem atUser = rig.Place(rig.Register(SpawnerTemplate(990002, "ADRO", flags: 0)), DeviceAt);
        Player player = rig.AddPlayer(4930001, DeviceAt);

        rig.Use(player, atPoint);
        rig.Use(player, atUser);

        AssertAt(new Vector3(17, 1, 13), rig.Spawned("POLT").Single(), "Flags 1: Rel is the world point, not the user");
        AssertAt(player.Position, rig.Spawned("ADRO").Single(), "Flags 0: the NPC comes at the user");
        Assert.IsFalse(rig.IsInWorld(atPoint) || rig.IsInWorld(atUser), "each spawner's own Set TimeExist 0 ends it");
    }

    static ItemTemplate SpawnerTemplate(int id, string hash, int flags)
        => new()
        {
            Id = id,
            Name = "Spawner " + hash,
            Quality = 1,
            Stats = new Dictionary<CharacterStat, int> { [CharacterStat.Can] = (int)CanFlags.Use },
            SpellList = new Dictionary<EventType, List<ItemSpell>>
            {
                [EventType.OnUse] =
                [
                    new ItemSpell
                    {
                        FunctionType = (int)FunctionType.SpawnMonster2, Target = (int)ItemTarget.Wearer, TickCount = 1,
                        Arguments = [hash, 1, -1, flags, 17, 1, 13, 0, 80001, 0]
                    },
                    new ItemSpell
                    {
                        FunctionType = (int)FunctionType.Set, Target = (int)ItemTarget.User, TickCount = 1,
                        Arguments = [(int)CharacterStat.TimeExist, 0]
                    }
                ]
            }
        };

    static void AssertAt(Vector3 expected, Dynel dynel, string message)
    {
        Assert.AreEqual(expected.xf, dynel.Position.xf, 0.5f, message);
        Assert.AreEqual(expected.zf, dynel.Position.zf, 0.5f, message);
    }

    // ---- The ship: real item templates, the real use handler, spawn and quest services over fixture NPCs and steps.

    sealed class ShipRig : IDisposable
    {
        internal readonly Logger Log = new();
        readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-sector7-" + Guid.NewGuid().ToString("N"));
        readonly Playfield _world = Blank<Playfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly DynelRegistry _registry = new();
        readonly PlayfieldLocality _locality;
        readonly Dictionary<int, Player> _players = new();
        readonly Dictionary<Player, Session> _sessions = new();
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly GenericCmdMessageHandler _handler;
        readonly QuestService _quests;
        int _nextSlot = 64;

        internal ShipRig(bool repeatable = true)
        {
            Directory.CreateDirectory(Path.Combine(_root, "Playfields", Ship.ToString()));
            File.WriteAllText(Path.Combine(_root, "NpcTemplates.json"), "{" + string.Join(",",
                new[] { "POLT", "ADRO", "AICH", "AIPC", "AUFW", "KYTE" }.Select(hash
                    => "\"" + hash + "\":{\"Templates\":[" + Band(hash, 1) + "," + Band(hash, 400) + "]}")) + "}");
            File.WriteAllText(Path.Combine(_root, "Playfields", Ship.ToString(), "Spawns.json"),
                "{\"SchemaVersion\":1,\"PlayfieldId\":" + Ship + ",\"Spawns\":[]}");

            var data = new GameDataStore(Log, null, _root);
            var catalog = new QuestCatalog(data, Log);
            QuestTemplate[] steps =
            [
                new() { Hash = "C1QG", Name = "Find the Power Core", Action = QuestTemplate.KillOneAction, SpawnQuest = "C1QG",
                    NextStep = "Z604", Repeatable = repeatable },
                new() { Hash = "Z604", Name = "Kill the Kyr'Ozch Technician", Action = QuestTemplate.KillOneAction }
            ];
            Set(catalog, "_templates", steps.ToDictionary(step => step.Hash, StringComparer.Ordinal));
            Set(catalog, "_bySpawnQuest", steps.Where(step => step.SpawnQuest != null).ToDictionary(step => step.SpawnQuest!, StringComparer.Ordinal));

            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", _players);
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [Ship] = _world });
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = Ship });
            Set(_world, "<ResourceId>k__BackingField", Ship);
            Set(_world, "<FightModes>k__BackingField", DistrictFightModes.None);
            Set(_world, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            _locality = new PlayfieldLocality(Ship, null);

            _flush = new InventoryFlushService(id => _players.GetValueOrDefault(id), () => _players.Values.ToArray(), new Persistence(), Log);
            _quests = new QuestService(catalog, new QuestStore(), _items, _flush, Log, () => DateTime.UtcNow, MissionDao(),
                new CharacterSnapshotService(Fake<ICharacterRepository>((method, _) => method.Name == nameof(ICharacterRepository.SaveOnlineCheckpoint)
                    ? true : throw new AssertFailedException("Unexpected character call " + method.Name)), Fake<IStatRepository>(), Log));
            var templates = new NoTemplates();
            var minter = new HashItemMinter(data, templates, _items);
            var activation = new NpcContentActivationService(_world, _registry, _locality, _items, templates, data);
            _services = new ServiceCollection()
                .AddSingleton(_registry).AddSingleton(_locality).AddSingleton<IGameData>(data).AddSingleton(_quests)
                .AddSingleton<IInventoryRepository>(new NullInventory()).AddSingleton<IItemBuilder>(_items)
                .AddSingleton<IItemTemplateCatalog>(templates).AddSingleton(new WorldSimulationAccess()).AddSingleton(minter)
                .AddSingleton(IdleMoves()).AddSingleton(activation).AddSingleton(new GameplaySettings()).AddSingleton(_flush)
                .AddSingleton(services => new SpawnService(services, _registry, Log, _world, _manager, data, _items, minter, _flush,
                    Blank<TradeService>(), Blank<CharacterSnapshotService>()))
                .BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);
            _handler = new GenericCmdMessageHandler(new NullInventory(), _items);
            // The fixture GameData has no organizations, weapons or combo names: what loading it says is not under test.
            Log.Reset();
        }

        internal Player AddPlayer(int id, Vector3 near)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Log, _items) { FirstName = "Ship" + id };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.Level, 200);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.TimeExist, PlayerTimeExist);
            player.QuestLog = new QuestLog();
            player.EnterOnline(session);
            session.BindPlayer(player);
            player.Playfield = _world;
            player.Position = new Vector3(near.xf + 1f, near.yf, near.zf);
            _players[id] = player;
            _sessions[player] = session;
            OnTick(() =>
            {
                _registry.Register(player);
                _locality.RegisterDynel(player);
                _locality.ActivatePlayerVisibility(player);
            });
            return player;
        }

        /// <summary>One level band of a fixture NPC: the stock ship NPCs span levels (POLT 1 / 200 / 400).</summary>
        static string Band(string hash, int level)
            => "{\"Name\":\"" + hash + "\",\"Level\":" + level + ",\"Stats\":{\"0\":1,\"54\":" + level + ",\"1\":100000,\"27\":100000}}";

        /// <summary>Makes <paramref name="template"/> the one its id builds; returns the id.</summary>
        internal int Register(ItemTemplate template)
        {
            _items.Extra[template.Id] = template;
            return template.Id;
        }

        /// <summary>A ship item placed in the world, as the instance's spawn helpers place it.</summary>
        internal WorldItem Place(int templateId, Vector3 at)
        {
            var item = new WorldItem(_registry.AllocateStaticDynelIdentity(), _items.CreateTemplate(templateId, templateId, 1),
                templateId, templateId, 1)
            {
                Playfield = _world, Position = at, SpawnSource = SpawnSource.ContentPlacement
            };
            OnTick(() =>
            {
                Assert.IsTrue(_registry.TryRegister(item));
                _locality.RegisterDynel(item);
            });
            return item;
        }

        /// <summary>An item in the player's main inventory; returns its slot.</summary>
        internal Identity Give(Player player, int templateId)
        {
            int slot = _nextSlot++;
            Item item = _items.CreateWithNewInstance(templateId, templateId, 1, ItemSource.Loot);
            OnTick(() => Assert.IsTrue(player.Inventory.Inventory.Add(slot, item)));
            return new Identity { Type = IdentityType.Inventory, Instance = slot };
        }

        /// <summary>The client's GenericCmd Use on the world item, on the playfield's tick.</summary>
        internal void Use(Player player, WorldItem item)
        {
            OnTick(() => Send(player, item));
            Settle();
        }

        internal void Send(Player player, WorldItem item)
            => _handler.Handle(new GenericCmdMessage
            {
                Identity = player.Identity, Action = GenericCmdAction.Use, Count = 1, User = player.Identity, Target = item.Identity
            }, _sessions[player]);

        /// <summary>The client's GenericCmd UseItemOnItem with an inventory item on the world item.</summary>
        internal void UseItemOn(Player player, Identity source, WorldItem item)
        {
            OnTick(() => _handler.Handle(new GenericCmdMessage
            {
                Identity = player.Identity, Action = GenericCmdAction.UseItemOnItem, Count = 1, User = player.Identity,
                Source = source, Target = item.Identity
            }, _sessions[player]));
            Settle();
        }

        internal void Complete(Player player, string hash)
        {
            OnTick(() => Assert.IsTrue(_quests.TryComplete(player, hash, out string result), result));
            Settle();
        }

        internal PlayerQuest Quest(Player player, string hash)
            => _quests.GetLog(player).Quests.Values.Single(quest => quest.QuestId == hash);

        /// <summary>How often an item's SpawnQuest gave <paramref name="hash"/> (QuestService logs each give).</summary>
        internal int Assigned(string hash)
            => Log.Information.Count(line => line.StartsWith("SpawnQuest " + hash + " ", StringComparison.Ordinal)
                && line.Contains("Gave quest " + hash, StringComparison.Ordinal));

        internal List<NpcCharacter> Spawned(string? hash = null)
            => _registry.Dynels().OfType<NpcCharacter>().Where(npc => hash == null || npc.SpawnHash == hash).ToList();

        internal IReadOnlyList<MessageBody> Sent(Player player) => _sessions[player].Sent;

        internal bool IsInWorld(WorldItem item) => _registry.TryGet(item.Identity, out Dynel? registered) && ReferenceEquals(registered, item);

        /// <summary>Lets every queued quest transaction run, then its result apply on the playfield's tick.</summary>
        void Settle()
        {
            foreach (Player player in _players.Values)
                _flush.HardFlush(player);
            OnTick(() => ((PlayfieldInboundQueue)Get(_world, "_inbound")).Drain(null!, null!, _world));
        }

        internal void OnTick(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        /// <summary>Runs every transaction against a store that holds each player's quests as the tick shows them.</summary>
        IMissionDao MissionDao()
        {
            CharacterQuestCompletionSnapshotData Stored(int characterId, string questId)
            {
                PlayerQuest quest = _quests.GetLog(_players[characterId]).Quests.Values.Single(held => held.QuestId == questId);
                return new CharacterQuestCompletionSnapshotData
                {
                    CharacterId = characterId, QuestId = questId, Source = (int)quest.Source,
                    AssignedAtUtcTicks = quest.AssignedAtUtc.Ticks, AcgBuildingGeneratorJson = quest.AcgBuildingGeneratorJson!
                };
            }

            ICompletionTransaction Transaction(int characterId) => Fake<ICompletionTransaction>((method, args) => method.Name switch
            {
                "get_CharacterId" => characterId,
                nameof(ICharacterQuestCompletionTransaction.ReadCharacterQuest) => Stored(characterId, (string)args![0]!),
                nameof(ICharacterQuestCompletionTransaction.TryEarnCharacterQuest) => new CharacterQuestCompletionResult
                {
                    Status = CharacterQuestCompletionStatus.Earned, Quest = Stored(characterId, ((CharacterQuestEarnRequest)args![0]!).QuestId)
                },
                nameof(ICharacterQuestCompletionTransaction.TryCompleteCharacterQuest) => new CharacterQuestCompletionResult
                {
                    Status = CharacterQuestCompletionStatus.Applied
                },
                _ => throw new AssertFailedException("Unexpected mission transaction call " + method.Name)
            });
            return Fake<IMissionDao>((method, args) =>
            {
                if (method.Name != nameof(IMissionDao.Execute))
                    throw new AssertFailedException("Unexpected mission DAO call " + method.Name);
                try
                {
                    return ((Delegate)args![^1]!).DynamicInvoke(Transaction((int)args[0]!));
                }
                catch (TargetInvocationException failure) when (failure.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure.InnerException).Throw();
                    throw;
                }
            });
        }

        public void Dispose()
        {
            _flush.Dispose();
            _services.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>A death cancels pending equips (Character.InterruptTimedActions); nobody here has one.</summary>
    static InventoryMoveService IdleMoves()
    {
        var moves = Blank<InventoryMoveService>();
        Set(moves, "_gate", new object());
        Set(moves, "_pending", Activator.CreateInstance(Field(typeof(InventoryMoveService), "_pending").FieldType)!);
        return moves;
    }

    /// <summary>The stock templates of the ship's items, read once from the private items.dat.</summary>
    static readonly Lazy<Dictionary<int, ItemTemplate>> RealTemplates = new(() =>
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        string path = string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, "items.dat");
        var templates = new Dictionary<int, ItemTemplate>();
        if (!File.Exists(path))
            return templates;
        foreach (DatItemTemplate entry in ItemsDatReader.Read(path))
        {
            if (entry.ID is StrangeDevice or PowerCoreSlot or PowerCore)
                templates[entry.ID] = DatItemMapper.ToTemplate(entry, entry.Name ?? string.Empty);
        }
        return templates;
    });

    sealed class Items : IItemBuilder
    {
        internal readonly Dictionary<int, ItemTemplate> Extra = new();
        int _next = 800000;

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
        {
            if (Extra.TryGetValue(lowId, out ItemTemplate? extra))
                return extra;
            if (lowId is StrangeDevice or PowerCoreSlot or PowerCore)
            {
                if (!RealTemplates.Value.TryGetValue(lowId, out ItemTemplate? real))
                    Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (items.dat with template " + lowId + ").");
                return real!;
            }

            return new ItemTemplate { Id = lowId, Quality = quality };
        }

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

    sealed class QuestStore : ICharacterQuestStore
    {
        public bool TryAssignDungeonQuest(int ownerId, GeneratedQuestRow quest, CharacterQuestRow characterRow,
            QuestDungeonKeyItemRow key, QuestDungeonKeyItemRow? sourceItem) => throw new AssertFailedException("No dungeon mission here.");
        public IList<CharacterQuestRow> Load(int characterId) => [];
        public IList<GeneratedQuestRow> LoadGeneratedFor(int characterId) => [];
        public GeneratedQuestRow? LoadGenerated(string questId) => null;
        public void Save(CharacterQuestRow row) { }
        public void SaveGenerated(GeneratedQuestRow row) { }
        public bool TryAcceptOfferQuest(int ownerId, int offerType, int offerInstance, GeneratedQuestRow quest,
            CharacterQuestRow characterRow, QuestDungeonKeyItemRow key, long nowUtcTicks) => throw new AssertFailedException("No terminal offer here.");
        public string? TryAddDuplicateKey(int sourceKeyInstanceId, QuestDungeonKeyItemRow copy, int maxKeys, long nowUtcTicks) => null;
        public IDictionary<int, string> LoadKeyQuests(IReadOnlyCollection<int> keyInstanceIds) => new Dictionary<int, string>();
        public IList<RetiredDungeonKey> EndQuestKeys(string questId) => [];
        public IList<int> RetireUnlinkedKeys(IReadOnlyCollection<int> keyInstanceIds, int keyLowId) => [];
        public int RetireDeadKeysForCharacter(int characterId, int keyLowId, IReadOnlyCollection<int> ownedContainerTypes, int bagContainerType) => 0;
        public IList<string> LoadExpiredQuestsWithKeys(long nowUtcTicks, int limit) => [];
        public int PurgeEndedGeneratedQuests(long cutoffUtcTicks, int limit) => 0;
        public void CloseCharacterQuests(string questId, int state, long nowUtcTicks) { }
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

        internal readonly ConcurrentQueue<string> Information = new();

        public void Debug(string message) { }
        public void Info(string message) => Information.Enqueue(message);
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

    /// <summary>The transaction the quest completion code casts the mission DAO's transaction to.</summary>
    public interface ICompletionTransaction : IMissionDaoTransaction, ICharacterQuestCompletionTransaction
    {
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
