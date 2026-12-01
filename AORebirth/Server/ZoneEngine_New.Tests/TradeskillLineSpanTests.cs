namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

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
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Tradeskills;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// rubi-ka.org team request 55: a recipe's Source and Target can name spans of an ItemGroups.csv item line, as results
/// already do. Viral Weapon Upgrade + any Energy Shield (group 340, ten bands 122368 .. 122386) listed only the QL 200
/// target, so a Quality Energy Shield (122378) found no recipe. Each case drags the two items together the way the client
/// does and checks what the player ends up holding.
/// </summary>
[TestClass]
public sealed class TradeskillLineSpanTests
{
    const int PlayerId = 52550001;
    const int Upgrade = 272266, Result = 248421;
    const int EnergyShieldFirst = 122368, Quality = 122378, EnergyShieldLast = 122386;
    const int OtherLineItem = 300100;

    /// <summary>Energy Shield, group 340: ten bands, nine low/high pairs and the QL 200 end alone.</summary>
    static readonly (int Low, int High, int Ql)[] Bands =
    [
        (122368, 122369, 10), (122370, 122371, 30), (122372, 122373, 50), (122374, 122375, 70), (122376, 122377, 90),
        (122378, 122379, 110), (122380, 122381, 140), (122382, 122383, 160), (122384, 122385, 190), (122386, 122386, 200)
    ];

    static readonly Dictionary<int, int> Ql = new()
    {
        [122368] = 1, [122369] = 20, [122370] = 21, [122371] = 40, [122372] = 41, [122373] = 60, [122374] = 61, [122375] = 80,
        [122376] = 81, [122377] = 100, [122378] = 101, [122379] = 125, [122380] = 126, [122381] = 150, [122382] = 151,
        [122383] = 175, [122384] = 176, [122385] = 199, [122386] = 200, [Upgrade] = 200, [Result] = 1, [Result + 1] = 200,
        [OtherLineItem] = 50, [OtherLineItem + 1] = 100
    };

    static readonly string ItemGroups = "group,item_id,froob_friendly,in_game,rollable\n"
        + string.Concat(Enumerable.Range(122368, 19).Select(id => "340," + id + ",1,1,1\n"))
        + "9000," + OtherLineItem + ",1,1,1\n9000," + (OtherLineItem + 1) + ",1,1,1\n";

    [TestMethod]
    public void AWholeLineTargetSpanCombinesEveryEnergyShieldBand()
    {
        using var rig = new Rig(Recipe(targetSpans: [[EnergyShieldFirst, EnergyShieldLast]]));

        foreach ((int low, int high, int ql) in Bands)
        {
            Item result = rig.Combine(low, high, ql);
            Assert.AreEqual(Result, result.LowId, "band " + low + "/" + high);
            Assert.AreEqual(ql, result.Quality);
        }

        rig.AssertNoFailure();
    }

    [TestMethod]
    public void APartLineTargetSpanTakesOnlyQl101AndUp()
    {
        using var rig = new Rig(Recipe(targetSpans: [[Quality, EnergyShieldLast]]));

        foreach ((int low, int high, int ql) in Bands)
        {
            if (Ql[low] >= 101)
            {
                rig.Combine(low, high, ql);
                continue;
            }

            int before = rig.Count;
            Assert.AreEqual(TradeskillService.CombineOutcome.NoRecipe, rig.TryCombine(low, high, ql), "band " + low + "/" + high);
            Assert.AreEqual(before + 2, rig.Count, "both items kept, nothing made");
            Assert.IsFalse(rig.Holds(Result));
        }

        rig.AssertNoFailure();
    }

