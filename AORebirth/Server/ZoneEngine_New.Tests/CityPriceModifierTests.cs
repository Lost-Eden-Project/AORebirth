namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

using AORebirth.Core.GameData;

using LostEden.Protocol;
using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Cities;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Inventory;

/// <summary>
/// Gameplay.json's cities modifiers on the player's path: the price the controller window shows, the bank check that
/// greys the purchase out, the credits the claim takes, and the monthly upkeep bill all use the same scaled price, and
/// a reload never scales it twice.
/// </summary>
public sealed partial class CityPlotTests
{
    const long DataUpkeep = 1_000_000;

    [TestMethod]
    public void AHalfPriceDistrictShowsAndChargesHalfTheDataPriceOnce()
    {
        var prices = new GameplayCities { PurchaseCostModifier = 0.5, UpkeepCostModifier = 0.25 };
        using var rig = new Rig(prices: prices);
        // A bank holding exactly the scaled price, short of the data's: the leader may buy.
        rig.SetBank(Price / 2);
        rig.OpenWindow(rig.Buyer);
        Assert.AreEqual(CityService.LeaseFull, rig.Signals(rig.Buyer, CitySignal.OpenGuiSession).Last().Int2);
        (int shownPrice, int shownUpkeep) = AreaPrices(rig);
        Assert.AreEqual(Price / 2, shownPrice, "the window shows the scaled purchase cost");
        Assert.AreEqual(DataUpkeep / 4, shownUpkeep, "and the scaled area upkeep");

        long cash = rig.Cash(rig.Buyer);
        rig.OnTick(() =>
        {
            for (int i = 0; i < 5; i++)
                rig.Cities.Buy(rig.Buyer, 0xC000);
        });
        rig.Settle();

        Assert.AreEqual(0, rig.Store.Bank, "the scaled price leaves the bank once, and only it");
        Assert.AreEqual(cash, rig.Cash(rig.Buyer), "the leader's own credits are untouched");
        Assert.AreEqual(OrganizationId, rig.Store.Load(Playfield, 0).OrganizationId);
        Assert.AreEqual(0, rig.Cities.RequestsInFlight(rig.Buyer));
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    [TestMethod]
    public void ADoubledPriceGreysOutABankShortOfItAndTakesNothing()
    {
        using var rig = new Rig(prices: new GameplayCities { PurchaseCostModifier = 2 });
        rig.SetBank(Price * 2 - 1);
        rig.OpenWindow(rig.Buyer);
        Assert.AreEqual(CityService.LeaseLimited, rig.Signals(rig.Buyer, CitySignal.OpenGuiSession).Last().Int2,
            "the bank holds more than the data's price but less than the scaled one");
        Assert.AreEqual(Price * 2, AreaPrices(rig).Price);
        Assert.AreEqual(DataUpkeep, AreaPrices(rig).Upkeep, "the upkeep modifier is left at 1");

        // A crafted click past the greyed-out button.
        rig.OnTick(() => rig.Cities.Buy(rig.Buyer, 0xC000));
        rig.Settle();
        Assert.AreEqual(0, rig.Store.Claims);
        Assert.AreEqual(Price * 2 - 1, rig.Store.Bank);
        Assert.IsFalse(rig.Store.Load(Playfield, 0).IsOwned);
    }

    [TestMethod]
    public void ABankEmptiedBelowTheScaledPriceBeforeTheClaimBuysNothing()
    {
        using var rig = new Rig(prices: new GameplayCities { PurchaseCostModifier = 1.5 });
        long scaled = Price * 3 / 2;
        rig.OpenWindow(rig.Buyer);
        // The tick's cached bank passes; a withdrawal elsewhere leaves the stored bank between the data and scaled prices.
        rig.Store.Bank = scaled - 1;
        rig.OnTick(() => rig.Cities.Buy(rig.Buyer, 0xC000));
        rig.Settle();
        Assert.AreEqual(1, rig.Store.Claims);
        Assert.AreEqual(scaled - 1, rig.Store.Bank, "the store charges the scaled price or nothing");
        Assert.IsFalse(rig.Store.Load(Playfield, 0).IsOwned);
    }

    [TestMethod]
    public void UpkeepBillsTheDistrictAndItsHousesAtTheModifierEveryPeriodWithoutCompounding()
    {
        using var rig = new Rig(prices: new GameplayCities { UpkeepCostModifier = 1.5 });
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.AreEqual(1, rig.Store.Load(Playfield, 0).Houses.Count(h => h.Standing), "the headquarters stands");

        // Land 1M and the headquarters 1M in the data, each times 1.5.
        long bill = (DataUpkeep + DataUpkeep) * 3 / 2;
        rig.Store.Bank = 10 * bill;
        for (int period = 1; period <= 2; period++)
        {
            rig.Store.Advance(TimeSpan.FromDays(31));
            rig.Cities.SweepDueNow();
            rig.Settle();
            Assert.AreEqual(10 * bill - period * bill, rig.Store.Bank, "period " + period + " bills the scaled upkeep once");
            Assert.IsTrue(rig.Store.Load(Playfield, 0).IsOwned);
        }

        // A bank one credit short of the scaled bill loses the district and keeps its credits.
        rig.Store.Bank = bill - 1;
        rig.Store.Advance(TimeSpan.FromDays(31));
        rig.Cities.SweepDueNow();
        rig.Settle();
        Assert.IsFalse(rig.Store.Load(Playfield, 0).IsOwned);
        Assert.AreEqual(bill - 1, rig.Store.Bank);
    }

    [TestMethod]
    public void ModifiersRoundToWholeCreditsAndZeroMakesItFree()
    {
        var third = new GameplayCities { PurchaseCostModifier = 1d / 3, UpkeepCostModifier = 0 };
        Assert.AreEqual(1, third.Purchase(2), "0.667 rounds to 1");
        Assert.AreEqual(1, third.Purchase(3));
        Assert.AreEqual(0, third.Purchase(1), "0.333 rounds to 0");
        Assert.AreEqual(0, third.Upkeep(1_000_000));
        Assert.AreEqual(2, new GameplayCities { PurchaseCostModifier = 0.5 }.Purchase(3), "a half rounds up");
        Assert.AreEqual(0, new GameplayCities { PurchaseCostModifier = 2 }.Purchase(-5), "never negative");
        Assert.AreEqual(long.MaxValue, new GameplayCities { PurchaseCostModifier = 100 }.Purchase(long.MaxValue / 2), "never wraps");
    }

    [TestMethod]
    public void TheCatalogScalesTheFilesPricesOnceAcrossReloads()
    {
        string root = GameDataPaths.ResolveRuntimeRoot();
        var raw = new CityCatalog(root);
        if (!raw.Enabled)
        {
            Assert.Inconclusive("The runtime GameData at " + root + " has no city data (" + raw.Rules.DisabledReason + ").");
            return;
        }

        var prices = new GameplayCities { PurchaseCostModifier = 0.5, UpkeepCostModifier = 3 };
        var scaled = new CityCatalog(root, prices);
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (CityPlayfieldDefinition playfield in raw.Playfields)
            {
                foreach (CityControllerDefinition controller in playfield.Controllers)
                {
                    Assert.IsTrue(scaled.TryGetController(playfield.PlayfieldId, controller.Index, out CityControllerDefinition priced));
                    Assert.AreEqual(prices.Purchase(controller.PurchaseCost), priced.PurchaseCost, "pass " + pass);
                    Assert.AreEqual(prices.Upkeep(controller.UpkeepCost), priced.UpkeepCost, "pass " + pass);
                    Assert.AreEqual(controller.BuildableTiles, priced.BuildableTiles);
                    Assert.AreEqual(controller.DynelInstance, priced.DynelInstance);
                }
            }

            foreach (HouseTemplateDefinition template in raw.AllTemplates)
            {
                Assert.IsTrue(scaled.TryGetTemplate(template.Id, out HouseTemplateDefinition priced));
                Assert.AreEqual(prices.Upkeep(template.Upkeep), priced.Upkeep, "pass " + pass);
                Assert.AreEqual(template.Type, priced.Type);
                Assert.AreEqual(template.InsideTemplate, priced.InsideTemplate);
                Assert.AreEqual(template.Footprint.TilesX, priced.Footprint.TilesX);
                Assert.AreEqual(template.Footprint.OccupiedCount, priced.Footprint.OccupiedCount);
                Assert.AreEqual(template.Doors.Count, priced.Doors.Count);
                Assert.AreEqual(template.Guards.Count, priced.Guards.Count);
                Assert.AreEqual(template.Collision.Count, priced.Collision.Count);
            }

            Assert.IsTrue(scaled.Reload().Ok, "a reload reads the files' own prices again");
        }
    }

