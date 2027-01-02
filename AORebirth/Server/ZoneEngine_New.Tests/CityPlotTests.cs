namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol;
using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Chat;
using ZoneEngine_New.Core.Cities;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Organizations;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Trade;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Org cities on the player's path: the city controller's window, buying a district, building and demolishing houses,
/// and the advantages a district gives. The purchase and build run through <see cref="CityService"/> exactly as the
/// engine runs them (the tick, the district's queue, the player's write-behind lane), against an in-memory store with the
/// MySQL store's rules, and fail if credits or a house item could be spent twice, lost, or taken for a refused request.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed partial class CityPlotTests
{
    const int Playfield = 585;
    const int OrganizationId = 4242;
    const int BuyerId = 61001;
    const int MemberId = 61002;
    const int HeadquartersTemplate = 6946817;
    const int GridTemplate = 6946818;
    const int HeadquartersItem = 254195;
    const int GridItem = 254135;
    const int CafeTemplate = 6946828;
    const int CafeItem = 254183;
    const int CloakTemplate = 6946840;
    const long Price = 50_000_000;

    // ------------------------------------------------------------------------------------------------ footprints, rules

    [TestMethod]
    public void RotationSwapsTheSidesAndKeepsEveryCoveredTile()
    {
        HouseFootprint footprint = HouseFootprint.FromBits(3, 2, [0b0001_0111]); // row 0: x 0,1,2; row 1: x 1
        foreach (int degrees in new[] { 0, 90, 180, 270 })
        {
            HouseFootprint turned = footprint.Rotated(degrees);
            bool swap = degrees is 90 or 270;
            Assert.AreEqual(swap ? 2 : 3, turned.TilesX, "width at " + degrees);
            Assert.AreEqual(swap ? 3 : 2, turned.TilesZ, "depth at " + degrees);
            Assert.AreEqual(footprint.OccupiedCount, turned.OccupiedCount, "covered tiles at " + degrees);
        }

        Assert.IsFalse(HouseFootprint.IsValidRotation(45));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => footprint.Rotated(45));
    }

    [TestMethod]
    public void HousesOverlapOnlyWhereBothCoverATile()
    {
        HouseFootprint l = HouseFootprint.FromBits(2, 2, [0b0111]); // (1,1) open
        HouseFootprint dot = HouseFootprint.Solid(1, 1);
        Assert.IsTrue(CityPlacement.Intersects(l, 0, 0, dot, 0, 0));
        Assert.IsFalse(CityPlacement.Intersects(l, 0, 0, dot, 1, 1), "the open tile of the L takes another house");
        Assert.IsFalse(CityPlacement.Intersects(l, 0, 0, dot, 2, 0));
    }

    [TestMethod]
    public void PlacementFollowsTheClientsRules()
    {
        CityControllerDefinition controller = Controller(out _);
        HouseTemplateDefinition hq = Template(HeadquartersTemplate, HouseType.Headquarters, 4, 4);
        HouseTemplateDefinition grid = Template(GridTemplate, HouseType.Grid, 2, 2);
        HouseTemplateDefinition market = Template(6946900, HouseType.Market, 2, 2);
        var templates = new Dictionary<int, HouseTemplateDefinition> { [hq.Id] = hq, [grid.Id] = grid, [market.Id] = market };
        HouseTemplateDefinition? Of(int id) => templates.TryGetValue(id, out HouseTemplateDefinition? t) ? t : null;
        var none = new List<CityHouse>();

        Assert.AreEqual(BuildRefusal.NeedsHeadquarters, CityPlacement.Check(controller, grid, 0, 0, 0, none, Of, 40, false));
        Assert.AreEqual(BuildRefusal.None, CityPlacement.Check(controller, hq, 0, 0, 0, none, Of, 40, false));
        Assert.AreEqual(BuildRefusal.BadRotation, CityPlacement.Check(controller, hq, 0, 0, 45, none, Of, 40, false));
        Assert.AreEqual(BuildRefusal.MarketNotAllowed, CityPlacement.Check(controller, market, 0, 0, 0, [House(1, hq.Id, 0, 0)], Of, 40, false));
        // The district is tiles 0..39 x 0..39; tile (5, 5) of zone 0 is kept clear.
        Assert.AreEqual(BuildRefusal.OutsideDistrict, CityPlacement.Check(controller, hq, 38, 0, 0, none, Of, 40, false));
        Assert.AreEqual(BuildRefusal.OutsideDistrict, CityPlacement.Check(controller, hq, 0, 38, 0, none, Of, 40, false));
        Assert.AreEqual(BuildRefusal.OutsideDistrict, CityPlacement.Check(controller, hq, -1, 0, 0, none, Of, 40, false));
        Assert.AreEqual(BuildRefusal.NotBuildable, CityPlacement.Check(controller, hq, 3, 3, 0, none, Of, 40, false));
        Assert.AreEqual(BuildRefusal.None, CityPlacement.Check(controller, hq, 9, 2, 0, none, Of, 40, false), "a house may span two zones");

        List<CityHouse> withHq = [House(1, hq.Id, 0, 0)];
        Assert.AreEqual(BuildRefusal.OneOfTypeOnly, CityPlacement.Check(controller, hq, 10, 0, 0, withHq, Of, 40, false));
        Assert.AreEqual(BuildRefusal.Overlaps, CityPlacement.Check(controller, grid, 3, 3, 0, withHq, Of, 40, false));
        Assert.AreEqual(BuildRefusal.None, CityPlacement.Check(controller, grid, 4, 0, 0, withHq, Of, 40, false));
        Assert.AreEqual(BuildRefusal.TooManyHouses, CityPlacement.Check(controller, grid, 4, 0, 0, withHq, Of, 1, false));
        // A headquarters being demolished no longer carries the district.
        List<CityHouse> demolishing = [House(1, hq.Id, 0, 0) with { DemolishAtUtc = DateTime.UtcNow }];
        Assert.AreEqual(BuildRefusal.OneOfTypeOnly, CityPlacement.Check(controller, hq, 10, 0, 0, demolishing, Of, 40, false));
        Assert.AreEqual(BuildRefusal.NeedsHeadquarters, CityPlacement.Check(controller, grid, 4, 0, 0, demolishing, Of, 40, false));
    }

    [TestMethod]
    public void AdvantageHashesReadAsTheirFourCharacters()
    {
        Assert.AreEqual("GIHO", CityService.HashText(1195984975));
        Assert.AreEqual("SIPB", CityService.HashText(1397313602));
        Assert.IsNull(CityService.HashText(0));
    }

    [TestMethod]
    public void TheExportedCityDataLoadsWithTheClientsIdentities()
    {
        string root = GameDataPaths.ResolveRuntimeRoot();
        var catalog = new CityCatalog(root);
        if (!catalog.Enabled || !catalog.TryGetPlayfield(Playfield, out CityPlayfieldDefinition aegean))
        {
            Assert.IsTrue(catalog.LoadProblems.Count == 0 || catalog.Rules.DisabledReason != "not loaded",
                "The city data failed to load: " + string.Join("; ", catalog.LoadProblems));
            Assert.Inconclusive("The runtime GameData at " + root + " has no city data (" + catalog.Rules.DisabledReason + ").");
            return;
        }

        Assert.AreEqual(0, catalog.LoadProblems.Count, string.Join("; ", catalog.LoadProblems));
        Assert.AreEqual(10, aegean.Controllers.Count);
        foreach (CityControllerDefinition controller in aegean.Controllers)
        {
            Assert.AreEqual(0xC000 | controller.Index, controller.CityInstance);
            Assert.AreEqual(unchecked((int)(0xC0000000u | ((uint)controller.Index << 16) | Playfield)), controller.DynelInstance);
            Assert.IsTrue(controller.BuildableTiles > 0 && controller.PurchaseCost > 0, "controller " + controller.Index);
        }

        Assert.IsTrue(catalog.TryGetTemplate(HeadquartersTemplate, out HouseTemplateDefinition largeHq));
        Assert.AreEqual(HouseType.Headquarters, largeHq.Type);
        Assert.AreEqual(20, largeHq.Footprint.TilesX);
        Assert.IsTrue(catalog.TryGetTemplate(GridTemplate, out HouseTemplateDefinition grid));
        Assert.AreEqual(HouseType.Grid, grid.Type);
    }

    // ------------------------------------------------------------------------------------------------ advantages

    [TestMethod]
    public void CityAdvantagesAreOneBonusLayerThatNeverStacks()
    {
        var items = new Items();
        var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = BuyerId }, new Logger(), items);
        player.Inventory.Apply(new CharacterHydrationResult(), BuyerId, items);
        player.Stats.Set(CharacterStat.Level, 200);
        player.Stats.Set(CharacterStat.ComputerLiteracy, 100);
        player.Rebase();
        int before = player.Stats.Get(CharacterStat.ComputerLiteracy);

        ItemTemplate advantage = ScalingModify(254387, CharacterStat.ComputerLiteracy, 54);
        player.SetCityAdvantages([advantage]);
        Assert.AreEqual(before + 54, player.Stats.Get(CharacterStat.ComputerLiteracy));
        player.Rebase();
        player.SetCityAdvantages([advantage]);
        player.Rebase();
        Assert.AreEqual(before + 54, player.Stats.Get(CharacterStat.ComputerLiteracy), "a rebase or the same set again adds nothing");
        player.SetCityAdvantages([]);
        Assert.AreEqual(before, player.Stats.Get(CharacterStat.ComputerLiteracy), "losing the district takes the advantage away");
    }

    // ------------------------------------------------------------------------------------------------ purchase

    [TestMethod]
    public void BuyingTakesThePriceOnceFromTheOrganizationBankAndGivesItTheDistrict()
    {
        using var rig = new Rig();
        rig.OpenWindow(rig.Buyer);
        AOTransportSignalMessage open = rig.Signals(rig.Buyer, CitySignal.OpenGuiSession).Last();
        Assert.AreEqual(CityService.BuyWindow, open.Int1);
        Assert.AreEqual(CityService.LeaseFull, open.Int2, "the organization's leader, with the price in the bank, may buy");
        Assert.AreEqual(ClientCityId(0xC000), open.City, "the CityID the client builds for controller 0");

        long cash = rig.Cash(rig.Buyer);
        long bank = rig.Store.Bank;
        // Two clicks in one tick: the second finds the district already bought.
        rig.OnTick(() =>
        {
            rig.Cities.Buy(rig.Buyer, 0xC000);
            rig.Cities.Buy(rig.Buyer, 0xC000);
        });
        rig.Settle();

        Assert.AreEqual(bank - Price, rig.Store.Bank, "the price is taken from the bank once");
        Assert.AreEqual(cash, rig.Cash(rig.Buyer), "the leader's own credits are untouched");
        Assert.AreEqual(cash, rig.StoredCash(rig.Buyer));
        Assert.AreEqual(bank - Price, rig.CachedBank(), "the organization shows its new balance at once");
        CityPlotState plot = rig.Store.Load(Playfield, 0);
        Assert.AreEqual(OrganizationId, plot.OrganizationId);
        Assert.IsFalse(plot.ClaimPending);
        Assert.IsNotNull(plot.NextBillAtUtc);
        Assert.IsTrue(rig.Store.Claims is 1 or 2, "the second click is refused by the store or never sent");
        Assert.AreEqual(0, rig.Cities.RequestsInFlight(rig.Buyer));
        // The window reopens as the district's terminal.
        AOTransportSignalMessage terminal = rig.Signals(rig.Buyer, CitySignal.OpenGuiSession).Last();
        Assert.AreEqual(CityService.TerminalWindow, terminal.Int1);
        Assert.AreEqual(CityService.LeaseFull, terminal.Int2);
        Assert.AreEqual(CityService.BuildAllowed, terminal.Int3);
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    /// <summary>
    /// The CityID_t the client registers its city under (Gamecode LoadPlayfieldCityData 101224a0) and compares a window
    /// signal against (city.dll 1000a59f): the controller (0xC419, instance), the playfield proxy's +0xc (PlayfieldAnarchyF
    /// SG, 0 on an ordinary playfield) and the playfield's model id (the proxy's identity, PlayfieldAnarchyF PlayfieldId1).
    /// </summary>
    static CityId ClientCityId(int cityInstance)
        => new(new Identity((IdentityType)CityService.CityIdentityType, cityInstance), 0,
            new Identity(IdentityType.PlayfieldProxy, Playfield));

    [TestMethod]
    public void TheWindowSignalsNameTheCityAsTheClientRegistersIt()
    {
        // Live defect: the playfield identity and the int were swapped, so the client dropped the window and nothing opened.
        using var rig = new Rig();
        rig.OpenWindow(rig.Member);
        Assert.AreEqual(ClientCityId(0xC000), rig.Signals(rig.Member, CitySignal.OpenGuiSession).Last().City);
        rig.OnTick(() => rig.Cities.CloseWindow(rig.Member, 0xC000));
        Assert.AreEqual(ClientCityId(0xC000), rig.Signals(rig.Member, CitySignal.CloseGuiSession).Last().City);
    }

    [TestMethod]
    public void TheServersPricesReachTheClientBeforeTheWindowOpens()
    {
        // Team request 29: the Lost Eden client shows only the prices the server sends (signal 1000) and keeps Purchase
        // disabled until they arrive, so a window without them could never be bought from.
        using var rig = new Rig();
        rig.OpenWindow(rig.Buyer);
        List<AOTransportSignalMessage> signals = ((Session)rig.Buyer.Session!).Sent.OfType<AOTransportSignalMessage>().ToList();
        int prices = signals.FindIndex(s => (int)s.Signal == CityService.AreaPricesSignal);
        int open = signals.FindIndex(s => s.Signal == CitySignal.OpenGuiSession);
        Assert.IsTrue(prices >= 0, "the prices are sent");
        Assert.IsTrue(prices < open, "before the window opens");

        // The bytes the client reads: the signal id, the CityId of signal 5, the purchase cost, the area upkeep.
        var writer = new PacketWriter();
        signals[prices].Write(writer);
        byte[] bytes = writer.ToArray();
        var reader = new SpanReader(bytes);
        reader.ReadInt32();
        reader.ReadIdentity();
        reader.ReadByte();
        Assert.AreEqual(CityService.AreaPricesSignal, reader.ReadInt32());
        Assert.AreEqual(ClientCityId(0xC000), CityId.Read(ref reader));
        Assert.AreEqual((int)Price, reader.ReadInt32(), "the purchase cost the server charges");
        Assert.AreEqual(1_000_000, reader.ReadInt32(), "the district's area upkeep");
        Assert.AreEqual(0, reader.Remaining);

        // And a purchase is charged that same price.
        long bank = rig.Store.Bank;
        rig.OnTick(() => rig.Cities.Buy(rig.Buyer, 0xC000));
        rig.Settle();
        Assert.AreEqual(bank - Price, rig.Store.Bank);
    }

    [TestMethod]
    public void AMemberWhoIsNotTheLeaderCannotBuyAndKeepsTheirCredits()
    {
        using var rig = new Rig();
        rig.OpenWindow(rig.Member);
        AOTransportSignalMessage open = rig.Signals(rig.Member, CitySignal.OpenGuiSession).Last();
        Assert.AreEqual(CityService.BuyWindow, open.Int1);
        Assert.AreEqual(CityService.LeaseLimited, open.Int2, "the purchase is greyed out for a member who is not the leader");

        long bank = rig.Store.Bank;
        // A crafted request past the greyed-out button: refused on the tick, nothing reaches the store.
        rig.OnTick(() => rig.Cities.Buy(rig.Member, 0xC000));
        rig.Settle();
        Assert.AreEqual(bank, rig.Store.Bank);
        Assert.AreEqual(0, rig.Store.Claims);
        Assert.IsFalse(rig.Store.Load(Playfield, 0).IsOwned);
    }

    [TestMethod]
    public void ALeaderWhoLosesLeadershipBeforeTheClaimIsRefusedByTheStore()
    {
        using var rig = new Rig();
        rig.OpenWindow(rig.Buyer);
        long bank = rig.Store.Bank;
        // The tick still thinks the buyer leads; the store, which holds the organization's lock, knows it does not.
        rig.Store.Leader = MemberId;
        rig.OnTick(() => rig.Cities.Buy(rig.Buyer, 0xC000));
        rig.Settle();
        Assert.AreEqual(1, rig.Store.Claims);
        Assert.AreEqual(bank, rig.Store.Bank, "nothing is taken for a purchase the store refuses");
        Assert.IsFalse(rig.Store.Load(Playfield, 0).IsOwned);
    }

    [TestMethod]
    public void ACraftedPurchaseWithoutTheWindowOpenDoesNothing()
    {
        using var rig = new Rig();
        long bank = rig.Store.Bank;
        rig.Inbound(rig.Buyer, () => rig.Handle(rig.Buyer, new ClientRequestBuyMessage { CityInstance = 0xC000 }));
        rig.Settle();
        Assert.AreEqual(bank, rig.Store.Bank);
        Assert.AreEqual(0, rig.Store.Claims);
        Assert.IsFalse(rig.Store.Load(Playfield, 0).IsOwned);
    }

    [TestMethod]
    public void APurchaseTheStoreRefusesTakesNothingFromTheBank()
    {
        using var rig = new Rig();
        rig.Store.SellToSomeoneElse(Playfield, 0, 9999);
        rig.OpenWindow(rig.Buyer);
        long bank = rig.Store.Bank;
        rig.OnTick(() => rig.Cities.Buy(rig.Buyer, 0xC000));
        rig.Settle();
        Assert.AreEqual(bank, rig.Store.Bank);
        Assert.AreEqual(9999, rig.Store.Load(Playfield, 0).OrganizationId);
    }

    [TestMethod]
    public void ABankShortOfThePriceGreysThePurchaseOutWhateverTheLeaderCarries()
    {
        using var rig = new Rig();
        rig.SetBank(Price - 1);
        rig.OpenWindow(rig.Buyer);
        Assert.AreEqual(CityService.LeaseLimited, rig.Signals(rig.Buyer, CitySignal.OpenGuiSession).Last().Int2,
            "the leader carries 900M, but the bank pays");
        // A crafted click past the greyed-out button: refused on the tick, nothing reaches the store.
        rig.OnTick(() => rig.Cities.Buy(rig.Buyer, 0xC000));
        rig.Settle();
        Assert.AreEqual(0, rig.Store.Claims);
        Assert.AreEqual(Price - 1, rig.Store.Bank);
        Assert.IsFalse(rig.Store.Load(Playfield, 0).IsOwned);
    }

    [TestMethod]
    public void ABankEmptiedBeforeThePurchaseCommitsBuysNothing()
    {
        // The tick's balance is a cache: a withdrawal elsewhere between the click and the transaction leaves the bank short.
        using var rig = new Rig();
        rig.OpenWindow(rig.Buyer);
        rig.Store.Bank = Price - 1;
        long cash = rig.Cash(rig.Buyer);
        rig.OnTick(() => rig.Cities.Buy(rig.Buyer, 0xC000));
        rig.Settle();
        Assert.AreEqual(1, rig.Store.Claims);
        Assert.AreEqual(Price - 1, rig.Store.Bank, "the bank never goes below zero");
        Assert.IsFalse(rig.Store.Load(Playfield, 0).IsOwned, "and the district stays on sale");
        Assert.AreEqual(cash, rig.Cash(rig.Buyer), "the leader is not charged instead");
        Assert.AreEqual(Price - 1, rig.CachedBank(), "the stale balance is reloaded");
        Assert.AreEqual(0, rig.Cities.RequestsInFlight(rig.Buyer));
    }

    [TestMethod]
    public void ManyClicksBuyTheDistrictOnceAndChargeTheBankOnce()
    {
        // Duplication check: every click the request limit lets through reaches the store; only the first one buys.
        using var rig = new Rig();
        rig.OpenWindow(rig.Buyer);
        long bank = rig.Store.Bank;
        rig.OnTick(() =>
        {
            for (int i = 0; i < 20; i++)
                rig.Cities.Buy(rig.Buyer, 0xC000);
        });
        rig.Settle();
        Assert.AreEqual(bank - Price, rig.Store.Bank);
        Assert.AreEqual(OrganizationId, rig.Store.Load(Playfield, 0).OrganizationId);
        Assert.AreEqual(0, rig.Cities.RequestsInFlight(rig.Buyer));
    }

    // ------------------------------------------------------------------------------------------------ build

    [TestMethod]
    public void BuildingTakesTheHouseItemOnceAndTheHouseStands()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);

        var build = new ClientRequestBuildMessage
        {
            CityInstance = 0xC000, Template = new Identity((IdentityType)CityService.HouseTemplateRecordType, HeadquartersTemplate),
            Tile = new CityTilePos(10, 0), Rotation = 0, Item = rig.SlotOf(rig.Buyer, hq)
        };
        // The same item twice, as a replayed or doubled request.
        rig.OnTick(() =>
        {
            rig.Cities.Build(rig.Buyer, build);
            rig.Cities.Build(rig.Buyer, build);
        });
        rig.Settle();

        CityPlotState plot = rig.Store.Load(Playfield, 0);
        Assert.AreEqual(1, plot.Houses.Count, "one house from one item");
        Assert.IsTrue(plot.Houses[0].Standing);
        Assert.IsFalse(rig.Buyer.Inventory.Inventory.Content.Values.Any(i => i.InstanceId == hq.InstanceId), "the item is gone from memory");
        Assert.AreEqual(1, rig.Persistence.Retired(hq.InstanceId), "and retired in storage once");
        Assert.IsTrue(rig.Signals(rig.Buyer, CitySignal.HouseAdded).Any(s => s.House.Template.Instance == HeadquartersTemplate),
            "the playfield is told the house stands");
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    /// <summary>
    /// Dying and respawning inside the city's own playfield reloads it on the client, which drops every house: they must
    /// be sent again after PlayfieldAnarchyF (live defect: the city was gone until the player zoned out and back).
    /// </summary>
    [TestMethod]
    public void RespawningInTheCitysPlayfieldSendsItsHousesAgain()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        rig.UseSpawnService();

        var session = (Session)rig.Member.Session!;
        rig.Member.StoreSavePoint();
        int before = session.Sent.Count;
        rig.OnTick(() =>
        {
            rig.Member.OnDeath();
            Set(rig.Member, "_diedAtUtc", DateTime.UtcNow.AddSeconds(-5));
            // Observers lose the dead copy first; the respawn itself runs on the next pass.
            rig.Member.RequestRespawn();
            rig.Member.RequestRespawn();
        });

        Assert.IsFalse(rig.Member.IsDead);
        List<MessageBody> sent = session.Sent.Skip(before).ToList();
        int reload = sent.FindIndex(m => m is PlayfieldAnarchyFMessage);
        int houses = sent.FindIndex(m => m is PlayfieldAllCitiesMessage);
        Assert.IsTrue(reload >= 0, "the respawn reloads the playfield on the client: " + rig.Log.Problems);
        Assert.IsTrue(houses > reload, "the houses follow the reload that clears them");
        Assert.AreEqual(HeadquartersTemplate, ((PlayfieldAllCitiesMessage)sent[houses]).Houses.Single().Template.Instance);
        Assert.IsTrue(sent.FindIndex(m => m is PlayfieldAllTowersMessage) > reload, "and so do the playfield's towers");
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    /// <summary>
    /// Live defect (Andromeda, the Punishment Sphere 302138: Set Health 0 on whoever comes within 4 m): a runner it killed
    /// slid on out of it, and the respawn's jump back to a save point in the same playfield counted as walking through it
    /// again, so the player died a second time the moment they came back.
    /// </summary>
    [TestMethod]
    public void RespawningPastTheThingThatKilledYouDoesNotSetItOffAgain()
    {
        using var rig = new Rig(geometry: new PlayfieldGeometryData());
        rig.UseSpawnService();
        rig.Member.StoreSavePoint();
        var savePoint = new Vector3(rig.Member.Position.x, rig.Member.Position.y, rig.Member.Position.z);

        var sphere = new ItemTemplate { Id = 302138, Quality = 1 };
        sphere.Stats[CharacterStat.VicinityRange] = 4;
        sphere.SpellList[AORebirth.Enums.EventType.OnTargetInVicinity] =
        [
            new ItemSpell
            {
                FunctionType = (int)FunctionType.Set, Target = (int)ItemTarget.Wearer, TickCount = 1,
                Arguments = [(int)CharacterStat.Health, 0]
            }
        ];
        Assert.IsTrue(rig.World!.RegisterVicinityDynel(new Identity(IdentityType.Terminal, 5000000), sphere,
            savePoint.xf + 30, savePoint.yf, savePoint.zf));

        void StandAt(double metresFromSavePoint) => rig.OnTick(() =>
        {
            rig.Member.Position = new Vector3(savePoint.x + metresFromSavePoint, savePoint.y, savePoint.z);
            rig.World.TickSoftTriggers(rig.Field, 0.03);
        });

        StandAt(0);
        StandAt(25);
        Assert.IsFalse(rig.Member.IsDead, "still outside the sphere");
        StandAt(27);
        Assert.IsTrue(rig.Member.IsDead, "the sphere kills whoever runs into it: " + rig.Log.Problems);
        StandAt(36); // the body slides out of the far side before it stops

        rig.OnTick(() =>
        {
            Set(rig.Member, "_diedAtUtc", DateTime.UtcNow.AddSeconds(-5));
            // Observers lose the dead copy first; the respawn itself runs on the next pass.
            rig.Member.RequestRespawn();
            rig.Member.RequestRespawn();
        });
        Assert.IsFalse(rig.Member.IsDead);
        Assert.AreEqual(savePoint.x, rig.Member.Position.x, 0.01, "back at the save point");

        rig.OnTick(() => rig.World.TickSoftTriggers(rig.Field, 0.03));
        Assert.IsFalse(rig.Member.IsDead, "the respawn is not a walk through the sphere");

        // It is no protection: running into the sphere again kills again.
        Thread.Sleep(700);
        StandAt(0);
        Assert.IsFalse(rig.Member.IsDead);
        StandAt(27);
        Assert.IsTrue(rig.Member.IsDead, "the sphere still kills the next time");
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    [TestMethod]
    public void OneItemSentForTwoTilesBuildsOneHouse()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        Item cafe = rig.GiveItem(rig.Buyer, CafeItem, CafeTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        // Both requests pass the tick and both reserve their tiles; only the first finds the item to take.
        rig.OnTick(() =>
        {
            rig.Cities.Build(rig.Buyer, rig.BuildMessage(cafe, CafeTemplate, 30, 0));
            rig.Cities.Build(rig.Buyer, rig.BuildMessage(cafe, CafeTemplate, 30, 10));
        });
        rig.Settle();
        CityPlotState plot = rig.Store.Load(Playfield, 0);
        Assert.AreEqual(2, plot.Houses.Count, "the headquarters and one cafe");
        Assert.IsTrue(plot.Houses.All(h => h.Standing), "the second reservation is given up, not left pending");
        Assert.AreEqual(1, rig.Persistence.Retired(cafe.InstanceId));
        Assert.AreEqual(3, rig.Store.Reservations, "the headquarters and both cafe requests reserved tiles");
    }

    [TestMethod]
    public void AStackOfHouseItemsBuildsNothing()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        hq.StackCount = 2;
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).Houses.Count);
        Assert.AreEqual(2, hq.StackCount);
        Assert.AreEqual(0, rig.Persistence.Retired(hq.InstanceId));
    }

    [TestMethod]
    public void AHouseTheStoreRefusesKeepsItsItem()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.Store.RefuseHouses = true;
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.IsTrue(rig.Buyer.Inventory.Inventory.Content.Values.Contains(hq));
        Assert.AreEqual(0, rig.Persistence.Retired(hq.InstanceId));
        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).Houses.Count);
    }

    [TestMethod]
    public void AnItemMovedBeforeItIsTakenGivesTheReservationUp()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Cities.WhenIdle().Wait();
        // Reserved; before the builder's tick takes it, the item leaves that slot.
        rig.OnTick(() => hq.Locked = true);
        rig.Settle();
        Assert.IsTrue(rig.Buyer.Inventory.Inventory.Content.Values.Contains(hq), "the item is kept");
        Assert.AreEqual(0, rig.Persistence.Retired(hq.InstanceId));
        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).Houses.Count, "the pending house is given up");
    }

    /// <summary>
    /// EXPLOIT: a plan's houses are reserved beside its new headquarters. With the headquarters' item gone at its turn the
    /// others were built all the same, a district of houses (and their advantages) without a headquarters.
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void HousesPlannedWithAHeadquartersStandOnlyWithIt(bool headquartersItemStays)
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        Item cafe = rig.GiveItem(rig.Buyer, CafeItem, CafeTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() =>
        {
            rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0));
            rig.Cities.Build(rig.Buyer, rig.BuildMessage(cafe, CafeTemplate, 30, 0));
        });
        rig.Cities.WhenIdle().Wait();
        Assert.AreEqual(2, rig.Store.Reservations, "fixture: both are reserved before either item is taken");
        if (!headquartersItemStays)
            rig.OnTick(() => hq.Locked = true);
        rig.Settle();

        int built = headquartersItemStays ? 1 : 0;
        CityPlotState plot = rig.Store.Load(Playfield, 0);
        Assert.AreEqual(2 * built, plot.Houses.Count);
        Assert.IsTrue(plot.Houses.All(h => h.Standing));
        Assert.AreEqual(built, rig.Persistence.Retired(hq.InstanceId));
        Assert.AreEqual(built, rig.Persistence.Retired(cafe.InstanceId));
        Assert.AreEqual(!headquartersItemStays, rig.Buyer.Inventory.Inventory.Content.Values.Contains(cafe), "a house not built keeps its item");
        Assert.AreEqual(0, rig.Cities.RequestsInFlight(rig.Buyer));
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    [TestMethod]
    public void AMemberBelowTheManagingRanksCannotBuild()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Member, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Member);
        AOTransportSignalMessage terminal = rig.Signals(rig.Member, CitySignal.OpenGuiSession).Last();
        Assert.AreEqual(CityService.BuildDenied, terminal.Int3, "the window's build controls are off");
        rig.OnTick(() => rig.Cities.Build(rig.Member, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.IsTrue(rig.Member.Inventory.Inventory.Content.Values.Contains(hq));
        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).Houses.Count);
    }

    [TestMethod]
    public void OnlyOneMemberHoldsTheFullTerminal()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        rig.OpenWindow(rig.Buyer);
        rig.OpenWindow(rig.Member);
        Assert.AreEqual(CityService.LeaseReadOnly, rig.Signals(rig.Member, CitySignal.OpenGuiSession).Last().Int2);
        rig.OnTick(() => rig.Cities.CloseWindow(rig.Buyer, 0xC000));
        Assert.IsTrue(rig.Signals(rig.Buyer, CitySignal.CloseGuiSession).Any(), "the client closes only on signal 7");
        rig.OpenWindow(rig.Member);
        Assert.AreEqual(CityService.LeaseFull, rig.Signals(rig.Member, CitySignal.OpenGuiSession).Last().Int2);
    }

    [TestMethod]
    public void DemolishingTheHeadquartersTakesEveryHouseAndTheItemsDoNotComeBack()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        Item grid = rig.GiveItem(rig.Buyer, GridItem, GridTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(grid, GridTemplate, 30, 0)));
        rig.Settle();
        Assert.AreEqual(2, rig.Store.Load(Playfield, 0).StandingHouses.Count());

        rig.OnTick(() => rig.Cities.Demolish(rig.Buyer, 0xC000, new CityTilePos(10, 0)));
        rig.Settle();
        CityPlotState demolishing = rig.Store.Load(Playfield, 0);
        Assert.IsTrue(demolishing.Houses.All(h => h.DemolishAtUtc != null), "every house goes with the headquarters");
        Assert.AreEqual(2, rig.Signals(rig.Buyer, CitySignal.HouseDemolishStarted).Count());

        rig.Store.Advance(TimeSpan.FromMinutes(3));
        rig.Cities.SweepDueNow();
        rig.Settle();
        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).Houses.Count);
        Assert.AreEqual(2, rig.Signals(rig.Buyer, CitySignal.HouseRemoved).Count());
        Assert.IsFalse(rig.Buyer.Inventory.Inventory.Content.Values.Any(i => i.InstanceId == hq.InstanceId || i.InstanceId == grid.InstanceId));
    }

    [TestMethod]
    public void UpkeepComesFromTheBankAndAnEmptyBankLosesTheCity()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        rig.Store.Bank = 10;
        rig.Store.Advance(TimeSpan.FromDays(31));
        rig.Cities.SweepDueNow();
        rig.Settle();
        Assert.IsFalse(rig.Store.Load(Playfield, 0).IsOwned, "unpaid upkeep demolishes the city");
        Assert.AreEqual(10, rig.Store.Bank, "nothing is taken from a bank that cannot pay");
    }

    // ------------------------------------------------------------------------------------------------ a player who leaves

    [TestMethod]
    public void ABuyerWhoLeavesRightAfterTheClickStillBuysOnceAndNothingIsLeftPending()
    {
        // The purchase needs nothing more from the buyer's tick once it is sent: leaving first neither strands a pending
        // claim (blocking the district) nor leaks the request (blocking the buyer), and the bank pays exactly once.
        using var rig = new Rig();
        long bank = rig.Store.Bank;
        long cash = rig.Cash(rig.Buyer);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() =>
        {
            rig.Cities.Buy(rig.Buyer, 0xC000);
            rig.Leave(rig.Buyer);
        });
        rig.Settle();
        CityPlotState plot = rig.Store.Load(Playfield, 0);
        Assert.AreEqual(OrganizationId, plot.OrganizationId);
        Assert.IsFalse(plot.ClaimPending);
        Assert.AreEqual(bank - Price, rig.Store.Bank);
        Assert.AreEqual(cash, rig.Cash(rig.Buyer));
        Assert.AreEqual(0, rig.Cities.RequestsInFlight(rig.Buyer));
        Assert.AreEqual(0, rig.Cities.TickStepsWaiting);
    }

    [TestMethod]
    public void ABuyerDroppedFromThePlayfieldMidPurchaseStillBuysOnce()
    {
        using var rig = new Rig();
        long bank = rig.Store.Bank;
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() =>
        {
            rig.Cities.Buy(rig.Buyer, 0xC000);
            // Logged out while the request waits: whatever the tick would have shown the buyer is dropped.
            rig.Detach(rig.Buyer);
        });
        rig.Settle();
        rig.Cities.SyncNow();
        rig.Settle();
        Assert.AreEqual(OrganizationId, rig.Store.Load(Playfield, 0).OrganizationId);
        Assert.AreEqual(bank - Price, rig.Store.Bank);
        Assert.AreEqual(0, rig.Cities.RequestsInFlight(rig.Buyer));
        Assert.AreEqual(0, rig.Cities.TickStepsWaiting);
    }

    [TestMethod]
    public void ABuilderWhoLeavesBeforeTheItemIsTakenKeepsItAndTheTilesAreFreed()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Cities.WhenIdle().Wait();
        Assert.AreEqual(1, rig.Store.Load(Playfield, 0).Houses.Count, "the tiles are reserved");
        rig.Leave(rig.Buyer);
        rig.Settle();
        Assert.IsTrue(rig.Buyer.Inventory.Inventory.Content.Values.Contains(hq), "the item is kept");
        Assert.AreEqual(0, rig.Persistence.Retired(hq.InstanceId));
        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).Houses.Count, "the reservation is given up");
        Assert.AreEqual(0, rig.Cities.RequestsInFlight(rig.Buyer));
    }

    // ------------------------------------------------------------------------------------------------ the right item

    [TestMethod]
    public void AnItemForAnotherHouseBuildsNothing()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        // A grid house item sent as the headquarters the client asked to place.
        Item grid = rig.GiveItem(rig.Buyer, GridItem, GridTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(grid, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.AreEqual(0, rig.Store.Reservations, "refused before any tile is reserved");
        Assert.IsTrue(rig.Buyer.Inventory.Inventory.Content.Values.Contains(grid));
        Assert.AreEqual(0, rig.Persistence.Retired(grid.InstanceId));
        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).Houses.Count);
    }

    [TestMethod]
    public void AnItemThatIsNoHouseBuildsNothing()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        // Like a Broken City Building: the building's look, no house template.
        Item broken = rig.GiveItem(rig.Buyer, 254153, template: 0);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(broken, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.AreEqual(0, rig.Store.Reservations);
        Assert.IsTrue(rig.Buyer.Inventory.Inventory.Content.Values.Contains(broken));
        Assert.AreEqual(0, rig.Persistence.Retired(broken.InstanceId));
    }

    [TestMethod]
    public void AnotherSidesHouseBuildsNothingAndAnAnySideHouseBuilds()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item omni = rig.GiveItem(rig.Buyer, 254197, HeadquartersTemplate, side: 2);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(omni, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.AreEqual(0, rig.Store.Reservations, "a neutral builder may not build an Omni house");
        Assert.IsTrue(rig.Buyer.Inventory.Inventory.Content.Values.Contains(omni));
        Assert.AreEqual(0, rig.Persistence.Retired(omni.InstanceId));

        Item any = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate, side: CityService.AnySide);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(any, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.AreEqual(1, rig.Store.Load(Playfield, 0).StandingHouses.Count(), "an any-side house builds");
        Assert.AreEqual(1, rig.Persistence.Retired(any.InstanceId));
        Assert.IsTrue(rig.Buyer.Inventory.Inventory.Content.Values.Contains(omni), "the refused item is still kept");
    }

    /// <summary>
    /// Team request #128: a building item without a Side stat (Park Bench 254887, Party Tent 297192, Jacuzzi 297193, the
    /// statues) read as Side 0 through GetStat, so only a Neutral player could build it; the client takes a sideless item as
    /// every side's. An item carrying Side 0 still belongs to Neutral alone.
    /// </summary>
    [TestMethod]
    public void ASidelessHouseBuildsForClanAndOmniWhileASidedOneStaysBound()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        rig.OpenWindow(rig.Buyer);

        rig.Buyer.Stats.Set(CharacterStat.Side, 1, StatDetail.Base);
        Item bench = rig.GiveItem(rig.Buyer, 254887, HeadquartersTemplate, side: null);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(bench, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.AreEqual(1, rig.Store.Load(Playfield, 0).StandingHouses.Count(), "a Clan player builds a sideless item");
        Assert.AreEqual(1, rig.Persistence.Retired(bench.InstanceId));

        rig.Buyer.Stats.Set(CharacterStat.Side, 2, StatDetail.Base);
        Item tent = rig.GiveItem(rig.Buyer, 297192, CafeTemplate, side: null);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(tent, CafeTemplate, 30, 0)));
        rig.Settle();
        Assert.AreEqual(2, rig.Store.Load(Playfield, 0).StandingHouses.Count(), "an Omni-Tek player builds a sideless item");
        Assert.AreEqual(1, rig.Persistence.Retired(tent.InstanceId));

        Item neutral = rig.GiveItem(rig.Buyer, 254197, CafeTemplate, side: 0);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(neutral, CafeTemplate, 30, 10)));
        rig.Settle();
        Assert.AreEqual(2, rig.Store.Load(Playfield, 0).StandingHouses.Count(), "a Side 0 item is still Neutral's alone");
        Assert.IsTrue(rig.Buyer.Inventory.Inventory.Content.Values.Contains(neutral), "and the refused item is kept");
        Assert.AreEqual(0, rig.Persistence.Retired(neutral.InstanceId));

        Item any = rig.GiveItem(rig.Buyer, HeadquartersItem, CafeTemplate, side: CityService.AnySide);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(any, CafeTemplate, 30, 10)));
        rig.Settle();
        Assert.AreEqual(3, rig.Store.Load(Playfield, 0).StandingHouses.Count(), "an any-side item still builds for everyone");
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    // ------------------------------------------------------------------------------------------------ advantages

    /// <summary>
    /// LE-34: a Controller Recompiler Unit used on the controller took the whole stack and queued the charge at once,
    /// so a lane discarded before the retire ran kept both the units and the charge. One unit is used, and the charge
    /// is queued only once that use is stored.
    /// </summary>
    [TestMethod]
    public void RechargingAControllerUsesOneUnitAndChargesOnlyOnceTheUseIsStored()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item units = rig.RechargeUnits(rig.Buyer, count: 3, percent: 100);
        Identity slot = rig.SlotOf(rig.Buyer, units);

        Assert.IsTrue(rig.Recharge(rig.Buyer, slot), "the unit is used on the controller");
        Assert.AreEqual(2, units.StackCount, "one unit is used up, the rest stays");
        Assert.IsTrue(rig.Cities.WhenIdle().Wait(TimeSpan.FromSeconds(10)));
        Assert.AreEqual(0, rig.Store.Charges.Count, "the charge waits for the use to be stored");

        rig.Settle();

        CollectionAssert.AreEqual(new[] { 1f }, rig.Store.Charges, "one full charge once stored");
        Assert.IsFalse(rig.Buyer.IsPersistenceQuarantined);
    }

    [TestMethod]
    public void ARechargeWhoseUseCannotBeStoredChargesNothing()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item unit = rig.RechargeUnits(rig.Buyer, count: 1, percent: 100);
        Identity slot = rig.SlotOf(rig.Buyer, unit);
        rig.Persistence.Refuse = batch => batch.Locations.Any(location => location.InstanceId == unit.InstanceId);

        Assert.IsTrue(rig.Recharge(rig.Buyer, slot));
        Assert.ThrowsExactly<InvalidOperationException>(() => rig.HardFlush(rig.Buyer));

        Assert.IsTrue(rig.Buyer.IsPersistenceQuarantined, "the player reloads from storage, where the unit still is");
        Assert.IsTrue(rig.Cities.WhenIdle().Wait(TimeSpan.FromSeconds(10)));
        Assert.AreEqual(0, rig.Store.Charges.Count, "an unsaved use grants no charge");
    }

    [TestMethod]
    public void AMemberWhoLeavesTheOrganizationLosesItsCityAdvantages()
    {
        using var rig = new Rig();
        rig.Templates.Known[HeadquartersItem] = new ItemTemplate
        {
            Id = HeadquartersItem, Quality = 1, Stats = { [CharacterStat.AdvantageHash1] = 0x4749484F }
        };
        rig.Templates.Known[254387] = new ItemTemplate { Id = 254387, Quality = 300 };
        rig.Hashes["GIHO"] = new HashInstance("GIHO", [254387]);
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.AreEqual(1, rig.Member.CityAdvantages.Count, "every member has the headquarters' advantage");
        Assert.AreEqual(1, rig.Buyer.CityAdvantages.Count);

        rig.RemoveFromOrganization(rig.Member);
        rig.Settle();
        Assert.IsNull(rig.Member.Organization);
        Assert.AreEqual(0, rig.Member.CityAdvantages.Count, "the advantage leaves with the member");
        Assert.AreEqual(1, rig.Buyer.CityAdvantages.Count, "the others keep it");
    }

    [TestMethod]
    public void EveryMemberIsSentItsCityAdvantagesWhenTheyChangeAndOnEveryPlayfieldEntry()
    {
        using var rig = new Rig();
        rig.Templates.Known[HeadquartersItem] = new ItemTemplate
        {
            Id = HeadquartersItem, Quality = 1, Stats = { [CharacterStat.AdvantageHash1] = 0x4749484F }
        };
        rig.Templates.Known[254387] = new ItemTemplate { Id = 254387, Quality = 300 };
        rig.Hashes["GIHO"] = new HashInstance("GIHO", [254387]);
        rig.GiveDistrict();
        rig.Settle();
        int[] beforeBuild = [rig.AdvantageLists(rig.Buyer).Count, rig.AdvantageLists(rig.Member).Count];
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();

        Player[] members = [rig.Buyer, rig.Member];
        for (int i = 0; i < members.Length; i++)
        {
            Player player = members[i];
            List<CityAdvantagesMessage> lists = rig.AdvantageLists(player);
            Assert.AreEqual(beforeBuild[i] + 1, lists.Count, "the house going up sends each member its new list once");
            CityAdvantagesMessage pushed = lists[^1];
            Assert.AreEqual(CityService.AdvantagesPushed, pushed.Unknown, "a pushed list, applied without a chat dump");
            Assert.AreEqual(player.Identity, pushed.Identity, "addressed to the member's own character");
            Assert.AreEqual(1, pushed.Advantages.Length);
            Assert.AreEqual(254387, pushed.Advantages[0].LowId);
            Assert.AreEqual(300, pushed.Advantages[0].Ql);
            Assert.AreEqual(1, pushed.Advantages[0].Status, "the advantage is active");
        }

        int memberLists = rig.AdvantageLists(rig.Member).Count;
        rig.Reconcile(rig.Member);
        rig.Settle();
        Assert.AreEqual(memberLists, rig.AdvantageLists(rig.Member).Count, "an organization check that changes nothing sends nothing");

        // A zone change or a reconnect: the client starts without advantages and gets the same list again.
        rig.OnTick(() => rig.Cities.ClientEntered(rig.Member));
        List<CityAdvantagesMessage> afterEntry = rig.AdvantageLists(rig.Member);
        Assert.AreEqual(memberLists + 1, afterEntry.Count);
        Assert.AreEqual(CityService.AdvantagesPushed, afterEntry[^1].Unknown);
        Assert.AreEqual(254387, afterEntry[^1].Advantages.Single().LowId);
        Assert.AreEqual(1, rig.Member.CityAdvantages.Count, "the server's own layer is unchanged by the push");

        rig.OnTick(() => rig.Cities.SendAdvantages(rig.Member));
        CityAdvantagesMessage requested = rig.AdvantageLists(rig.Member).Last();
        Assert.AreEqual(CityService.AdvantagesRequested, requested.Unknown, "the list the player asked for is marked for chat");
        Assert.AreEqual(1, requested.Advantages.Length);

        int buyerLists = rig.AdvantageLists(rig.Buyer).Count;
        rig.RemoveFromOrganization(rig.Member);
        rig.Settle();
        CityAdvantagesMessage left = rig.AdvantageLists(rig.Member).Last();
        Assert.AreEqual(CityService.AdvantagesPushed, left.Unknown);
        Assert.AreEqual(0, left.Advantages.Length, "leaving the organization sends an empty list");
        Assert.AreEqual(0, rig.Member.CityAdvantages.Count);
        Assert.AreEqual(buyerLists, rig.AdvantageLists(rig.Buyer).Count, "the members who stay are not sent anything");
        Assert.AreEqual(string.Empty, rig.Log.Problems, "no advantage update failed on a member's tick");
    }

    [TestMethod]
    public void APlayerWhoseCityGivesNoAdvantagesIsSentNothingOnPlayfieldEntry()
    {
        using var rig = new Rig();
        rig.Templates.Known[HeadquartersItem] = new ItemTemplate
        {
            Id = HeadquartersItem, Quality = 1, Stats = { [CharacterStat.AdvantageHash1] = 0x4749484F }
        };
        rig.Templates.Known[254387] = new ItemTemplate { Id = 254387, Quality = 300 };
        rig.Hashes["GIHO"] = new HashInstance("GIHO", [254387]);

        // No district: login, zone changes and organization checks send no CityAdvantages at all.
        rig.OnTick(() => rig.Cities.ClientEntered(rig.Member));
        rig.Reconcile(rig.Member);
        rig.Settle();
        rig.OnTick(() => rig.Cities.ClientEntered(rig.Member));
        Assert.AreEqual(0, rig.AdvantageLists(rig.Member).Count, "a member without advantages is sent nothing on entry");

        // A district with no houses still gives nothing.
        rig.GiveDistrict();
        rig.Settle();
        rig.OnTick(() => rig.Cities.ClientEntered(rig.Member));
        Assert.AreEqual(0, rig.AdvantageLists(rig.Member).Count, "a district without advantage houses sends nothing on entry");

        // The headquarters goes up: the member gets its list once, and again on each entry since the client forgets it.
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.AreEqual(1, rig.AdvantageLists(rig.Member).Count);
        rig.OnTick(() => rig.Cities.ClientEntered(rig.Member));
        Assert.AreEqual(2, rig.AdvantageLists(rig.Member).Count, "a member with advantages gets them back after a playfield load");
        Assert.AreEqual(254387, rig.AdvantageLists(rig.Member)[^1].Advantages.Single().LowId);
        Assert.AreEqual(1, rig.Member.CityAdvantages.Count);

        // Leaving: one empty list clears the client; the next entry sends nothing.
        rig.RemoveFromOrganization(rig.Member);
        rig.Settle();
        Assert.AreEqual(3, rig.AdvantageLists(rig.Member).Count);
        Assert.AreEqual(0, rig.AdvantageLists(rig.Member)[^1].Advantages.Length, "leaving clears the client's list");
        rig.OnTick(() => rig.Cities.ClientEntered(rig.Member));
        Assert.AreEqual(3, rig.AdvantageLists(rig.Member).Count, "an ex-member is sent nothing on entry");
        Assert.AreEqual(0, rig.Member.CityAdvantages.Count);

        // Asking still always answers, even with nothing to list.
        rig.OnTick(() => rig.Cities.SendAdvantages(rig.Member));
        Assert.AreEqual(CityService.AdvantagesRequested, rig.AdvantageLists(rig.Member)[^1].Unknown);
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    // ------------------------------------------------------------------------------------------------ house collision

    const float GroundY = 100f;

    /// <summary>
    /// Leaving a planted headquarters puts the character 2.5 m in front of its door, up its stairs. The server's body of
    /// that character must stand there too: with no house in the collision it fell to the ground below, and the height
    /// check then pulled the client down to it (live defect: zoning out of a city HQ landed on the ground).
    /// </summary>
    [TestMethod]
    public void LeavingAPlantedHeadquartersLandsOnItsStairsAndStaysThere()
    {
        (HouseTemplateDefinition hq, HouseDoorDefinition door) = RealHeadquarters();
        using var rig = new Rig(hq, FlatGround());
        rig.GiveDistrict();
        Item item = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(item, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.AreEqual(1, rig.World!.SurfaceData!.OverlayCount, "the standing headquarters is in the playfield's collision");

        // The exit's landing as CityService records it for the door (rotation 0: house corner + door, 2.5 m along its facing).
        Vector3 landing = HeadquartersExitLanding(door, tileX: 10, tileZ: 0);
        Assert.IsTrue(landing.y > GroundY + 5, "the door is up the stairs, well above the ground");

        Player player = rig.Member;
        rig.OnTick(() =>
        {
            // Arrival: feet settled onto the floor (SpawnService), the body placed there (the transfer's warp).
            Vector3 arrived = rig.Field.SnapFeetToFloor(landing);
            Assert.AreEqual(landing.y, arrived.y, 0.6, "the arrival lands on the stairs, not the ground");
            player.Position = arrived;
            player.Motor.Warp(arrived);
            for (int i = 0; i < 90; i++)
                player.Motor.Tick(1.0 / 30.0);
        });

        Assert.AreEqual(landing.y, player.Position.y, 0.6, "three seconds on, the server's body still stands at the door");
        Assert.IsTrue(rig.World.TrySnapToFloor(player.Position, out Vector3 floor) && Math.Abs(floor.y - landing.y) < 0.6,
            "a floor under the character, so the height check accepts its moves on the stairs");
        Assert.AreEqual(string.Empty, rig.Log.Problems, "nothing failed on the tick");
    }

    [TestMethod]
    public void ADemolishedHeadquartersLeavesNoFloorInTheAir()
    {
        (HouseTemplateDefinition hq, HouseDoorDefinition door) = RealHeadquarters();
        using var rig = new Rig(hq, FlatGround());
        rig.GiveDistrict();
        Item item = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(item, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Vector3 landing = HeadquartersExitLanding(door, tileX: 10, tileZ: 0);
        Assert.IsTrue(rig.World!.TrySnapToFloor(landing, out _));

        rig.OnTick(() => rig.Cities.Demolish(rig.Buyer, 0xC000, new CityTilePos(10, 0)));
        rig.Settle();
        rig.Store.Advance(TimeSpan.FromMinutes(3));
        rig.Cities.SweepDueNow();
        rig.Settle();

        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).Houses.Count);
        Assert.AreEqual(0, rig.World.SurfaceData!.OverlayCount, "the house's collision goes with it");
        Assert.IsFalse(rig.World.TrySnapToFloor(landing, out _), "nothing left to stand on where its stairs were");
        Assert.IsTrue(rig.World.TrySnapToFloor(new Vector3(landing.x, GroundY, landing.z), out Vector3 ground)
            && Math.Abs(ground.y - GroundY) < 0.01, "the ground is the floor again");
    }

    /// <summary>
    /// The runtime GameData's headquarters (HouseTemplates.json with its collision), without its doors and guards: the
    /// rig's SpawnService is blank. Its first door is returned for the landing.
    /// </summary>
    static (HouseTemplateDefinition Template, HouseDoorDefinition Door) RealHeadquarters()
    {
        var catalog = new CityCatalog(GameDataPaths.ResolveRuntimeRoot());
        if (!catalog.TryGetTemplate(HeadquartersTemplate, out HouseTemplateDefinition real) || real.Collision.Count == 0 || real.Doors.Count == 0)
            Assert.Inconclusive("The runtime HouseTemplates.json has no headquarters collision; re-run RDBDataExtractor into private GameData.");
        var bare = new HouseTemplateDefinition(real.Id, HouseType.Headquarters, real.Upkeep, real.Footprint) { Collision = real.Collision };
        return (bare, real.Doors[0]);
    }

    static Vector3 HeadquartersExitLanding(HouseDoorDefinition door, int tileX, int tileZ)
    {
        double yaw = door.Turn * Math.PI / 180.0;
        var heading = new AORebirth.Core.Vector.Quaternion(0, Math.Sin(yaw / 2.0), 0, Math.Cos(yaw / 2.0));
        var position = new Vector3(tileX * 4f + door.X, GroundY + door.Y, tileZ * 4f + door.Z);
        return ZoneEngine_New.Core.WorldSimulation.PortalDoorLandingResolver.LandingInFront(position, heading,
            ZoneEngine_New.Core.WorldSimulation.PortalDoorLandingResolver.ExitDoorClearance);
    }

    /// <summary>Playfield 585's 400 m square as flat ground at <see cref="GroundY"/>.</summary>
    static PlayfieldGeometryData FlatGround()
    {
        const int samples = 101;
        var heights = new float[samples, samples];
        for (int x = 0; x < samples; x++)
            for (int z = 0; z < samples; z++)
                heights[x, z] = GroundY;
        var terrain = new AORebirth.World.Collision.TerrainHeightfield(4f, 1f, samples, 1,
            [new AORebirth.World.Collision.TerrainHeightChunk(heights, 0f, 0f)]);
        return new PlayfieldGeometryData
        {
            Collision = new AORebirth.World.Collision.PlayfieldCollisionSet(Playfield,
                Array.Empty<AORebirth.World.Collision.CollisionTriangleMesh>(), terrain)
        };
    }

    // ------------------------------------------------------------------------------------------------ helpers

    static CityControllerDefinition Controller(out CityPlayfieldDefinition playfield, bool secondDistrict = false)
    {
        var open = new byte[13];
        Array.Fill(open, (byte)0xFF);
        var withHole = (byte[])open.Clone();
        int hole = 5 * 10 + 5;
        withHole[hole >> 3] &= (byte)~(1 << (hole & 7));
        var controller = new CityControllerDefinition(Playfield, 0, unchecked((int)(0xC0000000u | Playfield)), 1, 1, Price, 1_000_000,
            100, 100, Enumerable.Range(0, 4).SelectMany(row => Enumerable.Range(0, 4).Select(col =>
                new CityZone(row * 10 + col, col * 10, row * 10, row == 0 && col == 0 ? withHole : open))).ToList());
        List<CityControllerDefinition> controllers = [controller];
        if (secondDistrict)
            controllers.Add(new CityControllerDefinition(Playfield, 1, SecondControllerInstance, 1, 1, Price, 1_000_000,
                100, 100, Enumerable.Range(0, 4).SelectMany(row => Enumerable.Range(0, 4).Select(col =>
                    new CityZone(100 + row * 10 + col, 50 + col * 10, row * 10, open))).ToList()));
        playfield = new CityPlayfieldDefinition(Playfield, "Aegean", 100, 100, controllers);
        return controller;
    }

    const int SecondControllerInstance = unchecked((int)(0xC0000000u | (1u << 16) | Playfield));

    static HouseTemplateDefinition Template(int id, HouseType type, int x, int z)
        => new(id, type, 1_000_000, HouseFootprint.Solid(x, z));

    static CityHouse House(long id, int template, int x, int z)
        => new(id, template, x, z, 0, BuyerId, false, DateTime.UtcNow, null, 0, 0, 1);

    static ItemTemplate ScalingModify(int id, CharacterStat stat, int value) => new()
    {
        Id = id,
        Quality = 300,
        SpellList =
        {
            [EventType.OnUse] =
            [
                new ItemSpell
                {
                    FunctionType = (int)FunctionType.ScalingModify, Target = 2, Arguments = [(int)stat, value], Requirements = []
                }
            ]
        }
    };

    // ------------------------------------------------------------------------------------------------ GM .city

    /// <summary>Runs <c>.city args</c> as the buyer on the playfield tick, settles, and returns the chat lines it was sent.</summary>
    static List<string> Gm(Rig rig, params string[] args)
    {
        var command = new ZoneEngine_New.Core.Commands.CityCommand(rig.Cities);
        var session = (Session)rig.Buyer.Session!;
        int before = session.Sent.Count;
        rig.OnTick(() => command.Execute(new ZoneEngine_New.Core.Commands.GmCommandContext(session, rig.Buyer, args, command)));
        rig.Settle();
        return session.Sent.Skip(before).OfType<ChatTextMessage>().Select(m => m.Text).ToList();
    }

    [TestMethod]
    public void GmCloakGoesDownAndUpPastTheCooldownAndClearsIt()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        // A player raised the cloak a moment ago: the window would refuse a toggle for the whole cooldown.
        rig.Store.CloakToggledAt(Playfield, 0, DateTime.UtcNow);

        List<string> down = Gm(rig, "cloak", "disable");
        CityPlotState plot = rig.Store.Load(Playfield, 0);
        Assert.AreEqual(0, plot.CloakState, "the cloak is down despite the cooldown");
        Assert.IsNull(plot.CloakToggledAtUtc, "and the cooldown is cleared");
        Assert.IsTrue(down.Any(t => t.Contains("Cloak down", StringComparison.Ordinal)), string.Join(" | ", down));
        StringAssert.Contains(string.Join(" | ", Gm(rig, "info")), "Cloak: down", "this instance publishes the new state");

        Gm(rig, "cloak", "enable");
        Assert.AreEqual(1, rig.Store.Load(Playfield, 0).CloakState, "and up again at once");
        Assert.AreEqual(0, rig.Store.Charges.Count, "the charge is untouched");
    }

    // ------------------------------------------------------------------------------------------------ cloak toggle

    /// <summary>The player presses the cloak toggle in its open terminal; the district queue and ticks settle.</summary>
    static List<MessageBody> PressCloak(Rig rig, Player player)
    {
        var session = (Session)player.Session!;
        int before = session.Sent.Count;
        rig.OnTick(() => new ZoneEngine_New.Core.MessageHandlers.ToggleCloakMessageHandler(rig.Cities)
            .Handle(new ToggleCloakMessage { CityInstance = 0xC000 }, session));
        rig.Settle();
        return session.Sent.Skip(before).ToList();
    }

    static void AssertRefusedWithTheCloakStillUp(List<MessageBody> sent, float charge)
    {
        Assert.IsTrue(sent.OfType<FormatFeedbackMessage>().Any(m => m.Message.Contains(
                "The city controller needs at least 30% charge before the cloak can be lowered.", StringComparison.Ordinal)),
            "the player is told why");
        AOTransportSignalMessage cloak = sent.OfType<AOTransportSignalMessage>().Last(s => s.Signal == CitySignal.CloakingDeviceState);
        Assert.AreEqual(1, cloak.Int1, "the terminal is told the cloak is still up");
        Assert.AreEqual(-1, cloak.Int2, "and may still be toggled: no lock started");
        Assert.AreEqual(charge, sent.OfType<AOTransportSignalMessage>().Last(s => s.Signal == CitySignal.ControllerCharge).Float, 0.0001f);
    }

    /// <summary>
    /// The notice is retail's "%s turned the cloaking device in your city %s." with the player's name and the new state:
    /// the last %s is "on" or "off", not the city's name ("...in your city Athen Shire." said neither). It is one line on
    /// the organization's chat channel, not a system line to each member (bug 1207).
    /// </summary>
    static void AssertCloakNotice(Rig rig, List<MessageBody> sent, Player player, string state)
    {
        string expected = CloakNotice(player, state);
        CollectionAssert.AreEqual(new[] { (OrganizationId, expected) }, rig.OrgLines.ToArray(),
            "the organization's channel is told once that the cloak went " + state);
        Assert.AreEqual(0, sent.OfType<FormatFeedbackMessage>().Count(m => m.Message == expected), "and no system line repeats it");
    }

    static string CloakNotice(Player player, string state)
        => ClientFeedback.FormatCategoryText(CityText.NoticeCategory, CityText.CloakToggled, player.Name!, state);

    [TestMethod]
    public void TheCloakNoticeReachesEveryMemberHereWhenChatCannotBeReached()
    {
        using var rig = new Rig { ChatReachable = false };
        rig.GiveDistrict();
        rig.Store.StoreCloak(Playfield, 0, cloak: 1, charge: 0.9f);
        rig.Cities.SyncNow();
        rig.OpenWindow(rig.Buyer);
        var member = (Session)rig.Member.Session!;
        int before = member.Sent.Count;

        List<MessageBody> sent = PressCloak(rig, rig.Buyer);

        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).CloakState, "the cloak is down");
        string expected = CloakNotice(rig.Buyer, "off");
        Assert.AreEqual(1, sent.OfType<FormatFeedbackMessage>().Count(m => m.Message == expected), "the toggling member is told");
        Assert.AreEqual(1, member.Sent.Skip(before).OfType<FormatFeedbackMessage>().Count(m => m.Message == expected),
            "and so is the other member");
    }

    [TestMethod]
    public void LoweringTheCloakTellsMembersItWentOff()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        rig.Store.StoreCloak(Playfield, 0, cloak: 1, charge: 0.9f);
        rig.Cities.SyncNow();
        rig.OpenWindow(rig.Buyer);

        List<MessageBody> sent = PressCloak(rig, rig.Buyer);

        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).CloakState, "the cloak is down");
        AssertCloakNotice(rig, sent, rig.Buyer, "off");
    }

    [TestMethod]
    public void TheCloakCannotBeLoweredBelowTheRaidsMinimumCharge()
    {
        // Team request 105: at 38% (then below the 50% raid minimum) the cloak went down, the lock ran and no raid came.
        using var rig = new Rig();
        rig.GiveDistrict();
        rig.Store.StoreCloak(Playfield, 0, cloak: 1, charge: 0.29f);
        rig.Cities.SyncNow();
        rig.OpenWindow(rig.Buyer);
        long version = rig.Store.Load(Playfield, 0).Version;

        List<MessageBody> sent = PressCloak(rig, rig.Buyer);

        CityPlotState plot = rig.Store.Load(Playfield, 0);
        Assert.AreEqual(1, plot.CloakState, "the cloak stays up");
        Assert.IsNull(plot.CloakToggledAtUtc, "no toggle lock starts");
        Assert.AreEqual(version, plot.Version, "nothing is stored");
        Assert.AreEqual(0, rig.Store.Toggles);
        Assert.IsFalse(rig.Cities.RaidRunning(Playfield, 0), "no raid is scheduled");
        AssertRefusedWithTheCloakStillUp(sent, 0.29f);
    }

    [TestMethod]
    public void TheStoreRefusesWhenTheChargeDrainedAfterTheTicksCheck()
    {
        // This instance's cache still has 40%; the stored charge (the district's row) is 20% when the toggle reaches it.
        using var rig = new Rig();
        rig.GiveDistrict();
        rig.Store.StoreCloak(Playfield, 0, cloak: 1, charge: 0.4f);
        rig.Cities.SyncNow();
        rig.OpenWindow(rig.Buyer);
        rig.Store.StoreCloak(Playfield, 0, cloak: 1, charge: 0.2f);

        List<MessageBody> sent = PressCloak(rig, rig.Buyer);

        CityPlotState plot = rig.Store.Load(Playfield, 0);
        Assert.AreEqual(1, plot.CloakState, "the cloak stays up");
        Assert.IsNull(plot.CloakToggledAtUtc, "no toggle lock starts");
        Assert.AreEqual(0, rig.Store.Toggles);
        Assert.IsFalse(rig.Cities.RaidRunning(Playfield, 0));
        AssertRefusedWithTheCloakStillUp(sent, 0.2f);
    }

    [TestMethod]
    public void RaisingTheCloakIgnoresTheChargeAndLocksItForOneHour()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        rig.Store.StoreCloak(Playfield, 0, cloak: 0, charge: 0.1f);
        rig.Cities.SyncNow();
        rig.OpenWindow(rig.Buyer);

        List<MessageBody> sent = PressCloak(rig, rig.Buyer);

        CityPlotState plot = rig.Store.Load(Playfield, 0);
        Assert.AreEqual(1, plot.CloakState, "the cloak goes up at 10%");
        Assert.IsNotNull(plot.CloakToggledAtUtc, "and the toggle lock starts");
        Assert.AreEqual(1, rig.Store.Toggles);
        Assert.IsFalse(sent.OfType<FormatFeedbackMessage>().Any(m => m.Message.Contains("charge before the cloak", StringComparison.Ordinal)));
        AssertCloakNotice(rig, sent, rig.Buyer, "on");

        // The lock is one hour: the stored toggle time plus 3600 s, not two hours.
        Assert.AreEqual(TimeSpan.FromHours(1), new CityRules().CloakToggleCooldown);
        Assert.AreEqual(0.3f, new CityRules().Raid.MinCharge, 0.0001f);
    }

    [TestMethod]
    public void GmCloakAndRaidOnAnUnownedDistrictAreRefusedAndChangeNothing()
    {
        using var rig = new Rig();
        long version = rig.Store.Load(Playfield, 0).Version;

        // The rig's SpawnService is a blank shell: a raid director spawned here would throw.
        string cloak = string.Join(" | ", Gm(rig, "cloak", "disable"));
        string start = string.Join(" | ", Gm(rig, "raid", "start"));
        string stop = string.Join(" | ", Gm(rig, "raid", "stop"));

        StringAssert.Contains(cloak, "No organization owns this district");
        StringAssert.Contains(start, "No organization owns this district");
        StringAssert.Contains(stop, "No raid is running");
        Assert.AreEqual(version, rig.Store.Load(Playfield, 0).Version, "nothing is stored");
        Assert.IsFalse(rig.Cities.RaidRunning(Playfield, 0));
    }

    [TestMethod]
    public void GmReleaseFreesTheDistrictWithItsHousesAndRefundsNothing()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0)));
        rig.Settle();
        Assert.AreEqual(1, rig.Store.Load(Playfield, 0).StandingHouses.Count());
        long bank = rig.Store.Bank;

        string released = string.Join(" | ", Gm(rig, "release"));

        StringAssert.Contains(released, "Released");
        CityPlotState plot = rig.Store.Load(Playfield, 0);
        Assert.IsFalse(plot.IsOwned, "the district is for sale again");
        Assert.AreEqual(0, plot.Houses.Count);
        Assert.IsFalse(rig.Cities.CachedPlot(Playfield, 0).IsOwned, "this instance sells it at once");
        Assert.AreEqual(1, rig.Signals(rig.Buyer, CitySignal.HouseRemoved).Count(), "the building disappears for players there");
        Assert.AreEqual(bank, rig.Store.Bank, "the price is not refunded");
        Assert.IsFalse(rig.Buyer.Inventory.Inventory.Content.Values.Any(i => i.InstanceId == hq.InstanceId), "nor the house item");

        StringAssert.Contains(string.Join(" | ", Gm(rig, "release")), "nothing to release");

        // The organization that lost it may buy again, at the full price, and gets an empty district.
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() => rig.Cities.Buy(rig.Buyer, 0xC000));
        rig.Settle();
        Assert.AreEqual(OrganizationId, rig.Store.Load(Playfield, 0).OrganizationId);
        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).Houses.Count);
        Assert.IsTrue(rig.Store.Bank < bank, "and pays for it");
        Assert.AreEqual(string.Empty, rig.Log.Problems);
    }

    /// <summary>A release whose house item is still being taken: the house never stands, not even for the next purchase.</summary>
    [TestMethod]
    public void GmReleaseDuringABuildLeavesNoHouseBehind()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        Item hq = rig.GiveItem(rig.Buyer, HeadquartersItem, HeadquartersTemplate);
        rig.OpenWindow(rig.Buyer);
        rig.OnTick(() =>
        {
            rig.Cities.Build(rig.Buyer, rig.BuildMessage(hq, HeadquartersTemplate, 10, 0));
            Assert.IsTrue(rig.Cities.TryFindControllerForGm(rig.Field, rig.Buyer.Position, out CityControllerDefinition controller, out _));
            Assert.IsNull(rig.Cities.GmRelease(rig.Buyer, rig.Field, controller, _ => { }));
        });
        rig.Settle();

        Assert.IsFalse(rig.Store.Load(Playfield, 0).IsOwned);
        Assert.AreEqual(0, rig.Store.Load(Playfield, 0).Houses.Count);
    }

    [TestMethod]
    public void GmReleaseNeverTakesTheDistrictFromALaterBuyer()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        // Another zone sold the district on; this one still shows the GM the old owner.
        rig.Store.SellToSomeoneElse(Playfield, 0, OrganizationId + 1);

        string released = string.Join(" | ", Gm(rig, "release"));

        StringAssert.Contains(released, "changed hands");
        Assert.AreEqual(OrganizationId + 1, rig.Store.Load(Playfield, 0).OrganizationId);
    }

    [TestMethod]
    public void GmCityInfoAndAMalformedCallNameTheDistrictOrTheUsage()
    {
        using var rig = new Rig();
        rig.GiveDistrict();

        string info = string.Join(" | ", Gm(rig));
        StringAssert.Contains(info, "Owner: Lost Eden (" + OrganizationId + ")");
        StringAssert.Contains(info, "Raid: none");
        Assert.IsTrue(Gm(rig, "raid", "go").Count > 0, "a malformed call answers with its usage");
        Assert.IsFalse(rig.Cities.RaidRunning(Playfield, 0));
    }

    /// <summary>
    /// Lost Eden, Athen Shire: the wave landed 73 m from the raided district's controller and 68 m from the neighbouring
    /// district's, and every alien walked to the neighbour's, the hacker draining it. A raid's aliens go to and drain
    /// their raid's district's controller; a hacker by the neighbour's drains nothing; an NPC of no raid keeps the nearest.
    /// </summary>
    [TestMethod]
    public void RaidAliensGoToAndDrainTheRaidedDistrictsControllerNotTheNearestOne()
    {
        using var rig = new Rig(secondDistrict: true);
        rig.GiveDistrict();
        rig.Store.Give(Playfield, 1, OrganizationId + 1, BuyerId, rig.Cities);
        var items = new Items();

        // The director at district 0's controller, as StartRaid puts it (the rig's SpawnService is a blank shell).
        var director = new NpcCharacter(new Identity(IdentityType.SimpleChar, 1_031_442), items)
        {
            Playfield = rig.Field, Position = new Vector3(100, 10, 100)
        };
        ((ConcurrentDictionary<(int, int), NpcCharacter>)Get(rig.Cities, "_raids"))[(Playfield, 0)] = director;
        ((ConcurrentDictionary<int, CityControllerDefinition>)Get(rig.Cities, "_raidDistricts"))[director.Identity.Instance] = Controller(out _);
        Assert.IsTrue(rig.Cities.RaidRunning(Playfield, 0));

        // Its wave lands 70 m from the raided controller and 30 m from the neighbour's (100, 10, 200).
        var hacker = new NpcCharacter(new Identity(IdentityType.SimpleChar, 1_032_186), items)
        {
            Playfield = rig.Field, Position = new Vector3(100, 10, 170), ScriptOwner = director, ScriptSpawnDepth = 1
        };
        var stranger = new NpcCharacter(new Identity(IdentityType.SimpleChar, 1_032_999), items)
        {
            Playfield = rig.Field, Position = new Vector3(100, 10, 170)
        };

        Vector3? target = null, strangerTarget = null;
        float? charge = null;
        rig.OnTick(() =>
        {
            target = rig.Cities.ControllerNear(rig.Field, hacker);
            strangerTarget = rig.Cities.ControllerNear(rig.Field, stranger);
            charge = rig.Cities.ChargeNear(rig.Field, hacker);
        });
        Assert.IsNotNull(target);
        Assert.AreEqual(100f, target.zf, 0.01f, "the alien runs to the raided district's controller");
        Assert.IsNotNull(strangerTarget);
        Assert.AreEqual(200f, strangerTarget.zf, 0.01f, "an NPC of no raid keeps the nearest controller");
        Assert.IsNotNull(charge, "the director's charge check reads the raided controller");

        // A hacker standing by the neighbour's controller drains nothing there.
        hacker.Position = new Vector3(100, 10, 195);
        rig.OnTick(() => rig.Cities.DrainNear(rig.Field, hacker, 12, 0.002f));
        rig.Settle();
        Assert.AreEqual(0, rig.Store.ChargedPlots.Count, "the neighbouring district's charge is untouched");

        // By the raided controller it drains that one.
        hacker.Position = new Vector3(100, 10, 105);
        rig.OnTick(() => rig.Cities.DrainNear(rig.Field, hacker, 12, 0.002f));
        rig.Settle();
        Assert.AreEqual(1, rig.Store.ChargedPlots.Count);
        Assert.AreEqual((Playfield, 0), (rig.Store.ChargedPlots[0].PlayfieldId, rig.Store.ChargedPlots[0].Index));
        Assert.AreEqual(-0.002f, rig.Store.ChargedPlots[0].Delta, 0.0001f);
    }

    /// <summary>
    /// Lost Eden 2026-11-30 pf 550: the raided controller never lost charge. Hackers drain 5% as they land (73 m out) and
    /// 5% a minute after; a second hacker's drain right after the first was held back to be batched with a later drain
    /// and lost when none came. Every drain is written, from the landing too.
    /// </summary>
    [TestMethod]
    public void EveryHackerDrainIsWrittenEvenTwoInAQuickRowFromTheLanding()
    {
        using var rig = new Rig();
        rig.GiveDistrict();
        var items = new Items();
        var director = new NpcCharacter(new Identity(IdentityType.SimpleChar, 1_033_442), items)
        {
            Playfield = rig.Field, Position = new Vector3(100, 10, 100)
        };
        ((ConcurrentDictionary<(int, int), NpcCharacter>)Get(rig.Cities, "_raids"))[(Playfield, 0)] = director;
        ((ConcurrentDictionary<int, CityControllerDefinition>)Get(rig.Cities, "_raidDistricts"))[director.Identity.Instance] = Controller(out _);

        // Two waves' hackers at the landing, 73 m from the controller, draining in the same second.
        NpcCharacter Hacker(int instance) => new(new Identity(IdentityType.SimpleChar, instance), items)
        {
            Playfield = rig.Field, Position = new Vector3(100, 10, 173), ScriptOwner = director, ScriptSpawnDepth = 1
        };
        NpcCharacter first = Hacker(1_033_443), second = Hacker(1_033_444);
        rig.OnTick(() =>
        {
            rig.Cities.DrainNear(rig.Field, first, 500, 0.05f);
            rig.Cities.DrainNear(rig.Field, second, 500, 0.05f);
        });
        rig.Settle();

        Assert.AreEqual(2, rig.Store.ChargedPlots.Count, "both hackers' 5% reach the store, none waits on a later drain");
        Assert.AreEqual(-0.10f, rig.Store.ChargedPlots[0].Delta + rig.Store.ChargedPlots[1].Delta, 0.0001f);
        Assert.IsTrue(rig.Store.ChargedPlots.TrueForAll(c => (c.PlayfieldId, c.Index) == (Playfield, 0)), "the raided controller");
    }

    sealed partial class Rig : IDisposable
    {
        internal readonly Player Buyer;
        internal readonly Player Member;
        internal readonly Logger Log = new();
        internal readonly MemoryCityStore Store;
        internal readonly Persistence Persistence = new();
        internal readonly CityService Cities;
        internal readonly int Form;
        internal readonly Templates Templates = new();
        internal readonly ConcurrentDictionary<string, HashInstance> Hashes = new();

        /// <summary>Playfields the rig's game data calls Shadowlands (metadata's Shadowlands bit); every other one is Rubi-Ka.</summary>
        internal readonly HashSet<int> ShadowlandsPlayfields = [];

        /// <summary>The playfield names the rig's game data gives (metadata's playfieldName).</summary>
        internal readonly Dictionary<int, string> PlayfieldNames = [];

        /// <summary>The lines handed to organization chat channels, and whether chat takes them.</summary>
        internal readonly ConcurrentQueue<(int OrganizationId, string Text)> OrgLines = new();
        internal bool ChatReachable = true;
        readonly OrganizationRules _rules;
        readonly OrgRow _leaderRow;
        List<OrgMemberRow> _members;
        readonly ZoneEngine_New.Core.Playfield.Playfield _world = Blank<ZoneEngine_New.Core.Playfield.Playfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;
        readonly Characters _characters = new();
        readonly OrganizationService _organizations;
        readonly CityController _controller;
        int _nextInstance = 900000;

        /// <summary>The city playfield's collision, when the rig was given terrain.</summary>
        internal readonly ZoneEngine_New.Core.WorldSimulation.PlayfieldWorldSimulation? World;

        internal ZoneEngine_New.Core.Playfield.Playfield Field => _world;

        /// <summary>Whether playfield geometry answers from memory; false until read, as for a playfield nobody has entered.</summary>
        internal volatile bool GeometryLoaded = true;

        /// <summary>The threads that read geometry while it was not in memory.</summary>
        internal readonly ConcurrentQueue<int> GeometryReads = new();

        PlayfieldGeometryData ReadGeometry(PlayfieldGeometryData geometry)
        {
            if (!GeometryLoaded)
                GeometryReads.Enqueue(Environment.CurrentManagedThreadId);
            GeometryLoaded = true;
            return geometry;
        }

        /// <param name="headquarters">The headquarters template to use instead of a bare 20x20 one.</param>
        /// <param name="geometry">The city playfield's geometry; with it the playfield gets a world simulation.</param>
        /// <param name="secondDistrict">A second district on the playfield, its controller at (100, 10, 200).</param>
        /// <param name="prices">Gameplay.json's cities modifiers; the data's own prices when null.</param>
        internal Rig(HouseTemplateDefinition? headquarters = null, PlayfieldGeometryData? geometry = null, bool secondDistrict = false,
            HouseTemplateDefinition? grid = null, ZoneEngine_New.Core.Configuration.GameplayCities? prices = null)
        {
            string root = GameDataPaths.ResolveRuntimeRoot();
            OrganizationRules rules = OrganizationRules.Load(root, Log);
            if (!rules.Enabled)
                Assert.Inconclusive("Organizations are disabled in the runtime GameData at " + root + ": " + rules.DisabledReason);
            Form = rules.Forms.Values.First(f => !f.SingleRank && f.LowestRank >= 2).Id;
            Log.Reset();

            var items = new Items();
            Controller(out CityPlayfieldDefinition playfieldDefinition, secondDistrict);
            var catalog = new CityCatalog(new CityRules(), [playfieldDefinition],
                [headquarters ?? Template(HeadquartersTemplate, HouseType.Headquarters, 20, 20), grid ?? Template(GridTemplate, HouseType.Grid, 5, 5),
                    Template(CafeTemplate, HouseType.Normal, 5, 5), Template(CloakTemplate, HouseType.CloakingDevice, 2, 2)], prices);
            Store = new MemoryCityStore(catalog, rules, Form);
            IGameData gameData = Fake<IGameData>((method, args) => method.Name switch
            {
                "get_Organizations" => rules,
                "get_RootPath" => root,
                nameof(IGameData.TryGetHashInstance) => TryGetHash(args!),
                nameof(IGameData.GetPlayfieldGeometry) => ReadGeometry(geometry ?? new PlayfieldGeometryData()),
                nameof(IGameData.IsPlayfieldGeometryLoaded) => GeometryLoaded,
                nameof(IGameData.GetPlayfieldMetaData) => new PlayfieldMetaData
                {
                    PlayfieldName = PlayfieldNames.GetValueOrDefault((int)args![0]!),
                    UnknownV9A = ShadowlandsPlayfields.Contains((int)args![0]!) ? PlayfieldEntryFlags.ShadowlandsMetaDataBit : 0
                },
                // Lowering the cloak schedules a raid; no director template here, so it stops before any spawn.
                nameof(IGameData.TryResolveMobTemplate) => false,
                _ => throw new AssertFailedException("Unexpected game data call " + method.Name)
            });

            Buyer = Online(BuyerId, "Buyer", items);
            Member = Online(MemberId, "Member", items);
            foreach (Player player in new[] { Buyer, Member })
                player.Organization = new PlayerOrganization(OrganizationId, "Lost Eden", "Member");

            var registry = new DynelRegistry();
            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", new Dictionary<int, Player> { [BuyerId] = Buyer, [MemberId] = Member });
            Set(_manager, "_playfields", new Dictionary<int, ZoneEngine_New.Core.Playfield.Playfield> { [Playfield] = _world });
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = Playfield });
            Set(_world, "<ResourceId>k__BackingField", Playfield);
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(_world, "_dynelRegistry", registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            Set(_world, "<Geometry>k__BackingField", geometry ?? new PlayfieldGeometryData());
            var worldAccess = new ZoneEngine_New.Core.WorldSimulation.WorldSimulationAccess();
            if (geometry != null)
            {
                var data = new GameDataStore(Log);
                ZoneEngine_New.Core.WorldSimulation.DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
                World = ZoneEngine_New.Core.WorldSimulation.PlayfieldWorldSimulation.Create(Playfield, geometry, null,
                    ZoneEngine_New.Core.WorldSimulation.DestinationsCatalog.Instance, data, Log);
                worldAccess.Instance = World;
                Log.Reset();
            }

            _flush = new InventoryFlushService(id => id == BuyerId ? Buyer : id == MemberId ? Member : null, () => [Buyer, Member], Persistence, Log);
            var ids = new Ids();
            var actions = new InventoryActionService(Persistence, _flush, ids, Log);
            Templates templates = Templates;
            var trades = new TradeService(Log, gameData, templates, new HashItemMinter(gameData, templates, items), ids, _flush, Persistence);
            // The organization's row as stored: its bank is the city store's, which a purchase and upkeep charge.
            IOrganizationStore organizationStore = Fake<IOrganizationStore>((method, _) => method.Name switch
            {
                nameof(IOrganizationStore.Load) => ((OrgRow, IReadOnlyList<OrgMemberRow>)?)(StoredOrganization(), _members.ToArray()),
                _ => throw new AssertFailedException("Unexpected organization store call " + method.Name)
            });
            _organizations = new OrganizationService(organizationStore, gameData, new Lazy<PlayfieldManager>(() => _manager),
                Fake<IChatEngineLink>(), Log);
            _leaderRow = new OrgRow(OrganizationId, "Lost Eden", Form, BuyerId, string.Empty, string.Empty, string.Empty, 0, 0);
            _rules = rules;
            GoverningForm form = rules.FormOf(Form);
            _members =
            [
                new(BuyerId, "Buyer", 0, DateTime.UtcNow),
                new(MemberId, "Member", form.LowestRank, DateTime.UtcNow)
            ];
            CacheOrganization();

            Cities = new CityService(Store, catalog, gameData, items, templates, actions, _flush, trades, _organizations,
                new Lazy<PlayfieldManager>(() => _manager), Log, chat: Fake<IChatEngineLink>((method, args) =>
                {
                    if (method.Name != nameof(IChatEngineLink.SendOrganizationMessage))
                        throw new AssertFailedException("Unexpected chat call " + method.Name);
                    if (ChatReachable)
                        OrgLines.Enqueue(((int)args![0]!, (string)args[1]!));
                    return ChatReachable;
                }));
            var locality = new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(Playfield, null);
            // The rig's house templates have no doors, so a house's fixtures spawn nothing; the service only has to be there.
            _services = new ServiceCollection().AddSingleton(registry).AddSingleton(locality).AddSingleton(Cities).AddSingleton(actions)
                .AddSingleton(Blank<ZoneEngine_New.Core.Playfield.SpawnService>()).AddSingleton(worldAccess).AddSingleton(_manager)
                .AddSingleton(new ZoneEngine_New.Core.Pets.PetService(_world, gameData, Log))
                .AddSingleton(new InventoryMoveService(Log, _flush, actions))
                .AddSingleton<IItemBuilder>(items).AddSingleton(Fake<IInventoryRepository>()).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);

            _controller = new CityController(new Identity(IdentityType.CityController, unchecked((int)(0xC0000000u | Playfield))),
                new ItemTemplate { Id = 249767, Quality = 1 }) { Playfield = _world, Position = new Vector3(100, 10, 100) };
            registry.Register(_controller);
            if (secondDistrict)
                registry.Register(new CityController(new Identity(IdentityType.CityController, SecondControllerInstance),
                    new ItemTemplate { Id = 249767, Quality = 1 }) { Playfield = _world, Position = new Vector3(100, 10, 200) });
            foreach (Player player in new[] { Buyer, Member })
            {
                player.Playfield = _world;
                player.Position = new Vector3(101, 10, 100);
                registry.Register(player);
            }

            Cities.Start(timers: false);
            Log.Reset();
        }

        Player Online(int id, string name, Items items)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Log, items) { FirstName = name, Name = name };
            player.Inventory.Apply(new CharacterHydrationResult(), id, items);
            player.Stats.Set(CharacterStat.Level, 200);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.Cash, 900_000_000, StatDetail.Base);
            _characters.Stored[id] = 900_000_000;
            var session = new Session();
            player.EnterOnline(session);
            session.BindPlayer(player);
            return player;
        }

        internal void GiveDistrict() => Store.Give(Playfield, 0, OrganizationId, BuyerId, Cities);

        /// <summary>A stack of controller recharge units in the player's next free inventory slot.</summary>
        internal Item RechargeUnits(Player player, int count, int percent)
        {
            Item unit = new Items().CreateWithNewInstance(301001, 301001, 100, ItemSource.Loot, count);
            unit.Definition!.Stats[CharacterStat.CityTerminalRechargePercent] = percent;
            unit.IsPersisted = true;
            Container page = player.Inventory.Inventory;
            int slot = page.FindFreeSlot();
            Assert.IsTrue(page.Add(slot, unit));
            return unit;
        }

        /// <summary>UseItemOnItem of a recharge unit on the controller, on the playfield tick.</summary>
        internal bool Recharge(Player player, Identity slot)
        {
            bool result = false;
            OnTick(() => result = Cities.TryRecharge(player, _world, slot, _controller.Identity));
            return result;
        }

        internal void HardFlush(Player player) => _flush.HardFlush(player);

        /// <summary>Wires the rig's spawn service far enough to run an in-zone respawn.</summary>
        internal void UseSpawnService()
        {
            var spawn = _services.GetRequiredService<SpawnService>();
            Set(spawn, "_services", _services);
            Set(spawn, "_registry", _services.GetRequiredService<DynelRegistry>());
            Set(spawn, "_logger", Log);
            Set(spawn, "_playfield", _world);
            Set(spawn, "_playfieldManager", _manager);
        }

        object TryGetHash(object?[] args)
        {
            if (args[0] is string hash && Hashes.TryGetValue(hash, out HashInstance? family))
            {
                args[1] = family;
                return true;
            }

            return false;
        }

        /// <summary>The player logs out (or another login replaces it) while a step of its request waits on its tick.</summary>
        internal void Leave(Player player)
        {
            lock ((Lock)Get(_manager, "_sync"))
                ((Dictionary<int, Player>)Get(_manager, "_playersByCharacterId")).Remove(player.Identity.Instance);
        }

        internal void Return(Player player)
        {
            lock ((Lock)Get(_manager, "_sync"))
                ((Dictionary<int, Player>)Get(_manager, "_playersByCharacterId"))[player.Identity.Instance] = player;
        }

        /// <summary>The player is out of every playfield (logged out mid-queue): a step queued for it is dropped unrun.</summary>
        internal void Detach(Player player) => player.Playfield = null;

        /// <summary>The member leaves the organization: the cache loses it and its tick reconciles, as a leave or a kick does.</summary>
        internal void RemoveFromOrganization(Player player)
        {
            _members = _members.Where(m => m.CharacterId != player.Identity.Instance).ToList();
            CacheOrganization();
            MethodInfo reconcile = typeof(OrganizationService).GetMethod("ReconcileOnTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
            OnTick(() => reconcile.Invoke(_organizations, [player, OrganizationId]));
        }

        OrgRow StoredOrganization() => _leaderRow with { Bank = Store.Bank, Version = Store.OrganizationVersion };

        /// <summary>Puts the stored organization into this instance's cache, as a reload does.</summary>
        void CacheOrganization()
            => ((ConcurrentDictionary<int, OrgState>)Get(_organizations, "_cache"))[OrganizationId] = OrgState.From(StoredOrganization(), _members, _rules);

        /// <summary>The bank as stored and as this instance shows it.</summary>
        internal void SetBank(long bank)
        {
            Store.Bank = bank;
            CacheOrganization();
        }

        /// <summary>The bank this instance shows, as the purchase window and /org bank read it.</summary>
        internal long CachedBank() => _organizations.TryGetBank(OrganizationId, out long bank) ? bank : -1;

        /// <summary>A house item; a null <paramref name="side"/> leaves the Side stat out, as the Park Bench and Party Tent have none.</summary>
        internal Item GiveItem(Player player, int itemId, int template, int? side = 0)
        {
            var stats = new Dictionary<CharacterStat, int> { [CharacterStat.HouseTemplate] = template };
            if (side is int bound)
                stats[CharacterStat.Side] = bound;
            var item = new Item
            {
                LowId = itemId, HighId = itemId, Quality = 1, StackCount = 1, Identity = Identity.None,
                Definition = new ItemTemplate { Id = itemId, Quality = 1, Stats = stats }
            };
            item.AssignInstanceId(Interlocked.Increment(ref _nextInstance));
            item.IsPersisted = true;
            Container page = player.Inventory.Inventory;
            Assert.IsTrue(page.Add(page.FindFreeSlot(), item));
            return item;
        }

        internal Identity SlotOf(Player player, Item item)
            => new(IdentityType.Inventory, player.Inventory.Inventory.Content.Single(entry => ReferenceEquals(entry.Value, item)).Key);

        internal ClientRequestBuildMessage BuildMessage(Item item, int template, int x, int z) => new()
        {
            CityInstance = 0xC000, Template = new Identity((IdentityType)CityService.HouseTemplateRecordType, template),
            Tile = new CityTilePos(x, z), Rotation = 0, Item = SlotOf(item == null ? Buyer : Owner(item), item!)
        };

        Player Owner(Item item) => Member.Inventory.Inventory.Content.Values.Contains(item) ? Member : Buyer;

        internal void OpenWindow(Player player) => OnTick(() => Assert.IsTrue(_controller.TryUse(player), "the controller opens"));

        internal void Handle(Player player, ClientRequestBuyMessage message)
            => new ZoneEngine_New.Core.MessageHandlers.ClientRequestBuyMessageHandler(Cities).Handle(message, player.Session!);

        internal long Cash(Player player) => player.Stats.GetOrZero(CharacterStat.Cash, StatDetail.Base);

        internal long StoredCash(Player player) => _characters.Stored[player.Identity.Instance];

        /// <summary>Every CityAdvantages list the player's client was sent, in order.</summary>
        internal List<CityAdvantagesMessage> AdvantageLists(Player player)
            => ((Session)player.Session!).Sent.OfType<CityAdvantagesMessage>().ToList();

        /// <summary>The organization is checked again for a member who stays in it (a rank change does this).</summary>
        internal void Reconcile(Player player)
        {
            MethodInfo reconcile = typeof(OrganizationService).GetMethod("ReconcileOnTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
            OnTick(() => reconcile.Invoke(_organizations, [player, OrganizationId]));
        }

        internal IEnumerable<AOTransportSignalMessage> Signals(Player player, CitySignal signal)
            => ((Session)player.Session!).Sent.OfType<AOTransportSignalMessage>().Where(s => s.Signal == signal);

        internal void OnTick(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        internal void Inbound(Player player, Action work)
            => Assert.IsTrue(_world.TryEnqueue(new PlayerProjectionInboundItem { Player = player, Projection = work }));

        void Drain() => OnTick(() => ((PlayfieldInboundQueue)Get(_world, "_inbound")).Drain(null!, null!, _world));

        /// <summary>Runs the district queues, the ticks and both lanes until nothing more happens.</summary>
        internal void Settle()
        {
            for (int i = 0; i < 20; i++)
            {
                Assert.IsTrue(Cities.WhenIdle().Wait(TimeSpan.FromSeconds(10)), "district queues finish");
                Drain();
                _flush.HardFlush(Buyer);
                _flush.HardFlush(Member);
                Assert.IsTrue(Cities.WhenIdle().Wait(TimeSpan.FromSeconds(10)), "district queues finish");
                Drain();
            }
        }

        public void Dispose()
        {
            World?.Dispose();
            Cities.Dispose();
            _organizations.Dispose();
            _flush.Dispose();
            _services.Dispose();
        }
    }

    /// <summary>
    /// The MySQL store's rules in memory: one lock for the row locks, a version per district, pending claims and houses
    /// that only a confirmation makes stand. Failure switches model what the database or a crash could do.
    /// </summary>
    sealed class MemoryCityStore(CityCatalog catalog, OrganizationRules rules, int governingForm) : ICityStore
    {
        readonly object _sync = new();
        readonly Dictionary<(int, int), CityPlotState> _plots = new();
        long _nextHouse;
        DateTime _now = new(2026, 11, 24, 12, 0, 0, DateTimeKind.Utc);

        long _bank = 1_000_000_000;

        internal int Claims;
        internal int Reservations;
        internal bool RefuseHouses;

        /// <summary>The organization's bank; every change moves the organization's version, as the database's does.</summary>
        internal long Bank
        {
            get { lock (_sync) return _bank; }
            set
            {
                lock (_sync)
                {
                    _bank = value;
                    OrganizationVersion++;
                }
            }
        }

        internal long OrganizationVersion { get; private set; } = 1;
        /// <summary>The organization's stored leader, as the claim reads it under the organization's lock.</summary>
        internal int Leader = BuyerId;

        internal void Advance(TimeSpan by)
        {
            lock (_sync)
                _now += by;
        }

        CityPlotState Get((int, int) key) => _plots.TryGetValue(key, out CityPlotState? state) ? state : new CityPlotState(key.Item1, key.Item2);

        static CityPlotState With(CityPlotState s, int? org = -1, long? ownership = null, bool? pending = null, DateTime? bill = null,
            DateTime? empty = null, bool clearEmpty = false, DateTime? hq = null, IReadOnlyList<CityHouse>? houses = null, int? cloak = null,
            DateTime? cloakAt = null, bool release = false)
            => release
                ? new CityPlotState(s.PlayfieldId, s.ControllerIndex, null, string.Empty, s.OwnershipId, false, null, null, null, null, null, null,
                    0, null, 1f, s.LockoutOrganizationId, s.LockoutUntilUtc, s.Version + 1, [])
                : new CityPlotState(s.PlayfieldId, s.ControllerIndex, org == -1 ? s.OrganizationId : org, org == -1 ? s.OrganizationName : "Lost Eden",
                    ownership ?? s.OwnershipId, pending ?? s.ClaimPending, s.PurchasedBy, s.PurchasedAtUtc, bill ?? s.NextBillAtUtc,
                    s.UpkeepWarnedForUtc, clearEmpty ? null : empty ?? s.EmptySinceUtc, hq ?? s.HeadquartersBuiltAtUtc, cloak ?? s.CloakState,
                    cloakAt ?? s.CloakToggledAtUtc, s.ControllerCharge, s.LockoutOrganizationId, s.LockoutUntilUtc, s.Version + 1, houses ?? s.Houses);

        internal void SellToSomeoneElse(int pf, int idx, int organizationId)
        {
            lock (_sync)
                _plots[(pf, idx)] = With(Get((pf, idx)), org: organizationId, ownership: Get((pf, idx)).OwnershipId + 1, pending: false, bill: _now.AddDays(30));
        }

        internal void Give(int pf, int idx, int organizationId, int buyer, CityService cities)
        {
            lock (_sync)
                _plots[(pf, idx)] = With(Get((pf, idx)), org: organizationId, ownership: 1, pending: false, bill: _now.AddDays(30), empty: _now);
            cities.SyncNow();
        }

        bool Manages(int organizationId, int characterId)
        {
            if (organizationId != OrganizationId)
                return false;
            GoverningForm form = rules.FormOf(governingForm);
            bool leader = characterId == BuyerId;
            int rank = rules.EffectiveRank(governingForm, leader ? 0 : form.LowestRank, leader);
            return catalog.Rules.CanManage(form, rank, leader);
        }

        public IReadOnlyList<CityPlotState> LoadAll() { lock (_sync) return _plots.Values.ToArray(); }

        public CityPlotState Load(int playfieldId, int controllerIndex) { lock (_sync) return Get((playfieldId, controllerIndex)); }

        public IReadOnlyDictionary<(int PlayfieldId, int ControllerIndex), long> Versions()
        {
            lock (_sync)
                return _plots.ToDictionary(p => p.Key, p => p.Value.Version);
        }

        public CityClaimResult Claim(int playfieldId, int controllerIndex, int organizationId, int characterId, long price, float startingCharge,
            TimeSpan billingPeriod)
        {
            lock (_sync)
            {
                Claims++;
                if (organizationId != OrganizationId)
                    return new CityClaimResult(CityClaimStatus.NotMember, 0, null);
                if (characterId != Leader)
                    return new CityClaimResult(CityClaimStatus.NotLeader, 0, null);
                if (_plots.Values.Any(p => p.OrganizationId == organizationId))
                    return new CityClaimResult(CityClaimStatus.OrganizationOwnsCity, 0, null);
                CityPlotState plot = Get((playfieldId, controllerIndex));
                if (plot.IsOwned)
                    return new CityClaimResult(CityClaimStatus.AlreadyOwned, 0, null);
                if (_bank < price)
                    return new CityClaimResult(CityClaimStatus.NotEnoughInBank, 0, null, _bank);
                Bank = _bank - price;
                CityPlotState bought = With(plot, org: organizationId, ownership: plot.OwnershipId + 1, pending: false,
                    bill: _now + billingPeriod, empty: _now, houses: []);
                _plots[bought.Key] = bought;
                return new CityClaimResult(CityClaimStatus.Claimed, bought.OwnershipId, bought, _bank);
            }
        }

        public CityWriteResult ReserveHouse(CityControllerDefinition controller, CityCatalog cities, int organizationId, int characterId,
            HouseTemplateDefinition template, int tileX, int tileZ, int rotation, int itemLowId, int itemHighId, int itemQuality,
            CityManagePermission canManage)
        {
            lock (_sync)
            {
                CityPlotState plot = Get((controller.PlayfieldId, controller.Index));
                if (plot.OrganizationId != organizationId || plot.ClaimPending)
                    return CityWriteResult.Fail(CityWriteStatus.NotOwner);
                if (!Manages(organizationId, characterId))
                    return CityWriteResult.Fail(CityWriteStatus.NoPermission);
                if (RefuseHouses)
                    return CityWriteResult.Fail(CityWriteStatus.Refused, BuildRefusal.Overlaps);
                Reservations++;
                BuildRefusal refusal = CityPlacement.Check(controller, template, tileX, tileZ, rotation, plot.Houses,
                    id => cities.TryGetTemplate(id, out HouseTemplateDefinition t) ? t : null, cities.Rules.MaxHousesPerPlot, false);
                if (refusal != BuildRefusal.None)
                    return CityWriteResult.Fail(CityWriteStatus.Refused, refusal);
                var house = new CityHouse(++_nextHouse, template.Id, tileX, tileZ, rotation, characterId, true, _now, null, itemLowId, itemHighId, itemQuality);
                CityPlotState next = With(plot, houses: plot.Houses.Append(house).ToArray());
                _plots[next.Key] = next;
                return new CityWriteResult(CityWriteStatus.Done, BuildRefusal.None, house.HouseId, next);
            }
        }

        public bool ConfirmHouse(int playfieldId, int controllerIndex, long houseId, int organizationId, bool headquarters)
        {
            lock (_sync)
            {
                CityPlotState plot = Get((playfieldId, controllerIndex));
                CityHouse? house = plot.Houses.FirstOrDefault(h => h.HouseId == houseId);
                if (plot.OrganizationId != organizationId || house == null)
                    return false;
                if (house.Pending)
                    _plots[plot.Key] = With(plot, clearEmpty: true, hq: headquarters ? plot.HeadquartersBuiltAtUtc ?? _now : null,
                        houses: plot.Houses.Select(h => h.HouseId == houseId ? h with { Pending = false } : h).ToArray());
                return true;
            }
        }

        public CityPlotState AbandonHouse(int playfieldId, int controllerIndex, long houseId)
        {
            lock (_sync)
            {
                CityPlotState plot = Get((playfieldId, controllerIndex));
                _plots[plot.Key] = plot = With(plot, houses: plot.Houses.Where(h => !(h.HouseId == houseId && h.Pending)).ToArray());
                return plot;
            }
        }

        public CityWriteResult StartDemolish(CityControllerDefinition controller, CityCatalog cities, int organizationId, int characterId,
            int tileX, int tileZ, CityManagePermission canManage)
        {
            lock (_sync)
            {
                CityPlotState plot = Get((controller.PlayfieldId, controller.Index));
                if (plot.OrganizationId != organizationId || !Manages(organizationId, characterId))
                    return CityWriteResult.Fail(CityWriteStatus.NoPermission);
                CityHouse? house = CityPlacement.HouseAt(plot.Houses, tileX, tileZ);
                if (house == null || house.Pending || house.DemolishAtUtc != null)
                    return CityWriteResult.Fail(CityWriteStatus.NoHouse);
                DateTime at = _now + cities.Rules.Demolish;
                bool hq = cities.TryGetTemplate(house.TemplateId, out HouseTemplateDefinition t) && t.Type == HouseType.Headquarters;
                CityPlotState next = With(plot, houses: plot.Houses
                    .Select(h => (hq || h.HouseId == house.HouseId) && h.DemolishAtUtc == null ? h with { DemolishAtUtc = at } : h).ToArray());
                _plots[next.Key] = next;
                return new CityWriteResult(CityWriteStatus.Done, BuildRefusal.None, house.HouseId, next);
            }
        }

        internal int Toggles;

        /// <summary>The MySQL store's checks, in its order, under the district's lock.</summary>
        public CityWriteResult ToggleCloak(CityControllerDefinition controller, CityCatalog cities, int organizationId, int characterId,
            CityManagePermission canManage)
        {
            lock (_sync)
            {
                CityPlotState plot = Get((controller.PlayfieldId, controller.Index));
                if (plot.OrganizationId != organizationId || plot.ClaimPending)
                    return CityWriteResult.Fail(CityWriteStatus.NotOwner);
                if (!Manages(organizationId, characterId))
                    return CityWriteResult.Fail(CityWriteStatus.NoPermission);
                if (!plot.Houses.Any(h => h.Standing && cities.TryGetTemplate(h.TemplateId, out HouseTemplateDefinition t)
                        && CityPlacement.IsCloakingDevice(t.Type)))
                    return CityWriteResult.Fail(CityWriteStatus.NoCloakingDevice);
                if (plot.CloakToggledAtUtc is { } toggled && toggled + cities.Rules.CloakToggleCooldown > _now)
                    return CityWriteResult.Fail(CityWriteStatus.CloakCoolingDown);
                if (plot.CloakState != 0 && plot.ControllerCharge < cities.Rules.Raid.MinCharge)
                    return CityWriteResult.Fail(CityWriteStatus.ChargeTooLow);
                Toggles++;
                CityPlotState next = With(plot, cloak: plot.CloakState != 0 ? 0 : 1, cloakAt: _now);
                _plots[next.Key] = next;
                return new CityWriteResult(CityWriteStatus.Done, BuildRefusal.None, 0, next);
            }
        }

        /// <summary>
        /// The district gets a standing cloaking device, the cloak <paramref name="cloak"/> and the charge
        /// <paramref name="charge"/>, as stored; this instance's cache is not told (another instance, or a drain, wrote it).
        /// </summary>
        internal void StoreCloak(int pf, int idx, int cloak, float charge)
        {
            lock (_sync)
            {
                CityPlotState s = Get((pf, idx));
                IReadOnlyList<CityHouse> houses = s.Houses.Any(h => h.TemplateId == CloakTemplate)
                    ? s.Houses
                    : s.Houses.Append(new CityHouse(++_nextHouse, CloakTemplate, 30, 30, 0, BuyerId, false, _now, null, 0, 0, 1)).ToArray();
                _plots[(pf, idx)] = new CityPlotState(s.PlayfieldId, s.ControllerIndex, s.OrganizationId, s.OrganizationName, s.OwnershipId,
                    s.ClaimPending, s.PurchasedBy, s.PurchasedAtUtc, s.NextBillAtUtc, s.UpkeepWarnedForUtc, s.EmptySinceUtc,
                    s.HeadquartersBuiltAtUtc, cloak, null, charge, s.LockoutOrganizationId, s.LockoutUntilUtc, s.Version + 1, houses);
            }
        }

        public CityPlotState? SetCloak(int playfieldId, int controllerIndex, int cloakState)
        {
            lock (_sync)
            {
                CityPlotState plot = Get((playfieldId, controllerIndex));
                if (!plot.IsActive)
                    return null;
                CityPlotState next = new(plot.PlayfieldId, plot.ControllerIndex, plot.OrganizationId, plot.OrganizationName, plot.OwnershipId,
                    plot.ClaimPending, plot.PurchasedBy, plot.PurchasedAtUtc, plot.NextBillAtUtc, plot.UpkeepWarnedForUtc, plot.EmptySinceUtc,
                    plot.HeadquartersBuiltAtUtc, cloakState != 0 ? 1 : 0, null, plot.ControllerCharge, plot.LockoutOrganizationId,
                    plot.LockoutUntilUtc, plot.Version + 1, plot.Houses);
                _plots[next.Key] = next;
                return next;
            }
        }

        public CityPlotState? ReleasePlot(int playfieldId, int controllerIndex, long ownershipId)
        {
            lock (_sync)
            {
                CityPlotState plot = Get((playfieldId, controllerIndex));
                if (!plot.IsOwned || plot.OwnershipId != ownershipId)
                    return null;
                return _plots[plot.Key] = With(plot, release: true);
            }
        }

        /// <summary>A player toggled the cloak at <paramref name="at"/>: the cooldown a GM's cloak clears.</summary>
        internal void CloakToggledAt(int pf, int idx, DateTime at)
        {
            lock (_sync)
                _plots[(pf, idx)] = With(Get((pf, idx)), cloak: 1, cloakAt: at);
        }

        /// <summary>Every charge adjustment asked of the store, in order.</summary>
        internal readonly List<float> Charges = new();
        internal readonly List<(int PlayfieldId, int Index, float Delta)> ChargedPlots = new();

        public CityPlotState? AdjustCharge(int playfieldId, int controllerIndex, float delta)
        {
            lock (_sync)
            {
                Charges.Add(delta);
                ChargedPlots.Add((playfieldId, controllerIndex, delta));
            }
            return null;
        }

        public IReadOnlyList<(int PlayfieldId, int ControllerIndex)> DuePlots(CityRules cityRules)
        {
            lock (_sync)
                return _plots.Values.Where(p => p.IsOwned).Select(p => p.Key).ToArray();
        }

        public (IReadOnlyList<CityDueEvent> Events, CityPlotState State) ProcessDue(CityControllerDefinition controller, CityCatalog cities)
        {
            lock (_sync)
            {
                var events = new List<CityDueEvent>();
                CityPlotState plot = Get((controller.PlayfieldId, controller.Index));
                if (!plot.IsActive)
                    return (events, plot);
                CityHouse[] remaining = plot.Houses.Where(h => h.DemolishAtUtc is not { } at || at > _now).ToArray();
                if (remaining.Length != plot.Houses.Count)
                    _plots[plot.Key] = plot = With(plot, houses: remaining, empty: remaining.Length == 0 ? _now : null);
                if (plot.NextBillAtUtc is { } bill && bill <= _now)
                {
                    long upkeep = plot.Upkeep(cities, controller);
                    if (Bank >= upkeep)
                    {
                        Bank -= upkeep;
                        _plots[plot.Key] = plot = With(plot, bill: bill + cities.Rules.BillingPeriod);
                        events.Add(new CityDueEvent(CityDueEventKind.UpkeepPaid, plot.OrganizationId!.Value, upkeep, Bank, 30, 0));
                    }
                    else
                    {
                        events.Add(new CityDueEvent(CityDueEventKind.DemolishedForUpkeep, plot.OrganizationId!.Value, upkeep, Bank, 0, 0));
                        _plots[plot.Key] = plot = With(plot, release: true);
                    }
                }

                return (events, plot);
            }
        }
    }

    /// <summary>The character rows the payment's SyncStats stores, by character.</summary>
    sealed class Characters : ICharacterRepository
    {
        internal readonly ConcurrentDictionary<int, long> Stored = new();

        public bool SaveOnlineCheckpoint(int characterId, CharacterRecord? location, IReadOnlyList<StatRecord> stats)
        {
            foreach (StatRecord stat in stats)
                if (stat.StatId == (int)CharacterStat.Cash)
                    Stored[characterId] = stat.StatValue;
            return true;
        }

        public CharacterRecord? GetById(int characterId) => throw new NotSupportedException();
        public void SetOnline(int characterId) => throw new NotSupportedException();
        public void SetOffline(int characterId) => throw new NotSupportedException();
        public void SaveLocation(CharacterRecord character, int online) => throw new NotSupportedException();
        public void SaveSnapshot(CharacterRecord character, int online, IReadOnlyList<StatRecord> stats) => throw new NotSupportedException();
    }

    sealed class Logger : IZoneLogger
    {
        readonly object _sync = new();
        string _problems = string.Empty;

        internal string Problems { get { lock (_sync) return _problems; } }

        internal void Reset() { lock (_sync) _problems = string.Empty; }

        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { lock (_sync) _problems += "WARN " + message + Environment.NewLine; }
        public void Error(string message) { lock (_sync) _problems += "ERROR " + message + Environment.NewLine; }
        public void Error(Exception exception, string message) { lock (_sync) _problems += "ERROR " + message + " " + exception + Environment.NewLine; }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        internal readonly List<MessageBody> Sent = [];

        /// <summary>What was sent already encoded.</summary>
        internal readonly List<byte[]> Packets = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(ZoneEngine_New.Core.Playfield.Playfield destination, Vector3 landing) => false;
        internal readonly List<(ZoneEngine_New.Core.Playfield.Playfield World, Vector3 Landing, AORebirth.Core.Vector.Quaternion Heading)> Transfers = [];
        public bool TransferToPlayfield(ZoneEngine_New.Core.Playfield.Playfield destination, Vector3 landing, AORebirth.Core.Vector.Quaternion heading)
        {
            lock (Transfers) Transfers.Add((destination, landing, heading));
            return true;
        }
        public void SendSamePlayfieldRespawnTeleport(Vector3 landing) { }
        public void Send(byte[] packet) { lock (Packets) Packets.Add(packet); }
        public void Send(MessageBody body) { lock (Sent) Sent.Add(body); }
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    /// <summary>Records the inventory batches; every row an item retire writes is counted.</summary>
    sealed class Persistence : ICharacterCoalesceCommit, IInventoryMutationPersistence, ITradePersistence
    {
        readonly List<InventoryMutationBatch> _batches = [];

        internal int Retired(int instanceId)
        {
            lock (_batches)
                return _batches.SelectMany(b => b.Locations).Count(l => l.InstanceId == instanceId && l.ContainerType == (int)IdentityType.None);
        }

        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }

        /// <summary>A batch the database refuses outright: a terminal failure that quarantines the character.</summary>
        internal Func<InventoryMutationBatch, bool>? Refuse;

        public void Persist(InventoryMutationBatch batch)
        {
            if (Refuse?.Invoke(batch) == true)
                throw new InvalidOperationException("The database refused the batch.");
            lock (_batches) _batches.Add(batch);
        }

        public void Persist(TradePersistenceBatch batch) { }
    }

    sealed class Items : IItemBuilder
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

        /// <summary>Templates a test gives real events (a tower's PersonalModifier); any other id builds a blank one.</summary>
        internal readonly ConcurrentDictionary<int, ItemTemplate> Defined = new();

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality)
            => Defined.TryGetValue(lowId, out ItemTemplate? defined) ? defined : new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Templates : IItemTemplateCatalog
    {
        internal readonly ConcurrentDictionary<int, ItemTemplate> Known = new();

        public bool TryGet(int aoid, out ItemTemplate template) => Known.TryGetValue(aoid, out template!);

        public ItemTemplate Require(int aoid) => throw new KeyNotFoundException(aoid.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 800000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }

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