    [TestMethod]
    public void TheEndsOfASpanMayBeGivenEitherWay()
    {
        using var rig = new Rig(Recipe(targetSpans: [[EnergyShieldLast, Quality]]));

        rig.Combine(122378, 122379, 110);
        Assert.AreEqual(TradeskillService.CombineOutcome.NoRecipe, rig.TryCombine(122376, 122377, 90));
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void ASourceSpanMatchesTheWayATargetSpanDoes()
    {
        var recipe = new TradeskillRecipe
        {
            Key = "shield>upgrade", SourceSpans = [[Quality, EnergyShieldLast]], Target = [Upgrade],
            Result = new TradeskillResult { LowId = Result, HighId = Result + 1 }, ResultQl = TradeskillResultQl.Source,
            ConsumeSource = true, ConsumeTarget = true
        };
        using var rig = new Rig(recipe);

        Item result = rig.Combine(122380, 122381, 140, shieldIsSource: true);
        Assert.AreEqual(140, result.Quality);
        Assert.AreEqual(TradeskillService.CombineOutcome.NoRecipe, rig.TryCombine(122368, 122369, 10, shieldIsSource: true));
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void ARecipeWithoutSpansMatchesOnlyItsListedIds()
    {
        using var rig = new Rig(Recipe(target: [EnergyShieldLast]));

        rig.Combine(EnergyShieldLast, EnergyShieldLast, 200);
        Assert.AreEqual(TradeskillService.CombineOutcome.NoRecipe, rig.TryCombine(122378, 122379, 110),
            "a line-mate of a plain id is not that id");
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void PlainIdsAndSpansBothMatch()
    {
        using var rig = new Rig(Recipe(target: [OtherLineItem], targetSpans: [[Quality, EnergyShieldLast]]));

        rig.Combine(OtherLineItem, OtherLineItem + 1, 75);
        rig.Combine(122384, 122385, 190);
        Assert.AreEqual(TradeskillService.CombineOutcome.NoRecipe, rig.TryCombine(122372, 122373, 50));
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void ASpanAcrossTwoLinesIsRefusedAndListedAndTheRestStillMatches()
    {
        using var rig = new Rig(Recipe(target: [EnergyShieldLast],
            targetSpans: [[EnergyShieldFirst, OtherLineItem], [Quality, EnergyShieldLast]]));

        StringAssert.Contains(rig.Log.Problems, "TargetSpans [122368, 300100] refused");
        Assert.AreEqual(1, rig.Tradeskills.Catalog.Problems.Count);
        Assert.AreEqual(TradeskillService.CombineOutcome.NoRecipe, rig.TryCombine(122368, 122369, 10), "the refused span matches nothing");
        Assert.AreEqual(TradeskillService.CombineOutcome.NoRecipe, rig.TryCombine(OtherLineItem, OtherLineItem + 1, 75));
        rig.Combine(122378, 122379, 110);
        rig.Combine(EnergyShieldLast, EnergyShieldLast, 200);
    }

    [TestMethod]
    public void ARecipeWhoseOnlySpanIsRefusedMatchesNothing()
    {
        using var rig = new Rig(Recipe(targetSpans: [[EnergyShieldFirst, 999999]]));

        Assert.AreEqual(0, rig.Tradeskills.Catalog.Count);
        Assert.AreEqual(TradeskillService.CombineOutcome.NoRecipe, rig.TryCombine(122368, 122369, 10));
        StringAssert.Contains(rig.Log.Problems, "not in one ItemGroups.csv line");
    }

    [TestMethod]
    public void TheWindowMarksASpanItemAsATarget()
    {
        using var rig = new Rig(Recipe(targetSpans: [[Quality, EnergyShieldLast]]));

        Assert.IsTrue(rig.Tradeskills.Catalog.CanBeTarget(122380, 122381));
        Assert.IsFalse(rig.Tradeskills.Catalog.CanBeTarget(122370, 122371));
        Assert.IsTrue(rig.Tradeskills.Catalog.CanBeSource(Upgrade, Upgrade));
    }

    [TestMethod]
    public void TheFileFormReloadsAndAPullListsARefusedSpan()
    {
        using var rig = new Rig(Recipe(target: [EnergyShieldLast]));
        File.WriteAllText(Path.Combine(rig.Root, TradeskillCatalog.FileName), """
            { "Recipes": [
              { "Key": "272266>122378", "Source": [272266], "Target": [], "TargetSpans": [[122378, 122386]],
                "Result": { "LowId": 248421, "HighId": 248422 }, "ConsumeSource": true, "ConsumeTarget": true },
              { "Key": "bad", "Source": [272266], "Target": [], "TargetSpans": [[122368, 300100]],
                "Result": { "LowId": 248421, "HighId": 248422 } }
            ] }
            """);

        AORebirth.Modules.Content.GameDataReloadResult pull = rig.Tradeskills.ReloadCatalog();

        Assert.IsTrue(pull.Ok);
        Assert.AreEqual(1, pull.Entries, "the recipe with only a refused span is left out");
        Assert.AreEqual(1, pull.Problems.Count);
        StringAssert.Contains(pull.Problems[0], "recipe bad: TargetSpans [122368, 300100] refused");
        rig.Combine(122378, 122379, 110);
        Assert.AreEqual(TradeskillService.CombineOutcome.NoRecipe, rig.TryCombine(122376, 122377, 90));
    }

    [TestMethod]
    public void EveryPublishedRecipeMatchesAsBeforeWithSpansResolved()
    {
        string? root = Environment.GetEnvironmentVariable("AO_REBIRTH_GAMEDATA_PATH");
        if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, TradeskillCatalog.FileName)))
            Assert.Inconclusive("private GameData Tradeskills.json not available");

        // As before spans: a held item matches a recipe when its id is listed, and the earliest such recipe wins.
        TradeskillCatalog published = TradeskillCatalog.Load(root!).WithSpans((int a, int b, out string refusal) =>
        {
            refusal = "no item lines in this check";
            return null;
        });

        Assert.AreEqual(0, published.Problems.Count, "the published file has no spans yet");
        foreach (TradeskillRecipe recipe in published.Recipes)
        {
            foreach (int source in recipe.Source.Distinct())
            {
                foreach (int target in recipe.Target.Distinct())
                {
                    Assert.IsTrue(published.TryMatch(source, source, target, target, out TradeskillRecipe found, out bool swapped), recipe.Key);
                    Assert.IsTrue(found.Order <= recipe.Order, recipe.Key);
                    (int s, int t) = swapped ? (target, source) : (source, target);
                    Assert.IsTrue(found.Source.Contains(s) && found.Target.Contains(t), recipe.Key + " matched " + found.Key);
                    Assert.IsTrue(published.CanBeSource(source, source) && published.CanBeTarget(target, target), recipe.Key);
                }
            }
        }
    }

    [TestMethod]
    public void PrivateItemGroupsHoldTheEnergyShieldLine()
    {
        string? root = Environment.GetEnvironmentVariable("AO_REBIRTH_GAMEDATA_PATH");
        if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, ItemLineCatalog.FileName)))
            Assert.Inconclusive("private GameData ItemGroups.csv not available");

        Assert.IsTrue(ItemLineCatalog.Load(root!).TryGetLine(EnergyShieldFirst, out IReadOnlyList<int> line));
        CollectionAssert.AreEquivalent(Enumerable.Range(122368, 19).ToArray(), line.ToArray());
    }

    static TradeskillRecipe Recipe(int[]? target = null, int[][]? targetSpans = null) => new()
    {
        Key = "272266>shield", Source = [Upgrade], Target = target ?? [], TargetSpans = targetSpans ?? [],
        Result = new TradeskillResult { LowId = Result, HighId = Result + 1 }, ResultQl = TradeskillResultQl.Target,
        ConsumeSource = true, ConsumeTarget = true
    };

    sealed class Rig : IDisposable
    {
        internal readonly Logger Log = new();
        internal readonly Player Player;
        internal readonly TradeskillService Tradeskills;
        internal readonly string Root;
        readonly Items _items;
        readonly InventoryFlushService _flush;
        readonly Store _store = new();
        int _nextInstance = 52560000;

        internal Rig(TradeskillRecipe recipe)
        {
            var templates = Ql.ToDictionary(pair => pair.Key, pair => new ItemTemplate { Id = pair.Key, Quality = pair.Value, Name = "item " + pair.Key });
            var catalog = new TemplateCatalog(templates);
            _items = new Items(catalog);

            Root = Path.Combine(Path.GetTempPath(), "tradeskill-spans-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, ItemLineCatalog.FileName), ItemGroups);

            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = PlayerId }, Log, _items) { FirstName = "Crafter" };
            Player.Inventory.Apply(new CharacterHydrationResult(), PlayerId, _items);
            Player.EnterOnline(new Session());

            Player crafter = Player;
            _flush = new InventoryFlushService(_ => null, () => [crafter], _store, Log);
            var actions = new InventoryActionService(_store, _flush, new InstanceIds(), Log);
            string root = Root;
            Tradeskills = new TradeskillService(new TradeskillCatalog([recipe]), actions, _items, catalog, Log,
                Fake<IGameData>((method, _) => method.Name == "get_RootPath" ? root : null));
        }

        internal int Count => Player.Inventory.Inventory.Content.Count;

        internal bool Holds(int lowId) => Player.Inventory.Inventory.Content.Values.Any(item => item.LowId == lowId);

        /// <summary>Drags an Upgrade onto a fresh shield of the band (or the shield onto it); returns the one item made.</summary>
        internal Item Combine(int low, int high, int ql, bool shieldIsSource = false)
        {
            var before = new HashSet<Item>(Player.Inventory.Inventory.Content.Values, ReferenceEqualityComparer.Instance);
            Assert.AreEqual(TradeskillService.CombineOutcome.Combined, TryCombine(low, high, ql, shieldIsSource), "band " + low + "/" + high);
            Item result = Player.Inventory.Inventory.Content.Values.Single(item => !before.Contains(item));
            Assert.AreEqual(before.Count + 1, Count, "both used items are gone, one item is made");
            _flush.HardFlush(Player);
            Assert.IsTrue(_store.Inserted(result.InstanceId), "the result's row is written");
            return result;
        }

        internal TradeskillService.CombineOutcome TryCombine(int low, int high, int ql, bool shieldIsSource = false)
        {
            Container page = Player.Inventory.Inventory;
            int upgradeSlot = Add(page, Upgrade, Upgrade, 200);
            int shieldSlot = Add(page, low, high, ql);
            var upgrade = new Identity { Type = IdentityType.Inventory, Instance = upgradeSlot };
            var shield = new Identity { Type = IdentityType.Inventory, Instance = shieldSlot };
            return shieldIsSource ? Tradeskills.TryCombineDrag(Player, shield, upgrade) : Tradeskills.TryCombineDrag(Player, upgrade, shield);
        }

        int Add(Container page, int low, int high, int ql)
        {
            int slot = Enumerable.Range(page.Offset, page.Capacity).First(s => !page.Content.ContainsKey(s));
            Item item = _items.Create(low, high, ql, ItemSource.Loot, instanceId: Interlocked.Increment(ref _nextInstance));
            item.IsPersisted = true;
            Assert.IsTrue(page.Add(slot, item));
            _store.Seed(item.InstanceId);
            return slot;
        }

        internal void AssertNoFailure()
        {
            Assert.AreEqual(string.Empty, Log.Problems);
            Assert.IsFalse(Player.IsPersistenceQuarantined);
        }

        public void Dispose()
        {
            _flush.Dispose();
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
        }
    }

    static T Fake<T>(Func<MethodInfo, object?[], object?> handler) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[], object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            object? value = Handler!(targetMethod!, args ?? []);
            if (value != null || targetMethod!.ReturnType == typeof(void) || !targetMethod.ReturnType.IsValueType)
                return value;
            return Activator.CreateInstance(targetMethod.ReturnType);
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
        readonly ConcurrentDictionary<int, bool> _inserted = new();

        internal void Seed(int instanceId) { }

        internal bool Inserted(int instanceId) => _inserted.ContainsKey(instanceId);

        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks)
        {
            foreach (ItemInstanceRecord insert in inserts)
                _inserted[insert.InstanceId] = true;
        }

        public void Persist(TradePersistenceBatch batch) { }

        public void Persist(InventoryMutationBatch batch)
        {
            foreach (ItemInstanceRecord insert in batch.Inserts)
                _inserted[insert.InstanceId] = true;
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

    sealed class Items(IItemTemplateCatalog catalog) : IItemBuilder
    {
        int _next = 52570000;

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
            catalog.TryGet(lowId, out ItemTemplate low);
            return new ItemTemplate { Id = lowId, Quality = quality, Name = low?.Name ?? "item " + lowId };
        }

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class InstanceIds : IItemInstanceIdAllocator
    {
        int _next = 52580000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }
}
