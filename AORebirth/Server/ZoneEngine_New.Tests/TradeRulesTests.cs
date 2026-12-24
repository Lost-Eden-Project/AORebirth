namespace ZoneEngine_New.Tests
{
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using AORebirth.Enums;

    using SmokeLounge.AOtomation.Messaging.GameData;

    using ZoneEngine_New.Core.Trade;

    [TestClass]
    public sealed class TradeRulesTests
    {
        const int LowId = 100;
        const int HighId = 200;

        static readonly StubCatalog Catalog = new StubCatalog()
            .Add(LowId, quality: 1, price: 100)
            .Add(HighId, quality: 200, price: 10000)
            .Add(300, quality: 50, price: 500)
            .Add(264936, quality: 1, price: 1)
            .Add(264937, quality: 99, price: 1948)
            .Add(264202, quality: 1, price: 1)
            .Add(264203, quality: 300, price: 12000)
            .Add(264198, quality: 1, price: 1)
            .Add(264199, quality: 300, price: 11250)
            .Add(264204, quality: 1, price: 1)
            .Add(264205, quality: 300, price: 7500)
            .Add(267560, quality: 1, price: 100)
            .Add(267561, quality: 300, price: 24000);

        [TestMethod]
        public void ClampCashKeepsValueInsideClientSafeRange()
        {
            Assert.AreEqual(0, TradeRules.ClampCash(-1));
            Assert.AreEqual(0, TradeRules.ClampCash(0));
            Assert.AreEqual(1234, TradeRules.ClampCash(1234));
            Assert.AreEqual(TradeRules.MaxCash, TradeRules.ClampCash(TradeRules.MaxCash));
            Assert.AreEqual(TradeRules.MaxCash, TradeRules.ClampCash(long.MaxValue));
        }

        [TestMethod]
        public void ItemValueReturnsLowPriceAtBottomOfTheBandAndHighPriceAtTop()
        {
            Assert.AreEqual(100, TradeRules.ItemValue(Catalog, LowId, HighId, quality: 1));
            Assert.AreEqual(10000, TradeRules.ItemValue(Catalog, LowId, HighId, quality: 200));
        }

        [TestMethod]
        public void ItemValueScalesQuadraticallyBetweenTemplates()
        {
            // QL100 sits just under halfway up the 1-200 band, so it costs roughly a quarter of
            // the 100..10000 value spread: 100 + 99^2 * 9900 / 199^2.
            int mid = TradeRules.ItemValue(Catalog, LowId, HighId, quality: 100);
            Assert.AreEqual(2550, mid);
        }

        /// <summary>Prices retail showed and charged for QL 25 Ofab pieces, in a shop that sells at 100%.</summary>
        [TestMethod]
        [DataRow(264936, 264937, 117)] // Ofab Panther Mk 1
        [DataRow(264202, 264203, 78)] // Body Armor
        [DataRow(264198, 264199, 73)] // Pants
        [DataRow(264204, 264205, 49)] // Sleeves
        [DataRow(267560, 267561, 253)] // Jayde's Odyssey ring
        public void OfabPricesMatchRetail(int lowId, int highId, int price)
        {
            int value = TradeRules.ItemValue(Catalog, lowId, highId, quality: 25);
            Assert.AreEqual(price, TradeRules.BuyPrice(value, sellModifier: 100, skillSteps: 0));
        }

        [TestMethod]
        public void BuyPriceTruncatesThePriceAndThenTheDiscount()
        {
            Assert.AreEqual(103, TradeRules.BuyPrice(99, sellModifier: 105, skillSteps: 0));
            Assert.AreEqual(93, TradeRules.BuyPrice(99, sellModifier: 105, skillSteps: 10));
        }

        [TestMethod]
        public void ItemValueUsesLowPriceWhenTemplatesShareQuality()
        {
            Assert.AreEqual(500, TradeRules.ItemValue(Catalog, 300, 300, quality: 50));
        }

        [TestMethod]
        public void ItemValueIsZeroForUnknownTemplates()
        {
            Assert.AreEqual(0, TradeRules.ItemValue(Catalog, 999, 999, quality: 50));
        }

        [TestMethod]
        public void PricingSkillStepsClampsComputerLiteracyToZeroThroughThreeThousand()
        {
            Assert.AreEqual(0, TradeRules.PricingSkillSteps(-100));
            Assert.AreEqual(0, TradeRules.PricingSkillSteps(0));
            Assert.AreEqual(25, TradeRules.PricingSkillSteps(1000));
            Assert.AreEqual(75, TradeRules.PricingSkillSteps(TradeRules.MaxPricingComputerLiteracy));
            Assert.AreEqual(75, TradeRules.PricingSkillSteps(TradeRules.MaxPricingComputerLiteracy + 1));
            Assert.AreEqual(75, TradeRules.PricingSkillSteps(int.MaxValue));
        }

        [TestMethod]
        public void PricingSkillStepsUsesTheVendorConfiguredSkill()
        {
            var shopper = TestWorld.CreatePlayer(9010);
            shopper.Stats.Set(CharacterStat.ComputerLiteracy, 0);
            shopper.Stats.Set(CharacterStat.Psychology, 800);

            Assert.AreEqual(20, TradeRules.PricingSkillSteps(shopper, (int)CharacterStat.Psychology));
        }

        [TestMethod]
        public void ShopPricesStopChangingOnceComputerLiteracyHitsTheCap()
        {
            int atCap = TradeRules.PricingSkillSteps(TradeRules.MaxPricingComputerLiteracy);
            int overCap = TradeRules.PricingSkillSteps(9000);

            Assert.AreEqual(
                TradeRules.BuyPrice(1000, sellModifier: 100, skillSteps: atCap),
                TradeRules.BuyPrice(1000, sellModifier: 100, skillSteps: overCap));
            Assert.AreEqual(
                TradeRules.SellPrice(1000, buyModifier: 10, skillSteps: atCap),
                TradeRules.SellPrice(1000, buyModifier: 10, skillSteps: overCap));
        }

        [TestMethod]
        public void BuyPriceDropsAsComputerLiteracyStepsRise()
        {
            // value 1000, sellmodifier 100 => 1000 credits with no skill discount.
            Assert.AreEqual(1000, TradeRules.BuyPrice(1000, sellModifier: 100, skillSteps: 0));
            Assert.AreEqual(900, TradeRules.BuyPrice(1000, sellModifier: 100, skillSteps: 10));
            Assert.AreEqual(0, TradeRules.BuyPrice(1000, sellModifier: 100, skillSteps: 100));
        }

        [TestMethod]
        public void BuyPriceNeverGoesNegativeWhenSkillExceedsTheDiscountRange()
        {
            Assert.AreEqual(0, TradeRules.BuyPrice(1000, sellModifier: 100, skillSteps: 250));
        }

        [TestMethod]
        public void SellPriceRisesWithComputerLiteracyStepsAndVendorBuyModifier()
        {
            Assert.AreEqual(100, TradeRules.SellPrice(1000, buyModifier: 10, skillSteps: 0));
            Assert.AreEqual(110, TradeRules.SellPrice(1000, buyModifier: 10, skillSteps: 10));
            Assert.AreEqual(0, TradeRules.SellPrice(1000, buyModifier: 0, skillSteps: 10));
        }

    }
}
