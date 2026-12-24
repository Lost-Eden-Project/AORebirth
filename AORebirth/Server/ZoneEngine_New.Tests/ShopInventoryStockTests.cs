namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using AORebirth.Core.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using LostEden.Protocol.GameData;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Trade;

using CharacterStat = ZoneEngine_New.Core.Characters.CharacterStat;
using IdentityType = LostEden.Protocol.GameData.IdentityType;

/// <summary>
/// Shops stock only from their item record's own list. Each test rolls it as opening the shop does
/// (<see cref="ShopStock.EnsureFreshFromShopInventory"/>) and fails if a player would find the shop empty or wrong.
/// </summary>
[TestClass]
public sealed class ShopInventoryStockTests
{
    const int SuperiorOfficeSupplies = 297445;
    const int DependencyItem = 41325;
    const int AdvancedCalculator = 156059;
    const int ExpendableHologramCamera = 156054;

    /// <summary>
    /// Retail Superior ICC Office Supplies (QL 210-300; packet capture 2026-11-18) lists its QL 1 goods and the calculator
    /// at QL 200, once each.
    /// </summary>
    [TestMethod]
    public void AShopAboveItsItemsQualitiesStocksThemAtTheirHighest()
    {
        World world = LoadWorld();
        ItemTemplate shop = world.Template(SuperiorOfficeSupplies);

        IReadOnlyList<ShopStockSlot> slots = world.Roll(shop.ShopInventory);

        Assert.IsTrue(slots.Any(slot => slot.LowId == ExpendableHologramCamera && slot.Quality == 1), "The QL 1 camera is missing.");
        ShopStockSlot[] calculators = slots.Where(slot => slot.HighId == AdvancedCalculator).ToArray();
        Assert.AreEqual(1, calculators.Length);
        Assert.AreEqual(200, calculators[0].Quality);
        Assert.AreEqual(slots.Count, slots.Select(slot => (slot.LowId, slot.HighId, slot.Quality)).Distinct().Count(), "A line is listed twice.");
    }

    /// <summary>
    /// No open shop pays more for its own stock than it charges, at the best pricing skill, and none pays more than the
    /// cheapest ordinary shop (80%) charges: the Organization registration shop's record pays 100 and charges 2.
    /// </summary>
    [TestMethod]
    public void NoOpenShopPaysMoreThanAShopCharges()
    {
        const int cheapestShop = 80;
        World world = LoadWorld();
        int steps = TradeRules.PricingSkillSteps(TradeRules.MaxPricingComputerLiteracy);
        int open = 0;
        for (int id = 1; id < 400_000; id++)
        {
            if (!world.Catalog.TryGet(id, out ItemTemplate template) || template.ShopInventory.Count == 0)
                continue;
            VendingMachine shop = Machine(template);
            if (!shop.HasPrices)
                continue;

            open++;
            foreach (int value in new[] { 100, 10_000, 1_000_000 })
            {
                int pays = TradeRules.SellPrice(value, shop.BuyModifier, steps);
                Assert.IsTrue(pays <= TradeRules.BuyPrice(value, shop.SellModifier, steps), $"Shop {id} {template.Name} buys its stock back at a profit.");
                Assert.IsTrue(pays <= TradeRules.BuyPrice(value, cheapestShop, steps), $"Shop {id} {template.Name} pays more than a shop charges.");
            }
        }

        Assert.IsTrue(open > 500, "Only " + open + " shops have prices.");
    }

    [TestMethod]
    public void AShopWithoutPricesIsClosedAndAnOrdinaryOneKeepsItsOwn()
    {
        World world = LoadWorld();

        Assert.IsFalse(Machine(world.Template(DependencyItem)).HasPrices);
        VendingMachine ordinary = Machine(world.Template(SuperiorOfficeSupplies));
        Assert.IsTrue(ordinary.HasPrices);
        Assert.AreEqual(ordinary.Template.Stats[CharacterStat.BuyModifier], ordinary.BuyModifier);
    }

    /// <summary>
    /// Every restock of the Ofab weapon and armor vendors carries each piece at each QL, 25 to 300, as the retail captures
    /// list them: 60 melee weapon rows, and 7 pieces at 12 QLs for a profession.
    /// </summary>
    [TestMethod]
    [DataRow(266577, 5)]
    [DataRow(266562, 7)]
    [DataRow(266573, 7)]
    public void OfabVendorsAlwaysStockEveryPieceAtEveryQuality(int shopId, int pieces)
    {
        World world = LoadWorld();
        ItemTemplate shop = world.Template(shopId);
        for (int seed = 0; seed < 10; seed++)
        {
            IReadOnlyList<ShopStockSlot> slots = world.Roll(shop.ShopInventory, seed);
            for (int quality = 25; quality <= 300; quality += 25)
                Assert.IsTrue(slots.Count(slot => slot.Quality == quality) >= pieces,
                    $"{shop.Name} restock {seed}: {slots.Count(slot => slot.Quality == quality)} of {pieces} at QL {quality}.");
        }
    }

    static VendingMachine Machine(ItemTemplate template)
        => new(new Identity { Type = IdentityType.VendingMachine, Instance = 1 }, template);

    static World? _world;

    static World LoadWorld()
    {
        if (_world != null)
            return _world;
        string root = GameDataPaths.ResolveRuntimeRoot();
        if (!File.Exists(Path.Combine(root, "items.dat")))
            Assert.Inconclusive("items.dat is not in " + root);
        _world = new World();
        if (!_world.Catalog.TryGet(SuperiorOfficeSupplies, out ItemTemplate shop) || shop.ShopInventory.Count == 0
            || !_world.Data.TryGetHashTemplate("XFOB", out _))
            Assert.Inconclusive("The private GameData is not selected (AO_REBIRTH_GAMEDATA_PATH).");
        return _world;
    }

    sealed class World
    {
        public World()
        {
            var logger = new Logger();
            Data = new GameDataStore(logger);
            Catalog = new ItemTemplateCatalog(Data, logger);
            _minter = new HashItemMinter(Data, Catalog, new ItemBuilder(Catalog, logger));
        }

        readonly HashItemMinter _minter;

        public GameDataStore Data { get; }

        public ItemTemplateCatalog Catalog { get; }

        public ItemTemplate Template(int id) => Catalog.TryGet(id, out ItemTemplate template) ? template : throw new AssertFailedException("No template " + id);

        public IReadOnlyList<ShopStockSlot> Roll(IReadOnlyList<ShopInventoryEntry> lines, int seed = 1)
        {
            var stock = new ShopStock();
            stock.EnsureFreshFromShopInventory(lines, _minter, new Random(seed),
                (low, high) => Catalog.TryGet(low, out _) && Catalog.TryGet(high, out _));
            return stock.Slots;
        }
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
}