    [TestMethod]
    public void GameplayJsonCitiesDefaultsToTheDataPricesAndRejectsBadModifiers()
    {
        GameplaySettings shipped = GameplaySettings.Load(RepoGameplayJson());
        Assert.AreEqual(0.1, shipped.Cities.PurchaseCostModifier, "the shipped config sells districts at a tenth of the data's price");
        Assert.AreEqual(0.1, shipped.Cities.UpkeepCostModifier, "and bills a tenth of the data's upkeep");

        Assert.IsTrue(LoadWithCities(null).Cities.IsIdentity, "an omitted section keeps the data's prices");
        GameplayCities loaded = LoadWithCities("""{ "purchaseCostModifier": 0.75, "upkeepCostModifier": 0 }""").Cities;
        Assert.AreEqual(0.75, loaded.PurchaseCostModifier);
        Assert.AreEqual(0, loaded.UpkeepCostModifier);

        foreach (string bad in new[]
        {
            """{ "purchaseCostModifier": -0.5 }""",
            """{ "upkeepCostModifier": -1 }""",
            """{ "purchaseCostModifier": 100.5 }""",
            "null",
        })
            Assert.ThrowsExactly<InvalidDataException>(() => LoadWithCities(bad), bad);
    }

    /// <summary>The district's AreaPrices signal (1000) last sent to the buyer: purchase cost and area upkeep.</summary>
    static (int Price, int Upkeep) AreaPrices(Rig rig)
    {
        AOTransportSignalMessage signal = ((Session)rig.Buyer.Session!).Sent.OfType<AOTransportSignalMessage>()
            .Last(s => (int)s.Signal == CityService.AreaPricesSignal);
        var writer = new PacketWriter();
        signal.Write(writer);
        var reader = new SpanReader(writer.ToArray());
        reader.ReadInt32();
        reader.ReadIdentity();
        reader.ReadByte();
        Assert.AreEqual(CityService.AreaPricesSignal, reader.ReadInt32());
        CityId.Read(ref reader);
        return (reader.ReadInt32(), reader.ReadInt32());
    }

    static GameplaySettings LoadWithCities(string? cities)
    {
        string path = Path.Combine(Path.GetTempPath(), "gameplay-cities-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, "{ \"schemaVersion\": 1, \"stuckLocation\": { \"playfield\": 566, \"x\": 440, \"y\": 29, \"z\": 285 }"
            + (cities == null ? string.Empty : ", \"cities\": " + cities) + " }");
        try
        {
            return GameplaySettings.Load(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    static string RepoGameplayJson([CallerFilePath] string here = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "Config", GameplaySettings.ConfigFileName));
}
