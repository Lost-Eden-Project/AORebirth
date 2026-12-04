namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Inventory.Dat;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Tradeskills;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// 2,410 implant recipes paired the right high template with the low template of another implant (its id minus one). An
/// item blends its two templates, so a Multi Ranged cluster put into a QL 160 right-wrist implant (109530/109531) gave
/// 51 Rifle instead of 51 Multi Ranged, and its owner could not dual wield. Uses the GameData the engines run on.
/// </summary>
[TestClass]
public sealed class TradeskillImplantResultTests
{
    const int PlayerId = 52600001;
    const int MultiRangedBrightCluster = 101564;
    const int EmptyRightWristLow = 101197, EmptyRightWristHigh = 101198;

    static readonly Lazy<Dictionary<int, ItemTemplate>> Templates = new(() =>
    {
        var templates = new Dictionary<int, ItemTemplate>();
        foreach (DatItemTemplate entry in ItemsDatReader.Read(Path.Combine(Root(), GameDataPaths.ItemsFileName)))
            templates[entry.ID] = DatItemMapper.ToTemplate(entry, entry.Name ?? string.Empty);
        return templates;
    });

    static readonly Lazy<TradeskillCatalog> Recipes = new(() => TradeskillCatalog.Load(Root()));

    [TestMethod]
    public void AMultiRangedClusterGivesTheWearerMultiRanged()
    {
        using var rig = new Rig();
        int multiRanged = rig.Stat(CharacterStat.MultiRanged), rifle = rig.Stat(CharacterStat.Rifle);

        Item implant = rig.Combine((MultiRangedBrightCluster, MultiRangedBrightCluster, 200),
            (EmptyRightWristLow, EmptyRightWristHigh, 160));
        Assert.AreEqual("Right-Wrist Implant: Multi Ranged, Bright", implant.Definition!.Name);
        Assert.AreEqual(160, implant.Quality);

        rig.Wear(implant, ImplantSlots.Rightwrist);

        Assert.AreEqual(multiRanged + 51, rig.Stat(CharacterStat.MultiRanged), "the cluster's skill");
        Assert.AreEqual(rifle, rig.Stat(CharacterStat.Rifle), "no other skill");
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void EveryImplantRecipeMakesOneImplantFromItsLowToItsHighQuality()
    {
        Dictionary<int, ItemTemplate> templates = Templates.Value;
        TradeskillRecipe[] implants = Recipes.Value.Recipes.Where(recipe => recipe.Implant).ToArray();
        Assert.IsTrue(implants.Length > 50000, "the implant recipes are loaded");

        string[] wrong = implants
            .Where(recipe => recipe.Result.HighId > 0 && recipe.Result.HighId != recipe.Result.LowId)
            .Where(recipe => !templates.TryGetValue(recipe.Result.LowId, out ItemTemplate? low)
                || !templates.TryGetValue(recipe.Result.HighId, out ItemTemplate? high)
                || low.Name != high.Name || low.Quality >= high.Quality || !Modified(low).SequenceEqual(Modified(high)))
            .Select(recipe => recipe.Key + " -> " + recipe.Result.LowId + "/" + recipe.Result.HighId)
            .ToArray();

        Assert.AreEqual(0, wrong.Length, string.Join(", ", wrong.Take(10)));
    }

    /// <summary>The stats an implant changes while worn, in order.</summary>
    static IEnumerable<int> Modified(ItemTemplate template)
        => template.SpellList.TryGetValue(EventType.OnWear, out List<ItemSpell>? wear)
            ? wear.Where(spell => spell.Is(FunctionType.Modify)).Select(spell => Convert.ToInt32(spell.Arguments[0])).Order()
            : [];

    static string Root()
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !File.Exists(Path.Combine(root, GameDataPaths.ItemsFileName)))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (items.dat).");
        return root!;
    }

    sealed class Rig : IDisposable
    {
        readonly Logger _log = new();
        readonly Player _player;
        readonly ItemBuilder _items;
        readonly TradeskillService _tradeskills;
        readonly InventoryFlushService _flush;
        int _nextInstance = 52610000;

        internal Rig()
        {
            var catalog = new TemplateCatalog(Templates.Value);
            var ids = new InstanceIds();
            _items = new ItemBuilder(catalog, ids, _log);
            _player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = PlayerId }, _log, _items) { FirstName = "Crafter" };
            _player.Inventory.Apply(new CharacterHydrationResult(), PlayerId, _items);
            _player.EnterOnline(new Session());
            // QL 160 needs 480 Nano Programming; more would raise the result's QL.
            _player.Stats.Set(CharacterStat.NanoProgramming, 480);

            Player crafter = _player;
            var store = new Store();
            _flush = new InventoryFlushService(_ => null, () => [crafter], store, _log);
            IGameData gameData = DispatchProxy.Create<IGameData, GameDataProxy>();
            _tradeskills = new TradeskillService(Recipes.Value, new InventoryActionService(store, _flush, ids, _log), _items,
                catalog, _log, gameData);
        }

        internal int Stat(CharacterStat stat) => _player.Stats.GetOrZero(stat);

        /// <summary>Drags the first item onto the second; returns what the player now holds instead.</summary>
        internal Item Combine((int Low, int High, int Ql) source, (int Low, int High, int Ql) target)
        {
            Identity sourceSlot = Give(source), targetSlot = Give(target);
            Assert.AreEqual(TradeskillService.CombineOutcome.Combined, _tradeskills.TryCombineDrag(_player, sourceSlot, targetSlot));
            return _player.Inventory.Inventory.Content.Values.Single();
        }

        internal void Wear(Item implant, ImplantSlots slot)
        {
            Container bag = _player.Inventory.Inventory, page = _player.Inventory.Implant;
            bag.Content.Remove(bag.Content.Single(pair => ReferenceEquals(pair.Value, implant)).Key);
            Assert.IsTrue(page.Add(page.Offset + (int)slot - 1, implant));
            _player.RebaseStats();
        }

        Identity Give((int Low, int High, int Ql) item)
        {
            Container page = _player.Inventory.Inventory;
            int slot = Enumerable.Range(page.Offset, page.Capacity).First(free => !page.Content.ContainsKey(free));
            Item given = _items.Create(item.Low, item.High, item.Ql, ItemSource.Loot, instanceId: Interlocked.Increment(ref _nextInstance));
            given.IsPersisted = true;
            Assert.IsTrue(page.Add(slot, given));
            return new Identity { Type = IdentityType.Inventory, Instance = slot };
        }

        internal void AssertNoFailure()
        {
            _flush.HardFlush(_player);
            Assert.AreEqual(string.Empty, _log.Problems);
            Assert.IsFalse(_player.IsPersistenceQuarantined);
        }

        public void Dispose() => _flush.Dispose();
    }

    /// <summary>Only the GameData root is read: the real ItemGroups.csv and Text.json.</summary>
    public class GameDataProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "get_RootPath")
                return Root();
            return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
        }
    }

    sealed class TemplateCatalog(Dictionary<int, ItemTemplate> templates) : IItemTemplateCatalog
    {
        public IReadOnlyCollection<ItemTemplate> Templates => templates.Values;
        public bool TryGet(int aoid, out ItemTemplate template) => templates.TryGetValue(aoid, out template!);
        public ItemTemplate Require(int aoid) => templates[aoid];
    }

    sealed class Store : ICharacterCoalesceCommit, ITradePersistence, IInventoryMutationPersistence
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }
        public void Persist(TradePersistenceBatch batch) { }
        public void Persist(InventoryMutationBatch batch) { }
    }

    sealed class InstanceIds : IItemInstanceIdAllocator
    {
        int _next = 52620000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }

    sealed class Logger : IZoneLogger
    {
        readonly ConcurrentQueue<string> _problems = new();
        internal string Problems => string.Join(Environment.NewLine, _problems);
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) => _problems.Enqueue("WARN " + message);
        public void Error(string message) => _problems.Enqueue("ERROR " + message);
        public void Error(Exception exception, string message) => _problems.Enqueue("ERROR " + message + " " + exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }
}
