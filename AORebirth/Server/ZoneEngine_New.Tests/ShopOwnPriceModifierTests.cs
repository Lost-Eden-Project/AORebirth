namespace ZoneEngine_New.Tests;

using System;

using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Trade;

/// <summary>
/// Bug #644: a Trader selling to the Clan Specialist Commerce shop got the same price as at any other shop. The shop's
/// own record buys at 7 where an ordinary Clan shop buys at 4; database vendor rows (0.05 / 1.00 on every row,
/// since removed) overwrote both modifiers. Driven with the real shop records.
/// </summary>
[TestClass]
public sealed class ShopOwnPriceModifierTests
{
    const int ClanSpecialistCommerce = 99538;
    const int ClanAdvancedCars = 99541;

    [TestMethod]
    public void TheTraderShopKeepsItsOwnBetterBuyPrice()
    {
        VendingMachine trader = Bind(ClanSpecialistCommerce);
        VendingMachine ordinary = Bind(ClanAdvancedCars);

        Assert.AreEqual(7, trader.BuyModifier, "the Trader shop's own buy modifier");
        Assert.AreEqual(4, ordinary.BuyModifier, "an ordinary Clan shop's own buy modifier");
        Assert.AreEqual(105, trader.SellModifier);
        Assert.AreEqual(105, ordinary.SellModifier);

        const int value = 100000;
        int steps = TradeRules.PricingSkillSteps(1000);
        int atTrader = TradeRules.SellPrice(value, trader.BuyModifier, steps);
        int atOrdinary = TradeRules.SellPrice(value, ordinary.BuyModifier, steps);
        Assert.AreEqual(atOrdinary * 7 / 4, atTrader, 1, "the Trader shop pays 75% more for the same item");
    }

    [TestMethod]
    public void NoShopPaysMoreForAnItemThanItCostsAtTheHighestPricingSkill()
    {
        int steps = TradeRules.PricingSkillSteps(int.MaxValue);
        foreach (int shop in new[] { ClanSpecialistCommerce, ClanAdvancedCars })
        {
            VendingMachine machine = Bind(shop);
            foreach (int value in new[] { 1, 7, 100, 12345, 1000000, 50000000 })
            {
                int buy = TradeRules.BuyPrice(value, machine.SellModifier, steps);
                int sell = TradeRules.SellPrice(value, machine.BuyModifier, steps);
                Assert.IsTrue(sell <= buy, "shop " + shop + " value " + value + ": buying for " + buy + " and selling back for "
                    + sell + " would make credits");
            }
        }
    }

    static VendingMachine Bind(int templateId)
    {
        var catalog = new ItemTemplateCatalog(new GameDataStore(new Logger()), new Logger());
        if (!catalog.TryGet(templateId, out ItemTemplate template))
            Assert.Inconclusive("The runtime items.dat lacks shop " + templateId + ".");

        var machine = new VendingMachine(new Identity { Type = IdentityType.VendingMachine, Instance = templateId }, template);
        return machine;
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
