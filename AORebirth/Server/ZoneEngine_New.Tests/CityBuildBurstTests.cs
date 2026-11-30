namespace ZoneEngine_New.Tests;

using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Cities;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;

/// <summary>
/// The city planner's "Apply changes": the client sends the whole plan as one burst of ClientRequestBuild messages, the
/// new headquarters first and every other house straight after it (City GUI 100e498a / 100e90fc), without waiting for an
/// answer. Every house that is valid once the houses before it stand is built, and no request is dropped unanswered.
/// </summary>
public sealed partial class CityPlotTests
{
    const string HeadquartersFirstText = "Build the organization headquarters first.";
    const string CannotBuildThereText = "The house can not be built there.";
    const string BusyText = "Your earlier city changes are still being made. Try that house again in a moment.";

    static readonly (int X, int Z)[] CafeTiles =
        [(30, 0), (35, 0), (30, 5), (35, 5), (30, 10), (35, 10), (30, 15), (35, 15), (0, 20), (5, 20)];

    [TestMethod]
    public void APlanSentInOneBurstBuildsEveryHouseBehindItsNewHeadquarters()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        Item grid = rig.GiveItem(rig.Buyer, GridItem, GridTemplate);
        List<Item> cafes = CafeTiles.Select(_ => rig.GiveItem(rig.Buyer, CafeItem, CafeTemplate)).ToList();
        rig.OpenWindow(rig.Buyer);

        // One burst, as the planner sends it: more houses than the per-request limit the other city requests have.
        rig.OnTick(() =>
        {
            rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0));
            rig.Cities.Build(rig.Buyer, rig.BuildMessage(grid, GridTemplate, 10, 20));
            for (int i = 0; i < cafes.Count; i++)
                rig.Cities.Build(rig.Buyer, rig.BuildMessage(cafes[i], CafeTemplate, CafeTiles[i].X, CafeTiles[i].Z));
        });
        rig.Settle();

        CityPlotState plot = rig.Store.Load(Playfield, 0);
        Assert.AreEqual(2 + cafes.Count, plot.Houses.Count, "the headquarters, the grid and every cafe");
        Assert.IsTrue(plot.Houses.All(h => h.Standing), "nothing is left pending");
        foreach (Item item in cafes.Append(hq).Append(grid))
        {
            Assert.AreEqual(1, rig.Persistence.Retired(item.InstanceId), "each house item is retired once");
            Assert.IsFalse(rig.Buyer.Inventory.Inventory.Content.Values.Contains(item), "and is gone from memory");
        }

        List<string> texts = PlainTexts(rig.Buyer);
        Assert.IsFalse(texts.Contains(Plain(HeadquartersFirstText)), "no house behind the new headquarters is refused for want of one");
        Assert.IsFalse(texts.Contains(Plain(BusyText)));
        Assert.AreEqual(0, rig.Cities.RequestsInFlight(rig.Buyer));
        Assert.AreEqual(0, rig.Cities.AcceptedBuilds);
        Assert.AreEqual(0, rig.Cities.TickStepsWaiting);
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    [TestMethod]
    public void EveryHouseOfAPlanTheStoreRefusesIsAnsweredAndKeepsItsItem()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        List<Item> cafes = CafeTiles.Take(3).Select(_ => rig.GiveItem(rig.Buyer, CafeItem, CafeTemplate)).ToList();
        rig.OpenWindow(rig.Buyer);
        rig.Store.RefuseHouses = true;
        rig.OnTick(() =>
        {
            rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0));
            for (int i = 0; i < cafes.Count; i++)
                rig.Cities.Build(rig.Buyer, rig.BuildMessage(cafes[i], CafeTemplate, CafeTiles[i].X, CafeTiles[i].Z));
        });
        rig.Settle();

        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).Houses.Count);
        Assert.AreEqual(1 + cafes.Count, PlainTexts(rig.Buyer).Count(t => t == Plain(CannotBuildThereText)),
            "every request of the plan reached the store and is answered");
        foreach (Item item in cafes.Append(hq))
        {
            Assert.IsTrue(rig.Buyer.Inventory.Inventory.Content.Values.Contains(item), "a refused house keeps its item");
            Assert.AreEqual(0, rig.Persistence.Retired(item.InstanceId));
        }

        Assert.AreEqual(0, rig.Cities.AcceptedBuilds, "no refused request is left counted on the tick");
        Assert.AreEqual(0, rig.Cities.RequestsInFlight(rig.Buyer));

        // The refused headquarters left nothing behind that would refuse the next one.
        rig.Store.RefuseHouses = false;
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.AreEqual(1, rig.Store.Load(Playfield, 0).StandingHouses.Count());
        Assert.AreEqual(1, rig.Persistence.Retired(hq.InstanceId));
    }

    [TestMethod]
    public void TwoHeadquartersInOneBurstBuildOneAndTheOtherKeepsItsItem()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item first = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        Item second = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() =>
        {
            rig.Cities.Build(rig.Buyer, rig.BuildMessage(first, HeadquartersTemplate, 10, 0));
            rig.Cities.Build(rig.Buyer, rig.BuildMessage(second, HeadquartersTemplate, 10, 20));
        });
        rig.Settle();

        CityPlotState plot = rig.Store.Load(Playfield, 0);
        Assert.AreEqual(1, plot.Houses.Count, "one headquarters per district");
        Assert.AreEqual(1, rig.Store.Reservations, "the second is refused on the tick, beside the first");
        Assert.AreEqual(1, rig.Persistence.Retired(first.InstanceId));
        Assert.AreEqual(0, rig.Persistence.Retired(second.InstanceId));
        Assert.IsTrue(rig.Buyer.Inventory.Inventory.Content.Values.Contains(second));
        Assert.AreEqual(0, rig.Cities.AcceptedBuilds);
    }

    [TestMethod]
    public void ABuildTurnedAwayByTheRequestLimitIsAnsweredAndKeepsItsItem()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        StrongBox<int> inFlight = ((ConditionalWeakTable<Player, StrongBox<int>>)Get(rig.Cities, "_inFlight"))
            .GetValue(rig.Buyer, _ => new StrongBox<int>());
        inFlight.Value = 1000;
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        inFlight.Value = 0;

        Assert.AreEqual(1, PlainTexts(rig.Buyer).Count(t => t == Plain(BusyText)), "the player is told, not ignored");
        Assert.AreEqual(0, rig.Store.Reservations);
        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).Houses.Count);
        Assert.IsTrue(rig.Buyer.Inventory.Inventory.Content.Values.Contains(hq));
        Assert.AreEqual(0, rig.Persistence.Retired(hq.InstanceId));
        Assert.AreEqual(0, rig.Cities.AcceptedBuilds, "a request turned away is not counted for the next one");
    }

    static string Plain(string text) => ClientFeedback.FormatText(ClientFeedback.PlainText, text);

    static List<string> PlainTexts(Player player)
        => ((Session)player.Session!).Sent.OfType<FormatFeedbackMessage>().Select(m => m.Message).ToList();
}
