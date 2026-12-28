namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Chat;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.LandControl;
using ZoneEngine_New.Core.Organizations;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Trade;

using LandControlSite = ZoneEngine_New.Core.LandControl.LandControlSite;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Notum Wars land control on the player's path: the retail gas cycle and attack penalty, the tower build rules, and
/// planting a tower or installing a contract through <see cref="LandControlService"/> exactly as the engine runs it (the
/// tick, the site's queue, the planter's write-behind lane) against an in-memory store with the MySQL store's rules. They
/// fail if a tower item or an advantage could be spent twice, lost, or taken for a refused request.
/// </summary>
public sealed partial class CityPlotTests
{
    const int LcPlayfield = 505;
    const int LcSite = 1;
    const int LcOrganization = 5151;
    const int LcLeaderId = 62001;
    const int LcMemberId = 62002;
    const int ControllerItem = 202929;
    const int TurretItem = 203044;
    const int ContractItem = 201766;

    static readonly LandControlRules LcRules = new();

    static LandControlSite TestSite(SiteTiming timing = SiteTiming.StaticEurope) => new()
    {
        PlayfieldId = LcPlayfield, Site = LcSite, Name = "Test Field", District = "Test Field", MinLevel = 10, MaxLevel = 300,
        CentreX = 100, CentreZ = 100, Timing = timing, Enabled = true,
    };

    static DateTime Utc(int day, int hour, int minute, int second) => new(2026, 12, day, hour, minute, second, DateTimeKind.Utc);

    // ------------------------------------------------------------------------------------------------ gas

    [TestMethod]
    public void AnEuropeSiteIs75PercentFromTwentyHundredOnItsPlantMinuteThen25Then5()
    {
        DateTime planted = Utc(1, 13, 27, 45);
        // The cycle starts at 20:27:45 UTC every day: 18 hours at 75%, 5 at 25%, 1 at 5%.
        Assert.AreEqual(FightMode.Organization, GasSchedule.RegularMode(planted, SiteTiming.StaticEurope, Utc(2, 20, 0, 0), LcRules));
        Assert.AreEqual(FightMode.Normal, GasSchedule.RegularMode(planted, SiteTiming.StaticEurope, Utc(2, 20, 27, 45), LcRules));
        Assert.AreEqual(FightMode.Normal, GasSchedule.RegularMode(planted, SiteTiming.StaticEurope, Utc(3, 14, 27, 44), LcRules));
        Assert.AreEqual(FightMode.Side, GasSchedule.RegularMode(planted, SiteTiming.StaticEurope, Utc(3, 14, 27, 45), LcRules));
        Assert.AreEqual(FightMode.Side, GasSchedule.RegularMode(planted, SiteTiming.StaticEurope, Utc(3, 19, 27, 44), LcRules));
        Assert.AreEqual(FightMode.Organization, GasSchedule.RegularMode(planted, SiteTiming.StaticEurope, Utc(3, 19, 27, 45), LcRules));
        Assert.AreEqual(Utc(3, 14, 27, 45), GasSchedule.NextRegularChange(planted, SiteTiming.StaticEurope, Utc(3, 9, 0, 0), LcRules));
    }

    [TestMethod]
    public void AnUsSiteStartsAtFourAndADynamicSiteAtItsPlantTime()
    {
        DateTime planted = Utc(1, 13, 27, 45);
        Assert.AreEqual(4 * 3600 + 27 * 60 + 45, GasSchedule.CycleStartSecondOfDay(planted, SiteTiming.StaticUS, LcRules));
        Assert.AreEqual(13 * 3600 + 27 * 60 + 45, GasSchedule.CycleStartSecondOfDay(planted, SiteTiming.Dynamic, LcRules));
        // A dynamic site is at 75% the moment it is planted, and for 18 hours.
        Assert.AreEqual(FightMode.Normal, GasSchedule.RegularMode(planted, SiteTiming.Dynamic, planted, LcRules));
        Assert.AreEqual(FightMode.Side, GasSchedule.RegularMode(planted, SiteTiming.Dynamic, planted.AddHours(18), LcRules));
    }

    [TestMethod]
    public void TheAttackPenaltyEndsOnTheSitesPlantMinuteOneToTwoHoursAfterTheAttack()
    {
        // The tower bots' worked example: an attack at 20:20:20 keeps a site planted at 18:15:25 hot until 22:15:25 and one
        // planted at 07:52:11 until 21:52:11.
        DateTime attack = Utc(5, 20, 20, 20);
        Assert.AreEqual(Utc(5, 22, 15, 25), GasSchedule.PenaltyEnd(Utc(1, 18, 15, 25), attack, LcRules));
        Assert.AreEqual(Utc(5, 21, 52, 11), GasSchedule.PenaltyEnd(Utc(1, 7, 52, 11), attack, LcRules));
        // While it runs, a site at 75% shows 25%; one already lower keeps its own gas.
        DateTime planted = Utc(1, 7, 52, 11);
        DateTime during = Utc(5, 21, 0, 0);
        Assert.AreEqual(FightMode.Normal, GasSchedule.RegularMode(planted, SiteTiming.Dynamic, during, LcRules));
        Assert.AreEqual(FightMode.Side, GasSchedule.Mode(planted, SiteTiming.Dynamic, GasSchedule.PenaltyEnd(planted, attack, LcRules), during, LcRules));
    }

    [TestMethod]
    public void ANewlyPlantedSiteIs25PercentForItsFirstHourWhateverItsCycleSays()
    {
        // Dynamic: the cycle's 75% starts at the plant time, but the first hour shows 25%; the 75% follows to the second.
        DateTime planted = new(2026, 12, 3, 2, 35, 32, 999, DateTimeKind.Utc);
        Assert.AreEqual(FightMode.Side, GasSchedule.Mode(planted, SiteTiming.Dynamic, null, planted, LcRules));
        Assert.AreEqual(FightMode.Side, GasSchedule.Mode(planted, SiteTiming.Dynamic, null, Utc(3, 3, 35, 31), LcRules));
        Assert.AreEqual(FightMode.Normal, GasSchedule.Mode(planted, SiteTiming.Dynamic, null, Utc(3, 3, 35, 32), LcRules));
        Assert.AreEqual(Utc(3, 3, 35, 32), GasSchedule.NextChange(planted, SiteTiming.Dynamic, null, Utc(3, 3, 0, 0), LcRules));
        // And the regular cycle after it: 75% until 18 hours after the plant time.
        Assert.AreEqual(Utc(3, 20, 35, 32), GasSchedule.NextChange(planted, SiteTiming.Dynamic, null, Utc(3, 3, 35, 32), LcRules));

        // Europe, planted at 19:50 inside its 5% hour (its 75% starts 20:50:00): 25% for the hour, not 5%.
        DateTime europe = Utc(1, 19, 50, 0);
        Assert.AreEqual(FightMode.Organization, GasSchedule.RegularMode(europe, SiteTiming.StaticEurope, europe, LcRules));
        Assert.AreEqual(FightMode.Side, GasSchedule.Mode(europe, SiteTiming.StaticEurope, null, europe, LcRules));
        Assert.AreEqual(FightMode.Side, GasSchedule.Mode(europe, SiteTiming.StaticEurope, null, Utc(1, 20, 30, 0), LcRules));
        Assert.AreEqual(FightMode.Normal, GasSchedule.Mode(europe, SiteTiming.StaticEurope, null, Utc(1, 20, 50, 0), LcRules));
        Assert.AreEqual(Utc(1, 20, 50, 0), GasSchedule.NextChange(europe, SiteTiming.StaticEurope, null, Utc(1, 20, 0, 0), LcRules));

        // Planted at 15:00 inside its own 25% (from 14:00): the hour ends at 25% still, so the next change is the cycle's 5%.
        DateTime side = Utc(1, 15, 0, 0);
        Assert.AreEqual(Utc(1, 19, 0, 0), GasSchedule.NextChange(side, SiteTiming.StaticEurope, null, Utc(1, 15, 30, 0), LcRules));

        // An attack during the plant hour keeps it at 25% to the penalty's end.
        DateTime penaltyEnd = GasSchedule.PenaltyEnd(planted, Utc(3, 3, 0, 0), LcRules);
        Assert.AreEqual(Utc(3, 4, 35, 32), penaltyEnd);
        Assert.AreEqual(FightMode.Side, GasSchedule.Mode(planted, SiteTiming.Dynamic, penaltyEnd, Utc(3, 4, 0, 0), LcRules));
        Assert.AreEqual(penaltyEnd, GasSchedule.NextChange(planted, SiteTiming.Dynamic, penaltyEnd, Utc(3, 3, 10, 0), LcRules));
    }

    // ------------------------------------------------------------------------------------------------ build rules

    [TestMethod]
    public void TheBuildRulesHoldTheRetailLimits()
    {
        LandControlSite site = TestSite();
        DateTime now = Utc(5, 12, 0, 0);
        string Family(int id) => id == ControllerItem ? "Control Tower - Neutral" : id == TurretItem ? "Simple Missile Turret" : "Other " + id;
        TowerPlacementRequest Controller(int level = 200, bool rank = true, int ql = 150)
            => new(LcLeaderId, level, 0, LcOrganization, rank, TowerTypes.Controller, ControllerItem, ControllerItem, ql, Family(ControllerItem), 100, 10, 100);
        var empty = new LandControlSiteState(LcPlayfield, LcSite);

        Assert.AreEqual(TowerBuildRefusal.None, TowerPlacement.Check(Controller(), site, empty, [], [], Family, LcRules, now));
        Assert.IsTrue(TowerPlacement.Check(Controller(rank: false), site, empty, [], [], Family, LcRules, now).HasFlag(TowerBuildRefusal.RankTooLow));
        Assert.IsFalse(TowerPlacement.Check(Controller(level: 14), site, empty, [], [], Family, LcRules, now).HasFlag(TowerBuildRefusal.PersonalLimit),
            "a control tower is not held to the personal tower limit");
        Assert.IsTrue(TowerPlacement.Check(Controller(ql: 5), site, empty, [], [], Family, LcRules, now).HasFlag(TowerBuildRefusal.ControllerLevel));

        // Five sites held, or one of the same field type: refused.
        var held = Enumerable.Range(2, 5).Select(i => Planted(i, 150, DateTime.UtcNow.AddDays(-1), [])).ToArray();
        Assert.IsTrue(TowerPlacement.Check(Controller(), site, empty, held, [], Family, LcRules, now).HasFlag(TowerBuildRefusal.ControllerLimit));
        Assert.IsTrue(TowerPlacement.Check(Controller(ql: 140), site, empty, [Planted(9, 150, now.AddDays(-1), [])], [], Family, LcRules, now)
            .HasFlag(TowerBuildRefusal.ControllerTypeLimit), "QL 140 and 150 are both type IV");

        // Lost 30 minutes ago: anyone may plant again (20 minutes), its loser not yet (1 hour).
        var lost = new LandControlSiteState(LcPlayfield, LcSite) { LostAtUtc = now.AddMinutes(-30), LoserOrganizationId = LcOrganization };
        Assert.IsTrue(TowerPlacement.Check(Controller(), site, lost, [], [], Family, LcRules, now).HasFlag(TowerBuildRefusal.ReplantDelay));
        TowerPlacementRequest other = Controller() with { OrganizationId = LcOrganization + 1 };
        Assert.AreEqual(TowerBuildRefusal.None, TowerPlacement.Check(other, site, lost, [], [], Family, LcRules, now));
        var justLost = new LandControlSiteState(LcPlayfield, LcSite) { LostAtUtc = now.AddMinutes(-10), LoserOrganizationId = LcOrganization };
        Assert.IsTrue(TowerPlacement.Check(other, site, justLost, [], [], Family, LcRules, now).HasFlag(TowerBuildRefusal.ReplantDelay));

        // Towers: the organization's controller must stand; one of each kind per character; not on top of another tower.
        LandControlTower controller = new(1, TowerTypes.Controller, ControllerItem, ControllerItem, 150, 100, 10, 100, LcLeaderId, false, now.AddDays(-1));
        LandControlSiteState owned = Planted(LcSite, 150, now.AddDays(-1), [controller]);
        TowerPlacementRequest turret = new(LcMemberId, 200, 0, LcOrganization, false, TowerTypes.Turret, TurretItem, TurretItem, 150, Family(TurretItem), 130, 10, 100);
        Assert.AreEqual(TowerBuildRefusal.None, TowerPlacement.Check(turret, site, owned, [], [], Family, LcRules, now), "any member plants a turret");
        Assert.IsTrue(TowerPlacement.Check(turret, site, empty, [], [], Family, LcRules, now).HasFlag(TowerBuildRefusal.NoController));
        Assert.IsTrue(TowerPlacement.Check(turret with { OrganizationId = 9 }, site, owned, [], [], Family, LcRules, now)
            .HasFlag(TowerBuildRefusal.OtherOrganization));
        Assert.IsTrue(TowerPlacement.Check(turret with { X = 105 }, site, owned, [], [], Family, LcRules, now).HasFlag(TowerBuildRefusal.TooClose));
        LandControlTower mine = new(2, TowerTypes.Turret, TurretItem, TurretItem, 150, 160, 10, 100, LcMemberId, false, now);
        Assert.IsTrue(TowerPlacement.Check(turret, site, owned, [], [mine], Family, LcRules, now).HasFlag(TowerBuildRefusal.UniqueTower));
    }

    [TestMethod]
    public void AControlTowerDoesNotCountTowardThePersonalTowerLimit()
    {
        LandControlSite site = TestSite();
        DateTime now = Utc(5, 12, 0, 0);
        string Family(int id) => id == ControllerItem ? "Control Tower - Neutral" : id == TurretItem ? "Simple Missile Turret" : "Other " + id;
        LandControlTower controller = new(1, TowerTypes.Controller, ControllerItem, ControllerItem, 150, 100, 10, 100, LcMemberId, false, now.AddDays(-1));
        LandControlSiteState owned = Planted(LcSite, 150, now.AddDays(-1), [controller]);

        // Level 15 settles one permanent tower: the controller the planter already owns leaves that one free.
        TowerPlacementRequest turret = new(LcMemberId, 15, 0, LcOrganization, false, TowerTypes.Turret, TurretItem, TurretItem, 150, Family(TurretItem), 130, 10, 100);
        Assert.AreEqual(TowerBuildRefusal.None, TowerPlacement.Check(turret, site, owned, [], [controller], Family, LcRules, now));

        // One permanent tower already owned: the next is refused, the controller beside it or not.
        LandControlTower other = new(2, TowerTypes.Turret, 999001, 999001, 150, 160, 10, 100, LcMemberId, false, now);
        Assert.IsTrue(TowerPlacement.Check(turret, site, owned, [], [controller, other], Family, LcRules, now).HasFlag(TowerBuildRefusal.PersonalLimit));
        Assert.IsTrue(TowerPlacement.Check(turret, site, owned, [], [other], Family, LcRules, now).HasFlag(TowerBuildRefusal.PersonalLimit));

        // Owning the limit in permanent towers does not keep a member from planting a controller.
        TowerPlacementRequest planting = new(LcMemberId, 15, 0, LcOrganization, true, TowerTypes.Controller, ControllerItem, ControllerItem, 150, Family(ControllerItem), 100, 10, 100);
        var empty = new LandControlSiteState(LcPlayfield, LcSite);
        Assert.IsFalse(TowerPlacement.Check(planting, site, empty, [], [other], Family, LcRules, now).HasFlag(TowerBuildRefusal.PersonalLimit));
    }

    static LandControlSiteState Planted(int site, int quality, DateTime planted, IReadOnlyList<LandControlTower> towers, long version = 0)
        => new(LcPlayfield, site)
    {
        Version = version,
        OrganizationId = LcOrganization, OrganizationName = "Notum Holders", ControllerQuality = quality, PlantedAtUtc = planted,
        Towers = towers.Count > 0 ? towers
            : [new(site * 100, TowerTypes.Controller, ControllerItem, ControllerItem, quality, 100, 10, 100, LcLeaderId, false, planted)],
    };

    // ------------------------------------------------------------------------------------------------ planting

    [TestMethod]
    public void PlantingAControllerTakesItsItemOnceAndClaimsTheSite()
    {
        using var rig = new LandRig();
        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
        Identity slot = rig.SlotOf(rig.Leader, controller);
        // The same item used twice, as a replayed or doubled request.
        rig.OnTick(() =>
        {
            Assert.IsTrue(rig.LandControl.Plant(rig.Leader, controller, slot));
            rig.LandControl.Plant(rig.Leader, controller, slot);
        });
        rig.Settle();

        LandControlSiteState site = rig.Store.Load(LcPlayfield, LcSite);
        Assert.AreEqual(LcOrganization, site.OrganizationId);
        Assert.IsTrue(site.IsPlanted, "the controller stands once its item is taken");
        Assert.AreEqual(1, site.Towers.Count, "one controller from one item");
        Assert.AreEqual(150, site.ControllerQuality);
        Assert.IsFalse(rig.Leader.Inventory.Inventory.Content.Values.Any(i => i.InstanceId == controller.InstanceId), "the item is gone from memory");
        Assert.AreEqual(1, rig.Persistence.Retired(controller.InstanceId), "and retired in storage once");
        Assert.AreEqual(0, rig.LandControl.RequestsInFlight(rig.Leader));
        Assert.AreEqual(0, rig.LandControl.TickStepsWaiting);
        Assert.AreEqual(LcOrganization, rig.LandControl.CachedSite(LcPlayfield, LcSite).OrganizationId, "the cache follows the store");
    }

    [TestMethod]
    public void UsingAControllerItemOnAnEnginePlayfieldPlantsIt()
    {
        // Live: "Control Tower - Clan" refused every use with "check the requirements" because the playfield's own
        // services lacked the land control service, so its OnUse LandControlCreate never reached Plant.
        using var rig = new LandRig(engineServices: true);
        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
        Identity slot = rig.SlotOf(rig.Leader, controller);
        rig.OnTick(() => Assert.IsTrue(
            controller.ExecuteUse(rig.Leader, slot, Fake<IInventoryRepository>(), new Items()),
            "the tower item's use reaches land control"));
        rig.Settle();

        LandControlSiteState site = rig.Store.Load(LcPlayfield, LcSite);
        Assert.AreEqual(LcOrganization, site.OrganizationId);
        Assert.IsTrue(site.IsPlanted);
        Assert.AreEqual(1, site.Towers.Count, "one controller from one item");
        Assert.IsFalse(rig.Leader.Inventory.Inventory.Content.Values.Any(i => i.InstanceId == controller.InstanceId), "the item is gone from memory");
        Assert.AreEqual(1, rig.Persistence.Retired(controller.InstanceId), "and retired in storage once");
    }

    [TestMethod]
    public void AControllerItemMovedBeforeItIsTakenGivesTheSiteUpAndIsKept()
    {
        using var rig = new LandRig();
        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
        Identity slot = rig.SlotOf(rig.Leader, controller);
        rig.OnTick(() => rig.LandControl.Plant(rig.Leader, controller, slot));
        rig.LandControl.WhenIdle().Wait();
        // Reserved; before the planter's tick takes it, the item is locked (in a trade, a bag move).
        rig.OnTick(() => controller.Locked = true);
        rig.Settle();
        Assert.IsTrue(rig.Leader.Inventory.Inventory.Content.Values.Contains(controller), "the item is kept");
        Assert.AreEqual(0, rig.Persistence.Retired(controller.InstanceId));
        Assert.IsFalse(rig.Store.Load(LcPlayfield, LcSite).IsOwned, "the pending controller frees the site");
    }

    [TestMethod]
    public void OnlyTheTopRanksPlantAControllerAndAnyMemberPlantsATowerOnIt()
    {
        using var rig = new LandRig();
        Item memberController = rig.GiveTower(rig.Member, ControllerItem, TowerTypes.Controller, 150);
        rig.OnTick(() => Assert.IsFalse(rig.LandControl.Plant(rig.Member, memberController, rig.SlotOf(rig.Member, memberController))));
        rig.Settle();
        Assert.IsFalse(rig.Store.Load(LcPlayfield, LcSite).IsOwned, "the lowest rank plants no controller");
        Assert.AreEqual(0, rig.Persistence.Retired(memberController.InstanceId), "and keeps the item");

        Item turret = rig.GiveTower(rig.Member, TurretItem, TowerTypes.Turret, 150);
        rig.OnTick(() => Assert.IsFalse(rig.LandControl.Plant(rig.Member, turret, rig.SlotOf(rig.Member, turret)), "no controller here yet"));

        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
        rig.OnTick(() => rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller)));
        rig.Settle();
        rig.Member.Position = new Vector3(140, 10, 100);
        rig.OnTick(() => Assert.IsTrue(rig.LandControl.Plant(rig.Member, turret, rig.SlotOf(rig.Member, turret))));
        rig.Settle();
        LandControlSiteState site = rig.Store.Load(LcPlayfield, LcSite);
        Assert.AreEqual(2, site.StandingTowers.Count(), "the controller and the member's turret");
        Assert.AreEqual(1, rig.Persistence.Retired(turret.InstanceId));
        Assert.AreEqual(1, rig.LandControl.TowersOf(LcMemberId).Count);
    }

    [TestMethod]
    public void AFourthConductorOfAnyKindIsRefusedWhereThreeOverlapAndKeepsItsItem()
    {
        // Bug #1225: retail lets three towers of one type overlap ("overlaps with 3 other effects"), whatever their names;
        // conductors of five different kinds stood in one cluster.
        const int Conductor = 203018;
        using var rig = new LandRig();
        rig.Templates.Known[Conductor] = new ItemTemplate
        {
            Id = Conductor, Name = "Guardian Conductor of Transfer", Stats = { [CharacterStat.NpcHash] = 1196770127 },
        };
        DateTime planted = DateTime.UtcNow.AddDays(-1);
        LandControlTower Standing(long id, int type, int item, float x, bool pending = false)
            => new(id, type, item, item, 150, x, 10, 100, LcLeaderId, pending, planted);
        LandControlTower controller = new(100, TowerTypes.Controller, ControllerItem, ControllerItem, 150, 100, 10, 100, LcLeaderId, false, planted);
        rig.Store.Put(Planted(LcSite, 150, planted,
        [
            controller,
            Standing(101, TowerTypes.Conductor, 999001, 120),
            Standing(102, TowerTypes.Conductor, 999002, 140),
            Standing(103, TowerTypes.Conductor, 999003, 160, pending: true),
        ], version: 50));
        rig.LandControl.SyncNow();
        rig.Settle();

        Item conductor = rig.GiveTower(rig.Member, Conductor, TowerTypes.Conductor, 150);
        rig.Member.Position = new Vector3(180, 10, 100);
        rig.OnTick(() => Assert.IsFalse(rig.LandControl.Plant(rig.Member, conductor, rig.SlotOf(rig.Member, conductor)),
            "three conductors overlap here already, one still being planted"));
        rig.Settle();
        Assert.AreEqual(4, rig.Store.Load(LcPlayfield, LcSite).Towers.Count, "nothing was planted");
        Assert.AreEqual(0, rig.Persistence.Retired(conductor.InstanceId), "and the item is kept");
        Assert.IsTrue(rig.Member.Inventory.Inventory.Content.Values.Contains(conductor));

        // Another type counts on its own: a turret goes up in the same spot.
        Item turret = rig.GiveTower(rig.Member, TurretItem, TowerTypes.Turret, 150);
        rig.OnTick(() => Assert.IsTrue(rig.LandControl.Plant(rig.Member, turret, rig.SlotOf(rig.Member, turret))));
        rig.Settle();
        Assert.AreEqual(1, rig.Persistence.Retired(turret.InstanceId));

        // Out of reach of one of the three (80 m, two 40 m effects), the conductor goes up.
        rig.Member.Position = new Vector3(201, 10, 100);
        rig.OnTick(() => Assert.IsTrue(rig.LandControl.Plant(rig.Member, conductor, rig.SlotOf(rig.Member, conductor))));
        rig.Settle();
        Assert.AreEqual(1, rig.Persistence.Retired(conductor.InstanceId), "taken once");
        Assert.AreEqual(6, rig.Store.Load(LcPlayfield, LcSite).Towers.Count);
    }

    [TestMethod]
    public void LosingTheControllerTakesEveryTowerAndTimesTheLoserOut()
    {
        using var rig = new LandRig();
        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
        rig.OnTick(() => rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller)));
        rig.Settle();
        Item turret = rig.GiveTower(rig.Member, TurretItem, TowerTypes.Turret, 150);
        rig.Member.Position = new Vector3(140, 10, 100);
        rig.OnTick(() => rig.LandControl.Plant(rig.Member, turret, rig.SlotOf(rig.Member, turret)));
        rig.Settle();

        LandControlSiteState before = rig.Store.Load(LcPlayfield, LcSite);
        long controllerId = before.Controller!.TowerId;
        TowerDestroyResult result = rig.Store.DestroyTower(LcPlayfield, LcSite, controllerId);
        Assert.IsTrue(result.Destroyed && result.SiteLost);
        Assert.AreEqual(LcOrganization, result.LostOrganizationId);
        Assert.AreEqual(0, result.State.Towers.Count, "every tower falls with the controller");
        Assert.IsFalse(result.State.IsOwned);
        Assert.IsFalse(rig.Store.DestroyTower(LcPlayfield, LcSite, controllerId).Destroyed, "a second kill of the same tower destroys nothing");

        // The loser may not plant again within the hour.
        Item again = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
        rig.LandControl.SyncNow();
        rig.Settle();
        rig.OnTick(() => Assert.IsFalse(rig.LandControl.Plant(rig.Leader, again, rig.SlotOf(rig.Leader, again))));
        rig.Settle();
        Assert.IsFalse(rig.Store.Load(LcPlayfield, LcSite).IsOwned);
        Assert.AreEqual(0, rig.Persistence.Retired(again.InstanceId));
    }

    /// <summary>
    /// EXPLOIT: a planter kicked (or a whole organization disbanded) while the planter was offline kept its towers, their
    /// bonuses and the site, because only the planter's own session ever took them down.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TowersOfAPlanterGoneWhileOfflineComeDown(bool disbanded)
    {
        using var rig = new LandRig();
        const int gone = 62999;
        DateTime planted = DateTime.UtcNow.AddDays(-1);
        LandControlTower Tower(long id, int type, int by) => new(id, type, ControllerItem, ControllerItem, 150, 100 + id, 10, 100, by, false, planted);
        rig.Store.Put(Planted(LcSite, 150, planted, [Tower(1, TowerTypes.Controller, LcLeaderId), Tower(2, TowerTypes.Turret, gone),
            Tower(3, TowerTypes.Turret, LcMemberId)], version: 1));
        if (disbanded)
            rig.Store.Organizations.Clear();

        rig.LandControl.SyncNow();
        rig.Settle();

        LandControlSiteState held = rig.LandControl.CachedSite(LcPlayfield, LcSite);
        Assert.AreEqual(rig.Store.Load(LcPlayfield, LcSite).Version, held.Version, "every zone's copy follows the stored site");
        if (disbanded)
        {
            Assert.IsFalse(held.IsOwned, "nobody holds a disbanded organization's site");
            Assert.AreEqual(0, held.Towers.Count);
        }
        else
        {
            Assert.IsTrue(held.IsOwned);
            CollectionAssert.AreEquivalent(new[] { LcLeaderId, LcMemberId }, held.Towers.Select(t => t.PlantedBy).ToArray(), "members' towers stand");
        }
    }

    /// <summary>A controller in its 5% hour with the shield down, and two attacking organizations on other sides in range.</summary>
    static (TowerNpc Controller, Player Heavy, Player Light) UnderAttack(LandRig rig)
    {
        rig.Store.Put(Planted(LcSite, 200, DateTime.UtcNow.AddHours(-23.5), [], version: 1));
        rig.Store.DisableShield(LcPlayfield, LcSite, LcMemberId);
        rig.LandControl.SyncNow();
        rig.Settle();
        var controller = new TowerNpc(new Identity(IdentityType.SimpleChar, 77002), new Items())
        {
            Service = rig.LandControl, PlayfieldId = LcPlayfield, Site = LcSite, TowerId = LcSite * 100, TowerType = TowerTypes.Controller,
            Quality = 200, Name = "Control Tower", Position = new Vector3(100, 10, 100),
        };
        controller.Stats.Set(CharacterStat.MaxHealth, 1000);
        controller.Stats.Set(CharacterStat.Health, 1000);
        return (controller, rig.Attacker(63001, "Heavy", 7001, "Big Hitters", 1), rig.Attacker(63002, "Light", 7002, "Last Hitters", 2));
    }

    static bool Won(LandRig rig, string organization)
        => rig.ChannelLines.Any(l => l.Type == 10 && l.Id == 2
            && l.Text.Contains("organization " + organization + " attacked", StringComparison.Ordinal) && l.Text.Contains("The attackers won!!", StringComparison.Ordinal));

    [TestMethod]
    public void TheOrganizationThatDidTheMostDamageWinsTheSiteNotTheLastHit()
    {
        using var rig = new LandRig(SiteTiming.Dynamic);
        (TowerNpc controller, Player heavy, Player light) = UnderAttack(rig);

        rig.OnTick(() =>
        {
            Assert.IsFalse(controller.ApplyDamage(heavy, 600, HitType.Normal));
            Assert.IsFalse(controller.ApplyDamage(light, 300, HitType.Normal));
            Assert.IsTrue(controller.ApplyDamage(light, 500, HitType.Normal), "the light hitters land the killing blow");
        });
        rig.Settle();

        Assert.IsFalse(rig.Store.Load(LcPlayfield, LcSite).IsOwned, "the controller's fall loses the site");
        Assert.IsTrue(Won(rig, "Big Hitters"), "600 damage beats the last hitters' 400: " + string.Join(" | ", rig.ChannelLines.Select(l => l.Text)));
        Assert.IsFalse(Won(rig, "Last Hitters"));
        Assert.IsFalse(rig.ChannelLines.Any(l => l.Text.Contains("lost their base", StringComparison.Ordinal)), "a won base is not told as only lost");
    }

    /// <summary>
    /// EXPLOIT: only a playfield with towers works out what towers near a player give and deny, so a player who left one
    /// kept its bonus everywhere until they came to another (and an enemy stayed denied treatment and flight).
    /// </summary>
    [TestMethod]
    public void WhatTowersGiveAndDenyEndsOnLeavingTheirPlayfield()
    {
        using var rig = new LandRig();
        rig.OnTick(() =>
        {
            rig.Member.SetLandControlVicinity([new ItemTemplate { Id = 1 }]);
            rig.Member.SetLandControlHostile([new ItemTemplate { Id = 2 }]);
            rig.Member.TowerPulses = TowerPulse.Treatment | TowerPulse.AntiAircraft;
            rig.LandControl.ClientEntered(rig.Member);
        });

        Assert.AreEqual(0, rig.Member.LandControlVicinity.Count);
        Assert.AreEqual(0, rig.Member.LandControlHostile.Count);
        Assert.AreEqual(TowerPulse.None, rig.Member.TowerPulses);
    }

    [TestMethod]
    public void ATowerSetToZeroHealthCreditsItsTopDamageDealerAndAFullyHealedTowerStartsANewFight()
    {
        using var rig = new LandRig(SiteTiming.Dynamic);
        (TowerNpc controller, Player heavy, Player light) = UnderAttack(rig);

        rig.OnTick(() =>
        {
            Assert.IsFalse(controller.ApplyDamage(heavy, 600, HitType.Normal));
            // Healed back to full: the big hitters' damage belongs to a fight that is over.
            controller.Stats.Set(CharacterStat.Health, 1000, StatDetail.Base, dirty: true);
            Assert.IsFalse(controller.ApplyDamage(light, 100, HitType.Normal));
            // A GM's .set Health 0 (or any function that zeroes it): a death with no killer.
            controller.Stats.Set(CharacterStat.Health, 0, StatDetail.Base, dirty: true);
        });
        rig.Settle();

        Assert.IsTrue(controller.IsDead);
        Assert.IsFalse(rig.Store.Load(LcPlayfield, LcSite).IsOwned);
        Assert.IsTrue(Won(rig, "Last Hitters"), "the only damage of this fight is theirs: " + string.Join(" | ", rig.ChannelLines.Select(l => l.Text)));
        Assert.IsFalse(Won(rig, "Big Hitters"), "damage before the tower healed to full does not count");
    }

    [TestMethod]
    public void TowersAreAttackedOnlyBelow75GasByOutsidersInRangeAndPastTheShield()
    {
        using var rig = new LandRig(SiteTiming.Dynamic);
        DateTime now = DateTime.UtcNow;
        // Planted so that now is in its 5% hour (Dynamic: 75% from the plant time for 18 hours, 25% for 5, then 5%).
        rig.Store.Put(Planted(LcSite, 200, now.AddHours(-23.5), [], version: 1));
        rig.LandControl.SyncNow();
        rig.Settle();
        var tower = new TowerNpc(new Identity(IdentityType.SimpleChar, 77001), new Items())
        {
            Service = rig.LandControl, PlayfieldId = LcPlayfield, Site = LcSite, TowerId = LcSite * 100, TowerType = TowerTypes.Controller, Quality = 200,
        };

        Assert.AreEqual(TowerAttackRefusal.SameSide, rig.LandControl.CanAttackTower(rig.Member, tower), "the owners never attack their towers");
        rig.Member.Organization = null;
        Assert.AreEqual(TowerAttackRefusal.DefenseShield, rig.LandControl.CanAttackTower(rig.Member, tower),
            "without an organization holding a site, the shield must come down first");
        rig.Store.DisableShield(LcPlayfield, LcSite, LcMemberId);
        rig.LandControl.SyncNow();
        Assert.AreEqual(TowerAttackRefusal.None, rig.LandControl.CanAttackTower(rig.Member, tower));
        rig.Member.Stats.Set(CharacterStat.Level, 60);
        Assert.AreEqual(TowerAttackRefusal.LevelRange, rig.LandControl.CanAttackTower(rig.Member, tower), "a QL 200 controller is out of a level 60's range");

        // The same site at 75%: nobody attacks it.
        rig.Member.Stats.Set(CharacterStat.Level, 200);
        rig.Store.Put(Planted(LcSite, 200, now.AddHours(-2), [], version: 10));
        rig.LandControl.SyncNow();
        Assert.AreEqual(TowerAttackRefusal.Gas75, rig.LandControl.CanAttackTower(rig.Member, tower));

        // Planted half an hour ago: its cycle says 75%, but its first hour is 25%, so the other sides may attack.
        rig.Store.Put(Planted(LcSite, 200, now.AddMinutes(-30), [], version: 20));
        rig.LandControl.SyncNow();
        Assert.AreEqual(TowerAttackRefusal.SameSide, rig.LandControl.CanAttackTower(rig.Member, tower), "at 25% the owners' side does not attack");
        rig.Member.Stats.Set(CharacterStat.Side, 1);
        rig.Store.DisableShield(LcPlayfield, LcSite, LcMemberId);
        rig.LandControl.SyncNow();
        Assert.AreEqual(TowerAttackRefusal.None, rig.LandControl.CanAttackTower(rig.Member, tower), "another side attacks in the plant hour");
    }

    [TestMethod]
    public void ANeutralizerUnderTheControllersQualityDisablesNothingAndEndsItsUseAtTheRefusal()
    {
        // Live: a Neutralizer below the controller's QL was refused ("...at least the Quality Level of the controller...")
        // and the player still read "You disable the defense shield." and lost Field Quantum Physics for five minutes: the
        // item's later OnUse rows (GfxEffect, LockSkill, SystemText) ran after the refused DisableDefenseShield.
        using var rig = new LandRig(SiteTiming.Dynamic, engineServices: true);
        DateTime now = DateTime.UtcNow;
        rig.Store.Put(Planted(LcSite, 200, now.AddHours(-23.5), [], version: 1));
        rig.LandControl.SyncNow();
        rig.Settle();
        Player attacker = rig.Attacker(63003, "Breaker", 7003, "Shield Breakers", 1);

        Item weak = rig.GiveNeutralizer(attacker, 150);
        Identity weakSlot = rig.SlotOf(attacker, weak);
        rig.OnTick(() => Assert.IsFalse(weak.ExecuteUse(attacker, weakSlot, Fake<IInventoryRepository>(), new Items()), "the use is refused"));
        rig.Settle();

        Assert.IsFalse(rig.Store.Load(LcPlayfield, LcSite).IsShieldDisabled(DateTime.UtcNow, SiteTiming.Dynamic, LcRules), "the shield stays up");
        Assert.AreEqual(TimeSpan.Zero, attacker.SkillLocks.Remaining(NeutralizerLockedSkill, DateTime.UtcNow), "no skill lock for a disable that did not happen");
        string[] told = Feedback(attacker);
        CollectionAssert.AreEqual(
            new[] { ZoneEngine_New.Core.Helpers.ClientFeedback.FormatCategoryText(LandControlService.BuildText.Category, LandControlService.BuildText.DisablerQuality) },
            told, "the refusal is the only word the player gets: " + string.Join(" | ", told));
        Assert.IsTrue(attacker.Inventory.Inventory.Content.Values.Any(i => i.InstanceId == weak.InstanceId), "the item is kept");

        // One at the controller's QL takes the shield down and then says so.
        SessionOf(attacker).Sent.Clear();
        Item strong = rig.GiveNeutralizer(attacker, 200);
        Identity strongSlot = rig.SlotOf(attacker, strong);
        rig.OnTick(() => Assert.IsTrue(strong.ExecuteUse(attacker, strongSlot, Fake<IInventoryRepository>(), new Items())));
        rig.Settle();

        Assert.IsTrue(rig.Store.Load(LcPlayfield, LcSite).IsShieldDisabled(DateTime.UtcNow, SiteTiming.Dynamic, LcRules), "the shield is down");
        Assert.IsTrue(attacker.SkillLocks.Remaining(NeutralizerLockedSkill, DateTime.UtcNow) > TimeSpan.FromMinutes(4), "Field Quantum Physics is locked");
        told = Feedback(attacker);
        Assert.IsTrue(told.Any(t => t.Contains("You disable the defense shield.", StringComparison.Ordinal)), "the item's own text follows a real disable: " + string.Join(" | ", told));
    }

    /// <summary>Field Quantum Physics (157): the skill the Emergency Defense Shield Neutralizer 204180 locks on use.</summary>
    const int NeutralizerLockedSkill = 157;

    /// <summary>Every FormatFeedback text the player's session was sent, in order.</summary>
    static string[] Feedback(Player player)
    {
        List<MessageBody> sent = SessionOf(player).Sent;
        lock (sent)
            return sent.OfType<FormatFeedbackMessage>().Select(m => m.Message).ToArray();
    }

    // ------------------------------------------------------------------------------------------------ terminate

    [TestMethod]
    public void TheOwnersTerminateOnlyInTheFirstHourAfter5PercentAndAreTimedOutWithTheirSide()
    {
        DateTime now = DateTime.UtcNow;
        // Dynamic: the 75% starts at the plant time of day. Half an hour into a cycle that follows a 5%: the window is open.
        Assert.IsTrue(Planted(LcSite, 150, now.AddHours(-24.5), []).InTerminateWindow(now, SiteTiming.Dynamic, LcRules));
        Assert.IsFalse(Planted(LcSite, 150, now.AddHours(-25.5), []).InTerminateWindow(now, SiteTiming.Dynamic, LcRules), "past the first hour");
        Assert.IsFalse(Planted(LcSite, 150, now.AddMinutes(-30), []).InTerminateWindow(now, SiteTiming.Dynamic, LcRules),
            "a controller planted half an hour ago has had no 5% to end");

        using var rig = new LandRig(SiteTiming.Dynamic);
        rig.Store.Put(Planted(LcSite, 150, now.AddHours(-24.5), [], version: 1));
        rig.LandControl.SyncNow();
        rig.Settle();
        rig.OnTick(() => rig.LandControl.Terminate(rig.Member));
        rig.Settle();
        Assert.IsTrue(rig.Store.Load(LcPlayfield, LcSite).IsPlanted, "the lowest rank may not terminate");

        rig.OnTick(() => rig.LandControl.Terminate(rig.Leader));
        rig.Settle();
        LandControlSiteState freed = rig.Store.Load(LcPlayfield, LcSite);
        Assert.IsFalse(freed.IsOwned);
        Assert.IsTrue(freed.LostTerminated);
        Assert.AreEqual(0, freed.Towers.Count);
        Assert.IsTrue(rig.ChannelLines.Any(l => l.Type == 10 && l.Id == 2 && l.Text.Contains("lost their base", StringComparison.Ordinal)),
            "the loss is told on the Tower Battle Outcome channel");

        // The terminator waits 2 hours, its side 1, the other sides nothing.
        Assert.AreEqual(freed.LostAtUtc!.Value.AddHours(2), TowerPlacement.ReplantBlockedUntil(freed, LcOrganization, 0, LcRules));
        Assert.AreEqual(freed.LostAtUtc!.Value.AddHours(1), TowerPlacement.ReplantBlockedUntil(freed, LcOrganization + 1, 0, LcRules));
        Assert.IsNull(TowerPlacement.ReplantBlockedUntil(freed, LcOrganization + 2, 1, LcRules));
        Item again = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
        rig.OnTick(() => Assert.IsFalse(rig.LandControl.Plant(rig.Leader, again, rig.SlotOf(rig.Leader, again))));
        rig.Settle();
        Assert.AreEqual(0, rig.Persistence.Retired(again.InstanceId), "a refused plant keeps its item");
    }

    /// <summary>Every LandControlResult the player's session was sent, in order.</summary>
    static LandControlResult[] ActionResults(Player player)
    {
        List<MessageBody> sent = SessionOf(player).Sent;
        lock (sent)
            return sent.OfType<LandControlResultMessage>().Select(m => m.Result).ToArray();
    }

    /// <summary>The site's standing controller as an NPC on the rig's playfield, where the client's terminate finds it.</summary>
    static TowerNpc StandingController(LandRig rig)
    {
        var controller = new TowerNpc(new Identity(IdentityType.SimpleChar, 77010), new Items())
        {
            Service = rig.LandControl, PlayfieldId = LcPlayfield, Site = LcSite, TowerId = LcSite * 100, TowerType = TowerTypes.Controller,
            Quality = 150, Name = "Control Tower", Position = new Vector3(100, 10, 100),
        };
        controller.Stats.Set(CharacterStat.MaxHealth, 1000);
        controller.Stats.Set(CharacterStat.Health, 1000);
        rig.World.GetRequiredService<DynelRegistry>().Register(controller);
        return controller;
    }

    /// <summary>The updated client's terminate, through the engine's message handler, on the player's tick.</summary>
    static void SendTerminate(LandRig rig, Player player, Identity tower)
    {
        var handler = new ZoneEngine_New.Core.MessageHandlers.LandControlActionMessageHandler(rig.LandControl);
        rig.OnTick(() => handler.Handle(
            new LandControlActionMessage { Identity = player.Identity, Action = LandControlAction.Terminate, Tower = tower }, SessionOf(player)));
        rig.Settle();
    }

    [TestMethod]
    public void TheClientsTerminateTakesDownOnlyTheNamedControllerOnceForARankThatMayAndAnswersEveryOutcome()
    {
        DateTime now = DateTime.UtcNow;
        using var rig = new LandRig(SiteTiming.Dynamic);
        rig.Store.Put(Planted(LcSite, 150, now.AddHours(-24.5), [], version: 1));
        rig.LandControl.SyncNow();
        rig.Settle();
        rig.OnTick(() => rig.Leader.OnClientHello(rig.Leader.Session));
        rig.OnTick(() => rig.Member.OnClientHello(rig.Member.Session));
        Identity controller = StandingController(rig).Identity;

        // Only the real tower counts: the far-away dummy's identity, or no tower at all, is refused and the site stands.
        SendTerminate(rig, rig.Leader, LandControlService.ProxyIdentity(LcSite * 100));
        SendTerminate(rig, rig.Leader, new Identity(IdentityType.SimpleChar, 77011));
        CollectionAssert.AreEqual(new[] { LandControlResult.NotAControlTower, LandControlResult.NotAControlTower }, ActionResults(rig.Leader));
        Assert.IsTrue(rig.Store.Load(LcPlayfield, LcSite).IsPlanted);

        // Another character's identity on the message acts for nobody.
        var handler = new ZoneEngine_New.Core.MessageHandlers.LandControlActionMessageHandler(rig.LandControl);
        rig.OnTick(() => handler.Handle(
            new LandControlActionMessage { Identity = rig.Leader.Identity, Action = LandControlAction.Terminate, Tower = controller }, SessionOf(rig.Member)));
        rig.Settle();
        Assert.AreEqual(0, ActionResults(rig.Member).Length);
        Assert.IsTrue(rig.Store.Load(LcPlayfield, LcSite).IsPlanted, "a spoofed sender terminates nothing");

        // The lowest rank may not terminate.
        SendTerminate(rig, rig.Member, controller);
        CollectionAssert.AreEqual(new[] { LandControlResult.RankTooLow }, ActionResults(rig.Member));
        Assert.IsTrue(rig.Store.Load(LcPlayfield, LcSite).IsPlanted);

        // The leader terminates it, once: the repeat finds no controller and nothing is announced twice.
        SendTerminate(rig, rig.Leader, controller);
        SendTerminate(rig, rig.Leader, controller);
        CollectionAssert.AreEqual(new[] { LandControlResult.NotAControlTower, LandControlResult.NotAControlTower, LandControlResult.Done,
            LandControlResult.NotAControlTower }, ActionResults(rig.Leader));
        LandControlSiteState freed = rig.Store.Load(LcPlayfield, LcSite);
        Assert.IsFalse(freed.IsOwned);
        Assert.IsTrue(freed.LostTerminated);
        Assert.AreEqual(1, rig.ChannelLines.Count(l => l.Type == 10 && l.Id == 2 && l.Text.Contains("lost their base", StringComparison.Ordinal)),
            "the loss is announced once");
    }

    [TestMethod]
    public void TheClientsTerminateOutsideTheWindowIsRefusedAndTheSiteStands()
    {
        DateTime now = DateTime.UtcNow;
        using var rig = new LandRig(SiteTiming.Dynamic);
        rig.Store.Put(Planted(LcSite, 150, now.AddHours(-25.5), [], version: 1));
        rig.LandControl.SyncNow();
        rig.Settle();
        rig.OnTick(() => rig.Leader.OnClientHello(rig.Leader.Session));
        SendTerminate(rig, rig.Leader, StandingController(rig).Identity);
        CollectionAssert.AreEqual(new[] { LandControlResult.NotNow }, ActionResults(rig.Leader));
        Assert.IsTrue(Feedback(rig.Leader).Any(t => t.Contains("first 1 hour(s) after", StringComparison.Ordinal)), "the window is told in chat");
        Assert.IsTrue(rig.Store.Load(LcPlayfield, LcSite).IsPlanted);
    }

    /// <summary>The client's <c>/tower terminate</c>: a ChatCmd whose Target is the selected tower, through the engine's ChatCmd route.</summary>
    static void SendTowerChatCmd(LandRig rig, Player player, Identity target, string command = "tower terminate", Player? sender = null)
    {
        var stuck = new StuckService(new ZoneEngine_New.Core.Configuration.GameplaySettings(), new Lazy<PlayfieldManager>(() =>
            throw new InvalidOperationException("The tower command must not resolve stuck-service playfields.")));
        var handler = new ZoneEngine_New.Core.Teams.TeamChatMessageHandler(
            new ZoneEngine_New.Core.Teams.TeamService(null, () => DateTime.UtcNow, (_, action) => action()), stuck,
            new ZoneEngine_New.Core.Commands.PlayfieldListCommand());
        rig.OnTick(() => handler.Handle(
            new ChatCmdMessage { Identity = player.Identity, Target = target, Command = command }, SessionOf(sender ?? player)));
        rig.Settle();
    }

    [TestMethod]
    public void TheTowerTerminateChatCommandTakesDownOnlyTheSelectedControllerOnceForARankThatMay()
    {
        DateTime now = DateTime.UtcNow;
        using var rig = new LandRig(SiteTiming.Dynamic);
        rig.Store.Put(Planted(LcSite, 150, now.AddHours(-24.5), [], version: 1));
        rig.LandControl.SyncNow();
        rig.Settle();
        Identity controller = StandingController(rig).Identity;

        // /tower create, a target that is no tower and the far-away dummy change nothing; the refusal is told in chat.
        SendTowerChatCmd(rig, rig.Leader, controller, "tower create");
        SendTowerChatCmd(rig, rig.Leader, new Identity(IdentityType.SimpleChar, 77011));
        SendTowerChatCmd(rig, rig.Leader, LandControlService.ProxyIdentity(LcSite * 100));
        Assert.AreEqual(2, Feedback(rig.Leader).Count(t => t.Contains("not a land control tower", StringComparison.Ordinal)));
        Assert.IsTrue(rig.Store.Load(LcPlayfield, LcSite).IsPlanted);

        // Another character's identity on the message acts for nobody.
        SendTowerChatCmd(rig, rig.Leader, controller, sender: rig.Member);
        Assert.IsTrue(rig.Store.Load(LcPlayfield, LcSite).IsPlanted, "a spoofed sender terminates nothing");

        // The lowest rank may not terminate.
        SendTowerChatCmd(rig, rig.Member, controller);
        Assert.IsTrue(rig.Store.Load(LcPlayfield, LcSite).IsPlanted, "the lowest rank may not terminate");

        // The leader terminates it, once, with the land control service's chat line; the client action's result is not sent.
        SendTowerChatCmd(rig, rig.Leader, controller);
        SendTowerChatCmd(rig, rig.Leader, controller);
        LandControlSiteState freed = rig.Store.Load(LcPlayfield, LcSite);
        Assert.IsFalse(freed.IsOwned);
        Assert.IsTrue(freed.LostTerminated);
        Assert.AreEqual(0, freed.Towers.Count);
        Assert.AreEqual(1, rig.ChannelLines.Count(l => l.Type == 10 && l.Id == 2 && l.Text.Contains("lost their base", StringComparison.Ordinal)),
            "the loss is announced once");
        Assert.AreEqual(0, ActionResults(rig.Leader).Length);
    }

    /// <summary>A standing tower that is no controller, as an NPC on the rig's playfield.</summary>
    static TowerNpc StandingTower(LandRig rig, int instance, LandControlTower tower)
    {
        var npc = new TowerNpc(new Identity(IdentityType.SimpleChar, instance), new Items())
        {
            Service = rig.LandControl, PlayfieldId = LcPlayfield, Site = LcSite, TowerId = tower.TowerId, TowerType = tower.TowerType,
            Quality = tower.Quality, PlantedBy = tower.PlantedBy, Name = "Test Turret", Position = new Vector3(tower.X, tower.Y, tower.Z),
        };
        npc.Stats.Set(CharacterStat.MaxHealth, 1000);
        npc.Stats.Set(CharacterStat.Health, 1000);
        rig.World.GetRequiredService<DynelRegistry>().Register(npc);
        return npc;
    }

    /// <summary>Bug #1153: "/tower terminate" on a tower one planted answered "That is not a Control Tower."</summary>
    [TestMethod]
    public void TheTowerTerminateChatCommandTakesDownOnlyTheSelectedTowerForWhoeverPlantedIt()
    {
        DateTime planted = DateTime.UtcNow.AddHours(-25.5); // outside the controller's window: it does not bind a tower
        using var rig = new LandRig(SiteTiming.Dynamic);
        LandControlTower Tower(long id, float x, int planter) => new(id, 3, 5000, 5000, 150, x, 10, 100, planter, false, planted);
        LandControlTower mine = Tower(901, 120, LcMemberId), alsoMine = Tower(902, 140, LcMemberId), leaders = Tower(903, 80, LcLeaderId);
        rig.Store.Put(Planted(LcSite, 150, planted,
            [new(LcSite * 100, TowerTypes.Controller, ControllerItem, ControllerItem, 150, 100, 10, 100, LcLeaderId, false, planted), mine, alsoMine, leaders],
            version: 1));
        rig.LandControl.SyncNow();
        rig.Settle();
        Assert.IsFalse(mine.IsController);
        TowerNpc mineNpc = StandingTower(rig, 77021, mine);
        Identity mineId = mineNpc.Identity, leadersId = StandingTower(rig, 77023, leaders).Identity;
        long[] Standing() => rig.Store.Load(LcPlayfield, LcSite).Towers.Select(t => t.TowerId).Order().ToArray();
        long controller = LcSite * 100;
        long[] all = new[] { controller, 901L, 902L, 903L }.Order().ToArray();

        // Nobody else's tower: not a member's leader's, not the leader over a member's, not through a spoofed sender.
        SendTowerChatCmd(rig, rig.Member, leadersId);
        SendTowerChatCmd(rig, rig.Leader, mineId);
        SendTowerChatCmd(rig, rig.Member, mineId, sender: rig.Leader);
        CollectionAssert.AreEqual(all, Standing());
        Assert.AreEqual(1, Feedback(rig.Member).Count(t => t.Contains("only terminate towers you planted", StringComparison.Ordinal)));
        Assert.AreEqual(1, Feedback(rig.Leader).Count(t => t.Contains("only terminate towers you planted", StringComparison.Ordinal)));

        // A damaged tower can not be swapped for a new one in the middle of an attack.
        mineNpc.Stats.Set(CharacterStat.Health, 50);
        SendTowerChatCmd(rig, rig.Member, mineId);
        CollectionAssert.AreEqual(all, Standing());
        Assert.AreEqual(1, Feedback(rig.Member).Count(t => t.Contains("damaged tower", StringComparison.Ordinal)));
        mineNpc.Stats.Set(CharacterStat.Health, 1000);

        // The planter takes exactly that one down, once, and gets no tower item back.
        int held = rig.Member.Inventory.Inventory.Content.Count();
        SendTowerChatCmd(rig, rig.Member, mineId);
        SendTowerChatCmd(rig, rig.Member, mineId);
        CollectionAssert.AreEqual(new[] { controller, 902L, 903L }.Order().ToArray(), Standing());
        Assert.IsTrue(rig.Store.Load(LcPlayfield, LcSite).IsPlanted, "the site stands");
        Assert.AreEqual(1, Feedback(rig.Member).Count(t => t.Contains("You terminated your tower", StringComparison.Ordinal)));
        Assert.AreEqual(held, rig.Member.Inventory.Inventory.Content.Count());
        Assert.AreEqual(0, rig.LandControl.RequestsInFlight(rig.Member));
    }

    [TestMethod]
    public void OnlyAStandingTowerThatIsNoControllerMayBeTerminatedByItsPlanter()
    {
        LandControlTower tower = new(901, TowerTypes.Turret, 5000, 5000, 150, 120, 10, 100, LcMemberId, false, DateTime.UtcNow);
        Assert.IsTrue(tower.MayBeTerminatedBy(LcMemberId));
        Assert.IsFalse(tower.MayBeTerminatedBy(LcLeaderId));
        Assert.IsFalse((tower with { Pending = true }).MayBeTerminatedBy(LcMemberId), "its item is still being taken");
        Assert.IsFalse((tower with { TowerType = TowerTypes.Controller }).MayBeTerminatedBy(LcMemberId), "a controller has its own rules");
    }

    [TestMethod]
    public void TwoTerminatesOfOneTowerInOneTickTakeItDownOnce()
    {
        DateTime planted = DateTime.UtcNow.AddHours(-25.5);
        using var rig = new LandRig(SiteTiming.Dynamic);
        LandControlTower mine = new(901, 3, 5000, 5000, 150, 120, 10, 100, LcMemberId, false, planted);
        rig.Store.Put(Planted(LcSite, 150, planted,
            [new(LcSite * 100, TowerTypes.Controller, ControllerItem, ControllerItem, 150, 100, 10, 100, LcLeaderId, false, planted), mine], version: 1));
        rig.LandControl.SyncNow();
        rig.Settle();
        Identity tower = StandingTower(rig, 77021, mine).Identity;
        rig.OnTick(() =>
        {
            rig.LandControl.TerminateTarget(rig.Member, tower);
            rig.LandControl.TerminateTarget(rig.Member, tower);
        });
        rig.Settle();
        Assert.AreEqual(LcSite * 100L, rig.Store.Load(LcPlayfield, LcSite).Towers.Single().TowerId);
        Assert.AreEqual(1, Feedback(rig.Member).Count(t => t.Contains("You terminated your tower", StringComparison.Ordinal)));
        Assert.AreEqual(0, rig.LandControl.RequestsInFlight(rig.Member));
    }

    // ------------------------------------------------------------------------------------------------ contracts

    [TestMethod]
    public void InstallingAContractTakesItsItemOnceAndItActivatesAfterTheDelayWithinTheControllersCaps()
    {
        using var rig = new LandRig();
        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 100);
        rig.OnTick(() => rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller)));
        rig.Settle();

        Item advantage = rig.GiveContract(rig.Leader, ContractItem, 300);
        Identity slot = rig.SlotOf(rig.Leader, advantage);
        var container = new Identity(IdentityType.Organization, LcOrganization);
        rig.OnTick(() =>
        {
            Assert.IsTrue(rig.LandControl.InstallContract(rig.Leader, container, slot));
            rig.LandControl.InstallContract(rig.Leader, container, slot);
        });
        rig.Settle();

        IReadOnlyList<LandControlContract> contracts = rig.Store.LoadContracts();
        Assert.AreEqual(1, contracts.Count, "one contract from one item");
        Assert.IsFalse(contracts[0].Pending);
        Assert.AreEqual(1, rig.Persistence.Retired(advantage.InstanceId), "the item is retired once");
        Assert.AreEqual(0, rig.LandControl.ActiveContracts(LcOrganization, DateTime.UtcNow).Count, "not active before the delay");
        Assert.AreEqual(0, rig.LandControl.ActiveContracts(LcOrganization, DateTime.UtcNow.AddHours(3)).Count,
            "a QL 300 advantage is over a QL 100 controller's cap of 200");
        rig.Store.SetContractQuality(contracts[0].Slot, 150);
        rig.LandControl.SyncNow();
        Assert.AreEqual(1, rig.LandControl.ActiveContracts(LcOrganization, DateTime.UtcNow.AddHours(3)).Count, "after 2 hours, within the cap");

        // A member may not install one.
        Item memberAdvantage = rig.GiveContract(rig.Member, ContractItem + 1, 100);
        rig.OnTick(() => rig.LandControl.InstallContract(rig.Member, container, rig.SlotOf(rig.Member, memberAdvantage)));
        rig.Settle();
        Assert.AreEqual(1, rig.Store.LoadContracts().Count);
        Assert.AreEqual(0, rig.Persistence.Retired(memberAdvantage.InstanceId));
    }

    // ------------------------------------------------------------------------------------------------ inspect

    [TestMethod]
    public void ThePlantersInspectListsTheirTowersAndATowersInspectDoesNot()
    {
        using var rig = new LandRig();
        // As items.dat has Guardian Conductor of Life 202945 (QL 200): PersonalModifier Modify MaxHealth 750, for its planter.
        var turretTemplate = new ItemTemplate
        {
            Id = TurretItem, Name = "Guardian Conductor of Life", Quality = 200,
            // GUCO, the conductor's NPC hash: a tower plants only from an item whose hash has an NPC template.
            Stats = { [CharacterStat.TowerType] = TowerTypes.Turret, [CharacterStat.NpcHash] = 1196770127 },
        };
        turretTemplate.SpellList[EventType.PersonalModifier] =
        [
            new ItemSpell { FunctionType = (int)FunctionType.Modify, Arguments = { (int)CharacterStat.MaxHealth, 750 } },
            new ItemSpell { FunctionType = (int)FunctionType.Modify, Arguments = { (int)CharacterStat.MaxNanoEnergy, 750 } },
        ];
        rig.ItemBuilder.Defined[TurretItem] = turretTemplate;
        rig.Templates.Known[TurretItem] = turretTemplate;

        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 200);
        rig.OnTick(() => rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller)));
        rig.Settle();
        LandControlTower standingController = rig.LandControl.CachedSite(LcPlayfield, LcSite).Controller!;
        var controllerNpc = new TowerNpc(new Identity(IdentityType.SimpleChar, 77002), rig.ItemBuilder)
        {
            Service = rig.LandControl, PlayfieldId = LcPlayfield, Site = LcSite, TowerId = standingController.TowerId,
            TowerType = TowerTypes.Controller, Quality = 200, ItemLowId = ControllerItem, ItemHighId = ControllerItem, PlantedBy = LcLeaderId,
        };
        InfoPacket memberBefore = rig.Member.BuildInfoPacketFor(rig.Member).Info;
        Assert.AreEqual((byte)InfoPacketType.CharacterOrg, memberBefore.Flags, "no tower planted, no items block");

        Item turret = rig.GiveTower(rig.Member, TurretItem, TowerTypes.Turret, 200);
        rig.Member.Position = new Vector3(140, 10, 100);
        rig.OnTick(() => Assert.IsTrue(rig.LandControl.Plant(rig.Member, turret, rig.SlotOf(rig.Member, turret))));
        rig.Settle();
        Assert.AreEqual(1, rig.Member.LandControlPersonal.Count, "the planter carries the tower's personal modifier");

        // The planter's own inspect carries the tower (the client prints its PersonalModifier under PersonalTowerModifiers).
        InfoPacket member = rig.Member.BuildInfoPacketFor(rig.Member).Info;
        Assert.AreEqual((byte)InfoPacketType.CharacterOrgTower, member.Flags, "org member with towers");
        Assert.AreEqual(InfoPacket.ItemsFlag, member.Flags & InfoPacket.ItemsFlag, "the client reads the items block on bit 0x04");
        AcgItem listed = member.Items.Single();
        Assert.AreEqual((TurretItem, TurretItem, 200), (listed.LowId, listed.HighId, listed.Quality), "the planted turret at its QL");
        Assert.AreEqual("Member", member.ClanLevel, "the org rank still follows");

        // Another player inspecting the planter sees the rank but not the personal tower modifiers.
        InfoPacket seenByLeader = rig.Member.BuildInfoPacketFor(rig.Leader).Info;
        Assert.AreEqual((byte)InfoPacketType.CharacterOrg, seenByLeader.Flags, "only the planter's own info lists their towers");
        Assert.AreEqual(0, seenByLeader.Flags & InfoPacket.ItemsFlag, "no items block for another viewer");
        Assert.IsFalse(seenByLeader.Items?.Any() ?? false, "no tower items for another viewer");
        Assert.AreEqual("Member", seenByLeader.ClanLevel, "the org rank still shows to others");
        Assert.AreEqual((byte)InfoPacketType.CharacterOrg, rig.Member.BuildInfoPacket().Info.Flags, "the viewer-less info is the others' view");

        // The leader planted the controller only: it has no PersonalModifier, so nothing is listed.
        Assert.AreEqual((byte)InfoPacketType.CharacterOrg, rig.Leader.BuildInfoPacketFor(rig.Leader).Info.Flags, "a controller is not sent");

        // The towers' own inspect windows carry no personal benefits text; the controller's ends on a break before the gas line.
        string controllerInfo = controllerNpc.BuildInfoPacket().Info.Info;
        StringAssert.DoesNotMatch(controllerInfo, new System.Text.RegularExpressions.Regex("Personal benefits"));
        StringAssert.EndsWith(controllerInfo, "\n", "the client appends the gas timer straight after the text");
        LandControlTower standingTurret = rig.LandControl.CachedSite(LcPlayfield, LcSite).StandingTowers.Single(t => t.TowerType == TowerTypes.Turret);
        var turretNpc = new TowerNpc(new Identity(IdentityType.SimpleChar, 77003), rig.ItemBuilder)
        {
            Service = rig.LandControl, PlayfieldId = LcPlayfield, Site = LcSite, TowerId = standingTurret.TowerId,
            TowerType = TowerTypes.Turret, Quality = 200, ItemLowId = TurretItem, ItemHighId = TurretItem, PlantedBy = LcMemberId,
        };
        InfoPacket turretInfo = turretNpc.BuildInfoPacket().Info;
        StringAssert.DoesNotMatch(turretInfo.Info, new System.Text.RegularExpressions.Regex("Personal benefits"));
        Assert.AreEqual(TurretItem, turretInfo.Items.Single().LowId, "the tower still lists its own item");

        // A tower that comes down leaves the planter's inspect.
        rig.Store.Put(Planted(LcSite, 200, DateTime.UtcNow, [], version: 90));
        rig.LandControl.SyncNow();
        rig.Settle();
        Assert.AreEqual((byte)InfoPacketType.CharacterOrg, rig.Member.BuildInfoPacketFor(rig.Member).Info.Flags, "the turret is gone from the member's inspect");
    }

    [TestMethod]
    public void APlantersPersonalModifierReachesTheirClientAsRetailSendsIt()
    {
        // Retail capture 2026-12-10 (TOWERS.log): planting a Guardian Conductor of Transfer QL 110 sends the planter an
        // ApplySpells with its PersonalModifier (Modify stat 277 by 32) and byte 1; every FullCharacter after carries the
        // same spell; terminating the tower sends the same ApplySpells with byte 0. Zoning in sends no ApplySpells.
        using var rig = new LandRig();
        var conductor = new ItemTemplate
        {
            Id = TurretItem, Name = "Guardian Conductor of Transfer", Quality = 110,
            Stats = { [CharacterStat.TowerType] = TowerTypes.Turret, [CharacterStat.NpcHash] = 1195787091 },
        };
        // As items.dat has it: hits 1, delay 0, target 2, no stat 35, args stat and amount (at QL 110).
        conductor.SpellList[EventType.PersonalModifier] =
            [new ItemSpell { FunctionType = (int)SpellFunction.ModifyStat, TickCount = 1, Target = 2, Arguments = { (int)CharacterStat.DMSModifier, 32 } }];
        rig.ItemBuilder.Defined[TurretItem] = conductor;
        rig.Templates.Known[TurretItem] = conductor;

        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 200);
        rig.OnTick(() => rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller)));
        rig.Settle();
        Assert.AreEqual(0, ModifierMessages(rig.Leader).Length, "a controller has no PersonalModifier: nothing is sent");

        Item turret = rig.GiveTower(rig.Member, TurretItem, TowerTypes.Turret, 110);
        rig.Member.Position = new Vector3(140, 10, 100);
        rig.OnTick(() => Assert.IsTrue(rig.LandControl.Plant(rig.Member, turret, rig.SlotOf(rig.Member, turret))));
        rig.Settle();
        ApplySpellsMessage planted = ModifierMessages(rig.Member).Single();
        Assert.AreEqual((byte)1, planted.Execute, "the plant puts the modifier on");
        int instance = rig.Member.Identity.Instance;
        string member = "0000C350" + instance.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
        Assert.AreEqual(
            "342C1D1D" + member + "01" + "000007E2"
            + "0000CF35" + "00000000" + "00000004" + "00000000" + "00000001" + "00000000" + "00000002" + "00000009" + "00000115" + "00000020"
            + member + "01",
            Body(planted), "the capture's ApplySpells, byte for byte");

        // Every FullCharacter from now on carries it, in the spell list after the team (retail: the same bytes).
        SpellData[] carried = rig.Member.BuildFullCharacterMessage().Spells;
        var list = new LostEden.Protocol.PacketWriter(64);
        SpellStream.WriteSpellList(list, carried);
        // A one-spell 0x3F1 count, then function, instance, version, no criteria, Duration, Interval, ApplyOn, TargetList,
        // Stat, Value: the spell of the capture's ApplySpells.
        Assert.AreEqual(
            "000007E2" + "0000CF35" + "00000000" + "00000004" + "00000000" + "00000001" + "00000000" + "00000002" + "00000009"
            + "00000115" + "00000020",
            Convert.ToHexString(list.WrittenSpan), "the FullCharacter list, byte for byte");
        Assert.AreEqual(0, rig.Leader.BuildFullCharacterMessage().Spells.Length, "the controller's planter carries none");

        // Zoning in: the FullCharacter carried it, so no ApplySpells follows.
        SessionOf(rig.Member).Sent.Clear();
        rig.OnTick(() => rig.LandControl.ClientEntered(rig.Member));
        rig.Settle();
        Assert.AreEqual(0, ModifierMessages(rig.Member).Length, "nothing more at a zone-in");

        // The tower comes down: the same spell goes off, once.
        rig.Store.Put(Planted(LcSite, 200, DateTime.UtcNow, [], version: 90));
        rig.LandControl.SyncNow();
        rig.Settle();
        ApplySpellsMessage terminated = ModifierMessages(rig.Member).Single();
        Assert.AreEqual((byte)0, terminated.Execute, "the modifier comes off");
        Assert.AreEqual(Body(planted)[..^2] + "00", Body(terminated), "the spells it was given, byte 0");
        Assert.AreEqual(0, rig.Member.LandControlPersonal.Count, "the server drops it too");
        Assert.AreEqual(0, rig.Member.BuildFullCharacterMessage().Spells.Length, "the next FullCharacter carries none");

        rig.OnTick(() => rig.LandControl.ClientEntered(rig.Member));
        rig.Settle();
        Assert.AreEqual(1, ModifierMessages(rig.Member).Length, "nothing is taken off twice");
    }

    [TestMethod]
    public void AModifierOfAnyLengthRidesTheFullCharacter()
    {
        // The FullCharacter list holds whole spells (LostEden.Protocol 0.5.11): a modifier with three arguments
        // (ModifyNanoStat: Stat, Value, SkillType) goes in it like ModifyStat, and nothing is sent at the zone-in.
        using var rig = new LandRig();
        var odd = new ItemTemplate
        {
            Id = TurretItem, Name = "Odd Conductor", Quality = 200,
            Stats = { [CharacterStat.TowerType] = TowerTypes.Turret, [CharacterStat.NpcHash] = 1195787091 },
        };
        odd.SpellList[EventType.PersonalModifier] =
            [new ItemSpell { FunctionType = (int)SpellFunction.ModifyNanoStat, TickCount = 1, Target = 2, Arguments = { (int)CharacterStat.DMSModifier, 32, 5 } }];
        rig.ItemBuilder.Defined[TurretItem] = odd;
        rig.Templates.Known[TurretItem] = odd;
        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 200);
        rig.OnTick(() => rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller)));
        rig.Settle();
        Item turret = rig.GiveTower(rig.Member, TurretItem, TowerTypes.Turret, 200);
        rig.Member.Position = new Vector3(140, 10, 100);
        rig.OnTick(() => Assert.IsTrue(rig.LandControl.Plant(rig.Member, turret, rig.SlotOf(rig.Member, turret))));
        rig.Settle();
        ApplySpellsMessage planted = ModifierMessages(rig.Member).Single();
        Assert.AreEqual((byte)1, planted.Execute);
        Assert.AreEqual(SpellFunction.ModifyNanoStat, planted.Spells.Single().Spell.Function);

        // A zone-in: the FullCharacter carries the spell, whole, and survives its own read.
        SessionOf(rig.Member).Sent.Clear();
        FullCharacterMessage full = rig.Member.BuildFullCharacterMessage();
        var writer = new LostEden.Protocol.PacketWriter(4096);
        full.Write(writer);
        var reader = new LostEden.Protocol.SpanReader(writer.WrittenSpan);
        var read = new FullCharacterMessage();
        read.Read(ref reader);
        Assert.IsFalse(reader.Failed, "the FullCharacter reads back whole");
        foreach (SpellData spell in new[] { full.Spells.Single(), read.Spells.Single() })
        {
            Assert.AreEqual(SpellFunction.ModifyNanoStat, spell.Function);
            CollectionAssert.AreEqual(new[] { (int)CharacterStat.DMSModifier, 32, 5 },
                new[] { spell.Get(SpellPropertyOperator.Stat), spell.Get(SpellPropertyOperator.Value), spell.Get(SpellPropertyOperator.SkillType) });
        }

        Assert.AreEqual(full.Perks?.Length ?? 0, read.Perks?.Length ?? 0, "what follows the spell list still reads");
        var again = new LostEden.Protocol.PacketWriter(4096);
        read.Write(again);
        Assert.AreEqual(Convert.ToHexString(writer.WrittenSpan), Convert.ToHexString(again.WrittenSpan), "it reads back to the same bytes");
        rig.OnTick(() => rig.LandControl.ClientEntered(rig.Member));
        rig.Settle();
        Assert.AreEqual(0, ModifierMessages(rig.Member).Length, "nothing is sent at the zone-in");
    }

    /// <summary>The personal tower modifier ApplySpells the player was sent (the announcement form names no character).</summary>
    static ApplySpellsMessage[] ModifierMessages(Player player)
    {
        List<MessageBody> sent = SessionOf(player).Sent;
        lock (sent)
            return sent.OfType<ApplySpellsMessage>().Where(m => m.Target == player.Identity).ToArray();
    }

    /// <summary>The N3 message as written after the packet header, in hex.</summary>
    static string Body(MessageBody message)
    {
        var writer = new LostEden.Protocol.PacketWriter(256);
        message.Write(writer);
        return Convert.ToHexString(writer.WrittenSpan);
    }

    [TestMethod]
    public void AControllersInspectNamesTheGasItChangesToAndWhen()
    {
        // The client prints the gas byte as the percent the field changes TO (0 75%, 1 25%, 2 5%), seconds as h:m:s.
        using var rig = new LandRig(SiteTiming.Dynamic);
        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
        rig.OnTick(() => rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller)));
        rig.Settle();
        LandControlTower standing = rig.LandControl.CachedSite(LcPlayfield, LcSite).Controller!;
        var controllerNpc = new TowerNpc(new Identity(IdentityType.SimpleChar, 77004), rig.ItemBuilder)
        {
            Service = rig.LandControl, PlayfieldId = LcPlayfield, Site = LcSite, TowerId = standing.TowerId,
            TowerType = TowerTypes.Controller, Quality = 150, ItemLowId = ControllerItem, ItemHighId = ControllerItem, PlantedBy = LcLeaderId,
        };

        // Freshly planted: 25% for its first hour, then 75%.
        var fresh =controllerNpc.BuildInfoPacket().Info;
        Assert.AreEqual(0, fresh.Gas, "a fresh plant's field changes to 75%");
        Assert.IsTrue(fresh.GasSeconds is > 3590 and <= 3600, "the plant hour counts down from 1 h, got " + fresh.GasSeconds);

        // 18 h 30 min into a Dynamic cycle: 25% now, 5% in 4 h 30 min.
        DateTime now = DateTime.UtcNow;
        rig.Store.Put(Planted(LcSite, 150, now.AddHours(-18.5), [], version: 50));
        rig.LandControl.SyncNow();
        rig.Settle();
        var side = controllerNpc.BuildInfoPacket().Info;
        Assert.AreEqual(2, side.Gas, "25% changes to 5%");
        Assert.IsTrue(side.GasSeconds is > 4 * 3600 + 1790 and <= 4 * 3600 + 1800, "got " + side.GasSeconds);

        // 23 h 30 min in: 5% now, 75% in 30 min.
        rig.Store.Put(Planted(LcSite, 150, now.AddHours(-23.5), [], version: 51));
        rig.LandControl.SyncNow();
        rig.Settle();
        var org =controllerNpc.BuildInfoPacket().Info;
        Assert.AreEqual(0, org.Gas, "5% changes to 75%");
        Assert.IsTrue(org.GasSeconds is > 1790 and <= 1800, "got " + org.GasSeconds);
    }

    [TestMethod]
    public void APlantedSitesGasReachesTheClientAsOneAddedEntryThatFollowsEachChange()
    {
        // Gamecode.dll reads FightModeChange_t flags as bit0 absolute and bit2 REMOVE by id (0x1011fc3d); clear adds the
        // entry to its district (0x1011fcaa), and adds of one id stack. Retail capture 2026-12-09 zone-in: flags 0x01 with
        // the value 1/2/3 (75/25/5%). The server sent 0x05, so every planted site's gas reached the client as a remove and
        // the district stayed at its own 75% (a 5% site showed 75% on the stock client too).
        using var rig = new LandRig(SiteTiming.Dynamic);
        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
        rig.OnTick(() => rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller)));
        rig.Settle();
        int siteId = LcPlayfield * 1000 + LcSite;

        // A fresh plant is 25% for its first hour: the clients in the playfield hold that one entry.
        CollectionAssert.AreEqual(new[] { (int)FightMode.Side }, ClientGas(SessionOf(rig.Leader).Sent, siteId), "the plant's 25% is shown");

        // Zone-in starts a client with its districts' own modes; the zone-in list gives it the same one entry.
        CollectionAssert.AreEqual(new[] { (int)FightMode.Side }, ClientGas(rig.LandControl.GasFor(rig.World), siteId), "zone-in shows the 25%");

        // 23 h 30 min into the cycle: 5%. The change replaces the entry rather than stacking a second one.
        rig.Store.Put(Planted(LcSite, 150, DateTime.UtcNow.AddHours(-23.5), [], version: 60));
        rig.LandControl.SyncNow();
        rig.Settle();
        CollectionAssert.AreEqual(new[] { (int)FightMode.Organization }, ClientGas(SessionOf(rig.Leader).Sent, siteId), "the 5% replaces the 25%");
        CollectionAssert.AreEqual(new[] { (int)FightMode.Organization }, ClientGas(SessionOf(rig.Member).Sent, siteId), "every client in the playfield sees it");

        // The site freed: the district is back to its own mode (no entry left).
        rig.Store.Put(new LandControlSiteState(LcPlayfield, LcSite) { Version = 61 });
        rig.LandControl.SyncNow();
        rig.Settle();
        Assert.AreEqual(0, ClientGas(SessionOf(rig.Leader).Sent, siteId).Length, "a freed site leaves no gas on the client");
    }

    // ------------------------------------------------------------------------------------------------ planet map

    const int OtherRkPlayfield = 550;
    const int ShadowlandsPlayfield = 4001;

    /// <summary>The rig's site plus one on another Rubi-Ka playfield and one in the Shadowlands (neither hosted by this instance).</summary>
    static LandControlCatalog PlanetCatalog() => new(new LandControlRules(),
    [
        TestSite(SiteTiming.Dynamic),
        new LandControlSite { PlayfieldId = OtherRkPlayfield, Site = 1, Name = "Far Field ", District = "Far Field ", MinLevel = 60, MaxLevel = 90, CentreX = 2740, CentreZ = 4260, Timing = SiteTiming.Dynamic },
        new LandControlSite { PlayfieldId = ShadowlandsPlayfield, Site = 1, Name = "Nascense Field", District = "Nascense Field", MinLevel = 1, MaxLevel = 300, CentreX = 500, CentreZ = 600, Timing = SiteTiming.Dynamic },
    ]);

    static LandControlSiteState PlantedElsewhere(int playfieldId, DateTime planted, long version) => new(playfieldId, 1)
    {
        Version = version, OrganizationId = 777, OrganizationName = "Rivals", Side = 2, ControllerQuality = 60, PlantedAtUtc = planted,
        Towers = [new(playfieldId * 100L, TowerTypes.Controller, ControllerItem, ControllerItem, 60, 2700, 0, 4200, 63009, false, planted)],
    };

    static LandControlSitesMessage[] SiteMessages(Player player) => SessionOf(player).Sent.OfType<LandControlSitesMessage>().ToArray();

    [TestMethod]
    public void AHelloClientIsSentEveryTowerSiteOfItsPlanetForThePlanetMap()
    {
        using var rig = new LandRig(SiteTiming.Dynamic, loaded: PlanetCatalog());
        rig.ShadowlandsPlayfields.Add(ShadowlandsPlayfield);
        // The rig's site planted two hours ago (Dynamic: 75% for 18 hours from the plant); the other two are empty.
        DateTime planted = DateTime.UtcNow.AddHours(-2);
        rig.Store.Put(Planted(LcSite, 150, planted, [], version: 10));
        rig.LandControl.SyncNow();
        rig.Settle();

        // A stock client (no hello) is never sent the list; an updated client gets its planet, Rubi-Ka.
        rig.LandControl.SendSites(rig.Member);
        Assert.AreEqual(0, SiteMessages(rig.Member).Length, "a stock client is sent no sites");
        rig.Leader.OnClientHello(SessionOf(rig.Leader));
        SessionOf(rig.Leader).Sent.Clear();
        rig.LandControl.SendSites(rig.Leader);
        LandControlSitesMessage[] sent = SiteMessages(rig.Leader);
        CollectionAssert.AreEqual(new[] { LcPlayfield, OtherRkPlayfield }, sent.Select(m => m.Playfield).ToArray(), "one message per Rubi-Ka playfield, none for the Shadowlands");
        Assert.AreEqual(LandControlSitesMessage.WholeListFlag | LandControlSitesMessage.ClearAllFlag, sent[0].Flags, "the first message clears the client's list");
        Assert.AreEqual(LandControlSitesMessage.WholeListFlag, sent[1].Flags);

        LostEden.Protocol.Messages.N3Messages.LandControlSite held = sent[0].Sites.Single();
        Assert.AreEqual((LcPlayfield * 1000 + LcSite, "Test Field", 10, 300), (held.Id, held.Name, held.MinQl, held.MaxQl));
        Assert.AreEqual((100f, 100f), (held.X, held.Z), "the pin is the Control Tower's position");
        Assert.AreEqual((150, LcOrganization, "Notum Holders", (int)FightMode.Normal), (held.ControllerQl, held.OrgId, held.OrgName, held.Gas));
        Assert.IsTrue(held.SecondsToChange is > 16 * 3600 - 15 and <= 16 * 3600, "75% ends 18 hours after the plant, got " + held.SecondsToChange);
        Assert.AreEqual((0, default(Identity)), (held.Flags, held.Controller), "no tower NPC stands in this rig");

        LostEden.Protocol.Messages.N3Messages.LandControlSite empty = sent[1].Sites.Single();
        Assert.AreEqual((OtherRkPlayfield * 1000 + 1, "Far Field", 60, 90), (empty.Id, empty.Name, empty.MinQl, empty.MaxQl), "the name is trimmed");
        Assert.AreEqual((2740f, 4260f), (empty.X, empty.Z), "an empty site's pin is its centre");
        Assert.AreEqual((0, 0, string.Empty, 0, 0, -1, default(Identity)), (empty.ControllerQl, empty.OrgId, empty.OrgName, empty.Side, empty.Gas, empty.SecondsToChange, empty.Controller));

        // Standing in the Shadowlands, the same client is sent the Shadowlands' sites and none of Rubi-Ka's.
        rig.ShadowlandsPlayfields.Add(LcPlayfield);
        SessionOf(rig.Leader).Sent.Clear();
        rig.LandControl.SendSites(rig.Leader);
        sent = SiteMessages(rig.Leader);
        CollectionAssert.AreEqual(new[] { LcPlayfield, ShadowlandsPlayfield }, sent.Select(m => m.Playfield).ToArray());
        Assert.AreEqual("Nascense Field", sent[1].Sites.Single().Name);
    }

    [TestMethod]
    public void ASiteChangeAndEachGasChangeReachEveryHelloClientOnThePlanetAsThatSiteAlone()
    {
        using var rig = new LandRig(SiteTiming.Dynamic, loaded: PlanetCatalog());
        rig.ShadowlandsPlayfields.Add(ShadowlandsPlayfield);
        rig.Leader.OnClientHello(SessionOf(rig.Leader));
        SessionOf(rig.Leader).Sent.Clear();

        // Another instance plants a controller on another Rubi-Ka playfield, 20 hours into its cycle (25%): the viewer here
        // is told that one site; a client that never said hello is not.
        DateTime now = DateTime.UtcNow;
        rig.Store.Put(PlantedElsewhere(OtherRkPlayfield, now.AddHours(-20), version: 11));
        rig.LandControl.SyncNow();
        rig.Settle();
        LandControlSitesMessage[] sent = SiteMessages(rig.Leader);
        Assert.AreEqual(1, sent.Length, "one message for the one change");
        Assert.AreEqual((OtherRkPlayfield, 0, 1), (sent[0].Playfield, sent[0].Flags, sent[0].Sites.Count));
        LostEden.Protocol.Messages.N3Messages.LandControlSite far = sent[0].Sites[0];
        Assert.AreEqual((60, 777, "Rivals", 2, (int)FightMode.Side, 2700f, 4200f), (far.ControllerQl, far.OrgId, far.OrgName, far.Side, far.Gas, far.X, far.Z));
        Assert.IsTrue(far.SecondsToChange is > 3 * 3600 - 15 and <= 3 * 3600, "5% starts 23 hours after the plant, got " + far.SecondsToChange);
        Assert.AreEqual(0, SiteMessages(rig.Member).Length, "a stock client is sent nothing");

        // A Shadowlands site planted: nothing to a viewer on Rubi-Ka.
        SessionOf(rig.Leader).Sent.Clear();
        rig.Store.Put(PlantedElsewhere(ShadowlandsPlayfield, now.AddHours(-20), version: 12));
        rig.LandControl.SyncNow();
        rig.Settle();
        Assert.AreEqual(0, SiteMessages(rig.Leader).Length, "the other planet's sites are not sent");

        // The gas cycle on the far playfield (which this instance does not run): two seconds before its 5% ends, the site
        // is at 5%; once it ends, the gas tick sends the site again at 75%, and only once.
        SessionOf(rig.Leader).Sent.Clear();
        rig.Store.Put(PlantedElsewhere(OtherRkPlayfield, DateTime.UtcNow.AddSeconds(-(24 * 3600 - 2)), version: 13));
        rig.LandControl.SyncNow();
        rig.Settle();
        sent = SiteMessages(rig.Leader);
        Assert.AreEqual((int)FightMode.Organization, sent.Single().Sites[0].Gas, "5% two seconds before the cycle restarts");
        Assert.IsTrue(sent[0].Sites[0].SecondsToChange is >= 0 and <= 2, "got " + sent[0].Sites[0].SecondsToChange);
        rig.LandControl.GasNow();
        rig.Settle();
        Assert.AreEqual(1, SiteMessages(rig.Leader).Length, "no change yet: nothing more is sent");
        Thread.Sleep(2500);
        rig.LandControl.GasNow();
        rig.Settle();
        sent = SiteMessages(rig.Leader);
        Assert.AreEqual(2, sent.Length, "the gas change is sent");
        Assert.AreEqual((OtherRkPlayfield, (int)FightMode.Normal, 60), (sent[1].Playfield, sent[1].Sites[0].Gas, sent[1].Sites[0].ControllerQl));
        Assert.IsTrue(sent[1].Sites[0].SecondsToChange is > 18 * 3600 - 15 and <= 18 * 3600, "75% for 18 hours, got " + sent[1].Sites[0].SecondsToChange);
        rig.LandControl.GasNow();
        rig.Settle();
        Assert.AreEqual(2, SiteMessages(rig.Leader).Length, "an unchanged gas is not sent again");

        // The far site freed: the viewer is told it stands empty again.
        SessionOf(rig.Leader).Sent.Clear();
        rig.Store.Put(new LandControlSiteState(OtherRkPlayfield, 1) { Version = 14 });
        rig.LandControl.SyncNow();
        rig.Settle();
        LostEden.Protocol.Messages.N3Messages.LandControlSite freed = SiteMessages(rig.Leader).Single().Sites.Single();
        Assert.AreEqual((0, 0, 0, -1, 2740f, 4260f), (freed.ControllerQl, freed.OrgId, freed.Gas, freed.SecondsToChange, freed.X, freed.Z));
    }

    [TestMethod]
    public void AModuleReadsEveryTowerSiteWithItsControlTowerAndTimers()
    {
        using var rig = new LandRig(SiteTiming.Dynamic, loaded: PlanetCatalog());
        rig.ShadowlandsPlayfields.Add(ShadowlandsPlayfield);
        // The rig's site two hours into its 75%, with a standing turret and one still being planted; the far site 20 hours
        // in (25%), held by others; the Shadowlands site lost to an attack a minute ago.
        DateTime now = DateTime.UtcNow;
        DateTime planted = now.AddHours(-2);
        rig.Store.Put(Planted(LcSite, 150, planted,
        [
            new(100, TowerTypes.Controller, ControllerItem, ControllerItem, 150, 90, 10, 95, LcLeaderId, false, planted),
            new(101, TowerTypes.Turret, TurretItem, TurretItem, 100, 120, 10, 100, LcMemberId, false, planted),
            new(102, TowerTypes.Turret, TurretItem, TurretItem, 100, 140, 10, 100, LcMemberId, true, planted),
        ], version: 10));
        rig.Store.Put(PlantedElsewhere(OtherRkPlayfield, now.AddHours(-20), version: 11));
        rig.Store.Put(new LandControlSiteState(ShadowlandsPlayfield, 1) { Version = 12, LostAtUtc = now.AddMinutes(-1), LoserOrganizationId = 777, LoserSide = 2 });
        rig.LandControl.SyncNow();
        rig.Settle();

        AORebirth.Modules.World.ITowerSites sites = new ZoneEngine_New.Core.Modules.ModuleTowerSites(() => rig.LandControl);
        AORebirth.Modules.World.TowerSiteSnapshot read = sites.Read();
        Assert.IsTrue(read.LandControlEnabled);
        Assert.AreEqual(DateTimeKind.Utc, read.AsOfUtc.Kind);
        Assert.AreEqual(3, read.Sites.Count, "every playfield's sites, this instance's or not");

        AORebirth.Modules.World.TowerSiteInfo own = read.Sites.Single(s => s.PlayfieldId == LcPlayfield);
        Assert.AreEqual((LcSite, "Test Field", 10, 300, 100f, 100f, true, false), (own.Site, own.Name, own.MinQl, own.MaxQl, own.X, own.Z, own.Open, own.Shadowlands));
        AORebirth.Modules.World.ControlTowerInfo tower = own.ControlTower!;
        Assert.AreEqual((150, 4, LcOrganization, "Notum Holders", 90f, 95f, 1), (tower.Ql, tower.FieldType, tower.OrgId, tower.OrgName, tower.X, tower.Z, tower.OtherTowers),
            "a tower still being planted is not counted");
        Assert.AreEqual((75, (int?)25, false, (DateTime?)null), (tower.GasPercent, tower.NextGasPercent, tower.ShieldDown, tower.AttackPenaltyUntilUtc));
        Assert.AreEqual(planted, tower.PlantedAtUtc);
        AssertAbout(planted.AddHours(18), tower.NextGasChangeUtc);
        Assert.IsNull(own.Vacancy);

        AORebirth.Modules.World.TowerSiteInfo far = sites.Read(OtherRkPlayfield).Sites.Single();
        Assert.AreEqual(("Far Field", 60, "Rivals", 2, 25, (int?)5), (far.Name, far.ControlTower!.Ql, far.ControlTower.OrgName, far.ControlTower.Side, far.ControlTower.GasPercent, far.ControlTower.NextGasPercent));
        AssertAbout(now.AddHours(3), far.ControlTower.NextGasChangeUtc);

        AORebirth.Modules.World.TowerSiteInfo lost = read.Sites.Single(s => s.Shadowlands);
        Assert.IsNull(lost.ControlTower);
        Assert.AreEqual((false, (int?)777, 2), (lost.Vacancy!.Terminated, lost.Vacancy.LastOrgId, lost.Vacancy.LastSide));
        // The times planting itself is held to.
        LandControlSiteState state = rig.LandControl.CachedSite(ShadowlandsPlayfield, 1);
        Assert.AreEqual(TowerPlacement.ReplantBlockedUntil(state, 5, 1, LcRules), lost.Vacancy.OthersMayPlantAtUtc);
        Assert.AreEqual(TowerPlacement.ReplantBlockedUntil(state, 777, 2, LcRules), lost.Vacancy.EveryoneMayPlantAtUtc);
        Assert.AreEqual(0, sites.Read(1).Sites.Count, "a playfield without sites");
    }

    static void AssertAbout(DateTime expected, DateTime? actual)
        => Assert.IsTrue(actual is { } at && Math.Abs((at - expected).TotalSeconds) <= 1, "expected about " + expected.ToString("O") + ", got " + actual?.ToString("O"));

    [TestMethod]
    public void AModuleSeesAPenaltyATerminatedSiteAndTheNextRealGasChange()
    {
        using var rig = new LandRig(SiteTiming.Dynamic, loaded: PlanetCatalog());
        // 17 h 50 min into the cycle the owners attacked elsewhere: 25% now by the penalty and 25% by the cycle in ten
        // minutes, before the penalty ends. The next change a reader can see is the 5%, 23 hours after the plant.
        DateTime planted = Utc(1, 0, 0, 0);
        DateTime now = Utc(2, 17, 50, 0);
        rig.Store.Put(new LandControlSiteState(LcPlayfield, LcSite)
        {
            Version = 10, OrganizationId = LcOrganization, OrganizationName = "Notum Holders", ControllerQuality = 150, PlantedAtUtc = planted, LastOrgAttackUtc = now,
            Towers = [new(100, TowerTypes.Controller, ControllerItem, ControllerItem, 150, 100, 10, 100, LcLeaderId, false, planted)],
        });
        rig.Store.Put(new LandControlSiteState(OtherRkPlayfield, 1) { Version = 11, LostAtUtc = now, LostTerminated = true, LoserOrganizationId = 777, LoserSide = 2 });
        rig.LandControl.SyncNow();
        rig.Settle();

        AORebirth.Modules.World.ControlTowerInfo tower = rig.LandControl.ReadSites(LcPlayfield, now).Sites.Single().ControlTower!;
        Assert.AreEqual((25, (int?)5, (DateTime?)Utc(2, 23, 0, 0)), (tower.GasPercent, tower.NextGasPercent, tower.NextGasChangeUtc));
        Assert.AreEqual(Utc(2, 19, 0, 0), tower.AttackPenaltyUntilUtc);
        Assert.IsNull(rig.LandControl.ReadSites(LcPlayfield, Utc(2, 19, 0, 0)).Sites.Single().ControlTower!.AttackPenaltyUntilUtc, "a penalty that ended is not shown");

        // A terminated site: other sides at once, everyone after the terminator's two hours.
        AORebirth.Modules.World.TowerSiteVacancy vacancy = rig.LandControl.ReadSites(OtherRkPlayfield, now).Sites.Single().Vacancy!;
        Assert.AreEqual((true, now, now.AddHours(2)), (vacancy.Terminated, vacancy.OthersMayPlantAtUtc, vacancy.EveryoneMayPlantAtUtc));
    }

    [TestMethod]
    public void AModuleSeesAClosedSiteAsClosedAndNeedsItsCapability()
    {
        string root = Path.Combine(Path.GetTempPath(), "lc-module-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            WriteSites(root, rigSiteOpen: true, farSiteOpen: false);
            using var rig = new LandRig(loaded: new LandControlCatalog(root));
            rig.Store.Put(PlantedElsewhere(OtherRkPlayfield, DateTime.UtcNow.AddHours(-20), version: 21));
            rig.LandControl.SyncNow();
            rig.Settle();
            AORebirth.Modules.World.TowerSiteInfo closed = rig.LandControl.ReadSites(OtherRkPlayfield, DateTime.UtcNow).Sites.Single();
            Assert.AreEqual((false, true, true), (closed.Open, closed.ControlTower == null, closed.Vacancy == null));

            // Through a module's own gate, with the grants Modules.json gives it.
            var sites = new ZoneEngine_New.Core.Modules.ModuleTowerSites(() => rig.LandControl);
            AORebirth.Modules.World.ITowerSites Gated(string grant) => new ZoneEngine_New.Core.Modules.GatedTowerSites(sites,
                new ZoneEngine_New.Core.Modules.CapabilityGate("Example", [grant], rig.Log));
            Assert.AreEqual(2, Gated(AORebirth.Modules.World.ModuleCapabilities.ReadTowerSites).Read().Sites.Count);
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => Gated(AORebirth.Modules.World.ModuleCapabilities.ReadWorld).Read());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>LandControl.json with the rig's site and the far Rubi-Ka site, each open or closed (Enabled).</summary>
    static void WriteSites(string root, bool rigSiteOpen, bool farSiteOpen) => File.WriteAllText(Path.Combine(root, GameDataPaths.LandControlFileName),
        "{\"Enabled\":true,\"Sites\":["
        + "{\"PlayfieldId\":" + LcPlayfield + ",\"Site\":" + LcSite + ",\"Name\":\"Test Field\",\"District\":\"Test Field\",\"MinLevel\":10,\"MaxLevel\":300,"
        + "\"CentreX\":100,\"CentreZ\":100,\"Enabled\":" + (rigSiteOpen ? "true" : "false") + "},"
        + "{\"PlayfieldId\":" + OtherRkPlayfield + ",\"Site\":1,\"Name\":\"Far Field\",\"District\":\"Far Field\",\"MinLevel\":60,\"MaxLevel\":90,"
        + "\"CentreX\":2740,\"CentreZ\":4260,\"Enabled\":" + (farSiteOpen ? "true" : "false") + "}]}");

    [TestMethod]
    public void ASiteSwitchedOffIsSentClosedSoTheClientDrawsItsFieldAsNoTowerGround()
    {
        // Live bug (Lost Eden, 2026-12-20): 189 sites switched off in LandControl.json were left out of the list, so the
        // Lost Eden client, which greys a district only for a site sent with DisabledFlag, drew every one as an open field.
        string root = Path.Combine(Path.GetTempPath(), "lc-closed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            WriteSites(root, rigSiteOpen: true, farSiteOpen: false);
            var catalog = new LandControlCatalog(root);
            Assert.AreEqual(0, catalog.LoadProblems.Count, string.Join(" ", catalog.LoadProblems));
            using var rig = new LandRig(loaded: catalog);
            rig.Leader.OnClientHello(SessionOf(rig.Leader));
            SessionOf(rig.Leader).Sent.Clear();

            // The hello list names the closed site, on a playfield with no open site, as closed: its field and centre, no owner.
            rig.LandControl.SendSites(rig.Leader);
            LandControlSitesMessage[] sent = SiteMessages(rig.Leader);
            CollectionAssert.AreEqual(new[] { LcPlayfield, OtherRkPlayfield }, sent.Select(m => m.Playfield).ToArray(), "a playfield of closed sites is still sent");
            Assert.AreEqual(0, sent[0].Sites.Single().Flags & LostEden.Protocol.Messages.N3Messages.LandControlSite.DisabledFlag, "an open site is not closed");
            LostEden.Protocol.Messages.N3Messages.LandControlSite closed = sent[1].Sites.Single();
            Assert.AreEqual(LostEden.Protocol.Messages.N3Messages.LandControlSite.DisabledFlag, closed.Flags);
            Assert.AreEqual((OtherRkPlayfield * 1000 + 1, "Far Field", 60, 90, 2740f, 4260f), (closed.Id, closed.Name, closed.MinQl, closed.MaxQl, closed.X, closed.Z),
                "the client matches the name to its district");
            Assert.AreEqual((0, 0, 0, -1), (closed.ControllerQl, closed.OrgId, closed.Gas, closed.SecondsToChange));

            // A tower state on the closed site (another instance's write) shows nothing and is not sent.
            SessionOf(rig.Leader).Sent.Clear();
            rig.Store.Put(PlantedElsewhere(OtherRkPlayfield, DateTime.UtcNow.AddHours(-20), version: 21));
            rig.LandControl.SyncNow();
            rig.Settle();
            rig.LandControl.GasNow();
            rig.Settle();
            Assert.AreEqual(0, SiteMessages(rig.Leader).Length, "a closed site's tower state is not sent");
            rig.LandControl.SendSites(rig.Leader);
            Assert.AreEqual((LostEden.Protocol.Messages.N3Messages.LandControlSite.DisabledFlag, 0), (SiteMessages(rig.Leader)[1].Sites.Single().Flags,
                SiteMessages(rig.Leader)[1].Sites.Single().OrgId), "still closed, with no owner");

            // A LandControl.json reload closes the rig's site and opens the far one: the next gas tick sends both, once.
            WriteSites(root, rigSiteOpen: false, farSiteOpen: true);
            Assert.IsTrue(catalog.Reload().Ok);
            SessionOf(rig.Leader).Sent.Clear();
            rig.LandControl.GasNow();
            rig.Settle();
            sent = SiteMessages(rig.Leader);
            Assert.AreEqual(2, sent.Length, "each site whose state moved is sent");
            LostEden.Protocol.Messages.N3Messages.LandControlSite nowClosed = sent.Single(m => m.Playfield == LcPlayfield).Sites.Single();
            Assert.AreEqual(LostEden.Protocol.Messages.N3Messages.LandControlSite.DisabledFlag, nowClosed.Flags);
            LostEden.Protocol.Messages.N3Messages.LandControlSite opened = sent.Single(m => m.Playfield == OtherRkPlayfield).Sites.Single();
            Assert.AreEqual((0, 777, "Rivals", 60), (opened.Flags, opened.OrgId, opened.OrgName, opened.ControllerQl), "the opened site shows its tower");
            rig.LandControl.GasNow();
            rig.Settle();
            Assert.AreEqual(2, SiteMessages(rig.Leader).Length, "nothing more once shown");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    static Session SessionOf(Player player) => (Session)player.Session!;

    /// <summary>
    /// The values a stock client holds for <paramref name="id"/> after the FightModeUpdates in <paramref name="messages"/>,
    /// applied as Gamecode.dll does: the reader's checks (0x1011f8cd), bit2 removes the first entry of the id, else adds.
    /// </summary>
    static int[] ClientGas(IEnumerable<MessageBody> messages, int id)
    {
        var held = new List<int>();
        foreach (LostEden.Protocol.Messages.N3Messages.FightModeUpdate update in messages.OfType<LostEden.Protocol.Messages.N3Messages.FightModeUpdate>())
            foreach (FightModeName entry in update.Name)
            {
                byte flags = entry.Unknown2, value = entry.Unknown3;
                Assert.AreNotEqual(0, entry.Unknown1, "the client refuses an id of 0");
                Assert.AreEqual(0, value & 0xF8, "the client refuses a value above 7");
                if ((flags & 1) != 0)
                    Assert.IsTrue(value < 5, "an absolute value is 0..4");
                if (entry.Unknown1 != id)
                    continue;
                if ((flags & 4) != 0)
                {
                    if (held.Count > 0)
                        held.RemoveAt(0);
                }
                else
                {
                    Assert.AreEqual(1, flags & 1, "the site's gas is an absolute value");
                    held.Add(value);
                }
            }

        return held.ToArray();
    }

    [TestMethod]
    public void ATowerListEntryNamesItsRealTowerSoTheClientSwapsTheDummyForIt()
    {
        // Retail capture 2026-12-06 (running up to a Control Tower - Omni, then zoning): PlayfieldAllTowers lists every tower
        // as a dummy keyed 0xC354:<tower instance> naming the real tower's SimpleChar; the client draws the dummy until that
        // SimpleChar's full update arrives in range and hides it while the real tower is in view.
        using var rig = new LandRig();
        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
        rig.OnTick(() => rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller)));
        rig.Settle();
        LandControlTower standing = rig.LandControl.CachedSite(LcPlayfield, LcSite).Controller!;
        var towerNpc = new TowerNpc(new Identity(IdentityType.SimpleChar, 77005), rig.ItemBuilder)
        {
            Service = rig.LandControl, PlayfieldId = LcPlayfield, Site = LcSite, TowerId = standing.TowerId,
            TowerType = TowerTypes.Controller, Quality = 150, ItemLowId = ControllerItem, ItemHighId = ControllerItem, PlantedBy = LcLeaderId,
        };

        TowerInfo entry = rig.LandControl.TowerInfoOf(towerNpc);
        Assert.AreEqual(towerNpc.Identity, entry.TowerCharId, "the dummy names the real tower NPC the client swaps it for");
        Assert.AreEqual((IdentityType)0xC354, entry.PlaceholderId.Type, "the placeholder is retail's tower proxy type");
        Assert.AreEqual(unchecked((int)standing.TowerId), entry.PlaceholderId.Instance, "with the tower's own instance");
        Assert.AreNotEqual(IdentityType.SimpleChar, entry.PlaceholderId.Type, "so it can never name a dynel the client looks up");

        // The planted/destroyed updates key the same entry, so a later Destroyed removes this dummy.
        Assert.AreEqual(entry.PlaceholderId, LandControlService.ProxyIdentity(standing.TowerId));
    }

    // ------------------------------------------------------------------------------------------------ contracts out, new members

    [TestMethod]
    public void ALeaderTakesAContractBackOnceAndAMemberCannot()
    {
        using var rig = new LandRig();
        Item advantage = rig.GiveContract(rig.Leader, ContractItem, 100);
        var container = new Identity(IdentityType.Organization, LcOrganization);
        rig.OnTick(() => rig.LandControl.InstallContract(rig.Leader, container, rig.SlotOf(rig.Leader, advantage)));
        rig.Settle();
        int slot = rig.Store.LoadContracts().Single().Slot;

        rig.OnTick(() => Assert.IsTrue(rig.LandControl.RemoveContract(rig.Member, new Identity(IdentityType.Contract, slot), 0)));
        rig.Settle();
        Assert.AreEqual(1, rig.Store.LoadContracts().Count, "a member takes nothing out");

        // The same slot asked for twice, as a doubled drag.
        rig.OnTick(() =>
        {
            rig.LandControl.RemoveContract(rig.Leader, new Identity(IdentityType.Contract, slot), 0);
            rig.LandControl.RemoveContract(rig.Leader, new Identity(IdentityType.Contract, slot), 0);
        });
        rig.Settle();
        Assert.AreEqual(0, rig.Store.LoadContracts().Count, "the contract is out");
        Assert.AreEqual(1, rig.Leader.Inventory.Inventory.Content.Values.Count(i => i.LowId == ContractItem),
            "one advantage item back from one contract");
        Assert.AreEqual(0, rig.LandControl.RequestsInFlight(rig.Leader));
        Assert.AreEqual(0, rig.LandControl.TickStepsWaiting);
    }

    /// <summary>The leader's character is already saved for the move: an item put into that copy was lost with the contract.</summary>
    [TestMethod]
    public void AContractTakenOutOnTheWayToAnotherZoneServerStaysInstalled()
    {
        using var rig = new LandRig();
        Item advantage = rig.GiveContract(rig.Leader, ContractItem, 100);
        rig.OnTick(() => rig.LandControl.InstallContract(rig.Leader, new Identity(IdentityType.Organization, LcOrganization),
            rig.SlotOf(rig.Leader, advantage)));
        rig.Settle();
        int slot = rig.Store.LoadContracts().Single().Slot;

        rig.OnTick(() =>
        {
            rig.LandControl.RemoveContract(rig.Leader, new Identity(IdentityType.Contract, slot), 0);
            SessionOf(rig.Leader).State = ZoneEngine_New.Core.Network.SessionState.Loading;
        });
        rig.Settle();

        Assert.IsFalse(rig.Leader.Inventory.Inventory.Content.Values.Any(i => i.LowId == ContractItem), "nothing goes into the copy left behind");
        Assert.AreEqual(1, rig.Store.LoadContracts().Count, "the organization still has it");
        Assert.AreEqual(0, rig.LandControl.RequestsInFlight(rig.Leader));
    }

    [TestMethod]
    public void ANewMemberGetsTheContractsOnlyOnceTheActivationDelayHasPassed()
    {
        using var rig = new LandRig();
        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
        rig.OnTick(() => rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller)));
        rig.Settle();
        Item advantage = rig.GiveContract(rig.Leader, ContractItem, 100);
        rig.OnTick(() => rig.LandControl.InstallContract(rig.Leader, new Identity(IdentityType.Organization, LcOrganization),
            rig.SlotOf(rig.Leader, advantage)));
        rig.Settle();
        rig.Store.AgeContracts(TimeSpan.FromHours(3));
        rig.LandControl.SyncNow();
        rig.OnTick(() =>
        {
            rig.LandControl.ClientEntered(rig.Leader);
            rig.LandControl.ClientEntered(rig.Member);
        });
        rig.Settle();
        Assert.AreEqual(1, rig.Leader.LandControlContracts.Count, "a member of three days has the contract");
        Assert.AreEqual(0, rig.Member.LandControlContracts.Count, "a member who joined just now waits out the delay");
    }

    [TestMethod]
    public void AClientIsToldAContractIsOnWithTheByteSetAndOffWithItClear()
    {
        using var rig = new LandRig();
        Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
        rig.OnTick(() => rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller)));
        rig.Settle();
        Item advantage = rig.GiveContract(rig.Leader, ContractItem, 100);
        rig.OnTick(() => rig.LandControl.InstallContract(rig.Leader, new Identity(IdentityType.Organization, LcOrganization),
            rig.SlotOf(rig.Leader, advantage)));
        rig.Settle();
        rig.Store.AgeContracts(TimeSpan.FromHours(3));
        rig.LandControl.SyncNow();
        rig.OnTick(() => rig.LandControl.ClientEntered(rig.Leader));
        rig.Settle();

        // The stock client applies the advantage's effects for a set byte and takes them away for a clear one.
        OrgContractAdvantage on = Advantages(rig.Leader).Single();
        Assert.AreEqual((ContractItem, 100, true), (on.LowId, on.Ql, on.Active));

        SessionOf(rig.Leader).Packets.Clear();
        rig.OnTick(() => rig.LandControl.RemoveContract(rig.Leader, new Identity(IdentityType.Contract, rig.Store.LoadContracts().Single().Slot), 0));
        rig.Settle();
        OrgContractAdvantage off = Advantages(rig.Leader).Single();
        Assert.AreEqual((ContractItem, 100, false), (off.LowId, off.Ql, off.Active));
    }

    /// <summary>The advantage lines a client was sent, as its own library reads them.</summary>
    static OrgContractAdvantage[] Advantages(Player player)
        => SessionOf(player).Packets
            .Select(packet => new ZoneEngine_New.Core.Network.ZoneMessageCodec().Deserialize(packet).Body)
            .OfType<OrgServerMessage>().Select(message => message.IOrgServerMessage).OfType<OrgContractAdvantage>().ToArray();

    [TestMethod]
    public void ATowerOffTheClientsPlacementMapIsRefusedAndKeepsItsItem()
    {
        // 50 x 50 tiles of 4 m; only tile (25, 25), under (100, 100), is placeable.
        var bits = new byte[((50 + 7) >> 3) * 50];
        var map = new LandControlMapData { TilesX = 50, TilesZ = 50, Bits = bits };
        using (var rig = new LandRig(map: map))
        {
            rig.Leader.Position = new Vector3(60, 10, 60);
            Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
            rig.OnTick(() => Assert.IsFalse(rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller))));
            rig.Settle();
            Assert.IsFalse(rig.Store.Load(LcPlayfield, LcSite).IsOwned);
            Assert.AreEqual(0, rig.Persistence.Retired(controller.InstanceId));
        }

        bits[25 * ((50 + 7) >> 3) + (25 >> 3)] |= (byte)(1 << (25 & 7));
        Assert.IsTrue(map.CanPlaceAt(100, 100));
        Assert.IsFalse(map.CanPlaceAt(96, 100));
        using (var rig = new LandRig(map: map))
        {
            Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
            rig.OnTick(() => Assert.IsTrue(rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller))));
            rig.Settle();
            Assert.IsTrue(rig.Store.Load(LcPlayfield, LcSite).IsPlanted, "a controller on a placeable tile stands");
        }
    }

    [TestMethod]
    public void APaintedTileDecidesWhichSiteATowerIsPlantedIn()
    {
        // Site 1 is the rig's district ("Test Field", the whole playfield); site 2 is painted on tile (25, 25) only.
        byte[] tiles = new byte[50 * 50];
        tiles[25 * 50 + 25] = 2;
        string root = PaintedLandControl(tiles, PaintedSites);
        try
        {
            var catalog = new LandControlCatalog(root);
            CollectionAssert.AreEqual(Array.Empty<string>(), catalog.LoadProblems.ToArray());

            using (var rig = new LandRig(loaded: catalog))
            {
                // On the painted tile: the controller stands on site 2, though the district is site 1's.
                Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
                rig.OnTick(() => Assert.IsTrue(rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller))));
                rig.Settle();
                Assert.IsTrue(rig.Store.Load(LcPlayfield, 2).IsPlanted, "the painted site holds the controller");
                Assert.IsFalse(rig.Store.Load(LcPlayfield, LcSite).IsOwned, "the district's site is untouched");
                Assert.AreEqual(1, rig.Persistence.Retired(controller.InstanceId), "the tower item is spent once");
            }

            using (var rig = new LandRig(loaded: catalog))
            {
                // Off every painted tile: the district finds site 1, and the spot is refused; the item stays.
                rig.Leader.Position = new Vector3(60, 10, 60);
                Item controller = rig.GiveTower(rig.Leader, ControllerItem, TowerTypes.Controller, 150);
                rig.OnTick(() => Assert.IsFalse(rig.LandControl.Plant(rig.Leader, controller, rig.SlotOf(rig.Leader, controller))));
                rig.Settle();
                Assert.IsFalse(rig.Store.Load(LcPlayfield, LcSite).IsOwned);
                Assert.IsFalse(rig.Store.Load(LcPlayfield, 2).IsOwned);
                Assert.AreEqual(0, rig.Persistence.Retired(controller.InstanceId), "a refused tower keeps its item");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void SiteTilesThatFailACheckAreNotTrusted()
    {
        byte[] tiles = new byte[50 * 50];
        tiles[25 * 50 + 25] = 2;
        tiles[10 * 50 + 10] = 7; // no Sites row has site 7

        // A tile of a site with no row is unplaceable and names no site; the rest of the layer stands.
        string root = PaintedLandControl(tiles, PaintedSites);
        try
        {
            var catalog = new LandControlCatalog(root);
            Assert.IsTrue(catalog.LoadProblems.Any(p => p.Contains("site 7", StringComparison.Ordinal)), string.Join(" | ", catalog.LoadProblems));
            Assert.IsFalse(catalog.CanPlaceTowerAt(LcPlayfield, 42, 42), "a tile of an unknown site is not placeable");
            Assert.IsFalse(catalog.TryGetSiteAt(LcPlayfield, 42, 42, out _));
            Assert.IsTrue(catalog.TryGetSiteAt(LcPlayfield, 102, 101, out LandControlSite painted) && painted.Site == 2);
            Assert.IsTrue(catalog.CanPlaceTowerAt(LcPlayfield, 102, 101));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        tiles[10 * 50 + 10] = 0;
        byte[] gzip = Gzip(tiles);
        var broken = new (string Why, Func<string, string> Edit)[]
        {
            // bits says tile (0, 0) is placeable; siteTiles says it is no site's.
            ("disagree", json => json.Replace("\"bits\":\"AAAA", "\"bits\":\"AQAA", StringComparison.Ordinal)),
            ("not gzip", json => json.Replace(Convert.ToBase64String(gzip), Convert.ToBase64String(tiles), StringComparison.Ordinal)),
            ("short", json => json.Replace(Convert.ToBase64String(gzip), Convert.ToBase64String(Gzip(tiles[..100])), StringComparison.Ordinal)),
            ("long", json => json.Replace(Convert.ToBase64String(gzip), Convert.ToBase64String(Gzip(new byte[50 * 50 * 64])), StringComparison.Ordinal)),
        };
        foreach ((string why, Func<string, string> edit) in broken)
        {
            root = PaintedLandControl(tiles, PaintedSites, edit);
            try
            {
                var catalog = new LandControlCatalog(root);
                Assert.IsTrue(catalog.LoadProblems.Any(p => p.Contains("placed by district", StringComparison.Ordinal)),
                    why + ": " + string.Join(" | ", catalog.LoadProblems));
                Assert.IsFalse(catalog.TryGetSiteAt(LcPlayfield, 102, 101, out _), why + ": a dropped layer names no site");
                Assert.IsTrue(catalog.CanPlaceTowerAt(LcPlayfield, 102, 101), why + ": bits still place");
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    const string PaintedSites = "[{\"PlayfieldId\":505,\"Site\":1,\"Name\":\"Test Field\",\"District\":\"Test Field\",\"MinLevel\":10,\"MaxLevel\":300,"
        + "\"CentreX\":100,\"CentreZ\":100,\"Timing\":\"StaticEurope\"},"
        + "{\"PlayfieldId\":505,\"Site\":2,\"Name\":\"Painted Field\",\"District\":\"Painted Field\",\"MinLevel\":10,\"MaxLevel\":300,"
        + "\"CentreX\":100,\"CentreZ\":100,\"Timing\":\"StaticEurope\"}]";

    /// <summary>
    /// A GameData root with LandControl.json's <paramref name="sites"/> and the 50 x 50 schema 2 LandControlMap.json the
    /// site's playfield editor writes for <paramref name="tiles"/> (bits = tiles != 0), optionally edited.
    /// </summary>
    static string PaintedLandControl(byte[] tiles, string sites, Func<string, string>? edit = null)
    {
        const int Size = 50, RowBytes = (Size + 7) >> 3;
        var bits = new byte[RowBytes * Size];
        for (int z = 0; z < Size; z++)
            for (int x = 0; x < Size; x++)
                if (tiles[z * Size + x] != 0)
                    bits[z * RowBytes + (x >> 3)] |= (byte)(1 << (x & 7));
        string root = Path.Combine(Path.GetTempPath(), "lc-map-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Playfields", LcPlayfield.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        File.WriteAllText(Path.Combine(root, GameDataPaths.LandControlFileName), "{\"Sites\":" + sites + "}");
        string json = "{\"schemaVersion\":2,\"recordType\":1000008,\"recordId\":" + LcPlayfield + ",\"tileSize\":4,\"tilesX\":50,\"tilesZ\":50,"
            + "\"bits\":\"" + Convert.ToBase64String(bits) + "\",\"siteTiles\":\"" + Convert.ToBase64String(Gzip(tiles)) + "\"}";
        File.WriteAllText(Path.Combine(root, GameDataPaths.PlayfieldLandControlMapRelativePath(LcPlayfield)), edit == null ? json : edit(json));
        return root;
    }

    static byte[] Gzip(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.Optimal))
            gzip.Write(bytes);
        return output.ToArray();
    }

    [TestMethod]
    public void PulseTurretsDenyWhatTheirItemsSay()
    {
        Assert.AreEqual(TowerPulse.AntiAircraft, TowerPulses.ForTowerType(5), "Anti-Aircraft Pulse Turret");
        Assert.AreEqual(TowerPulse.Uncloak, TowerPulses.ForTowerType(6), "Uncloak Pulse Turret");
        Assert.AreEqual(TowerPulse.Treatment, TowerPulses.ForTowerType(3), "DNA-Stunning Pulse Turret");
        Assert.AreEqual(TowerPulse.None, TowerPulses.ForTowerType(TowerTypes.Controller));
        var kit = new ItemTemplate { Id = 1 };
        kit.Actions.Add(new ItemAction { ActionType = (int)ActionType.ToUse, Requirements = { new ItemRequirement { StatNumber = (int)CharacterStat.Treatment } } });
        Assert.IsTrue(TowerPulses.NeedsTreatment(kit), "a health kit needs Treatment");
        Assert.IsFalse(TowerPulses.NeedsTreatment(new ItemTemplate { Id = 2 }));
    }

    // ------------------------------------------------------------------------------------------------ rig

    sealed class LandRig : IDisposable
    {
        internal readonly Player Leader;
        internal readonly Player Member;
        internal readonly Logger Log = new();
        internal readonly MemoryLandControlStore Store;
        internal readonly Persistence Persistence = new();
        internal readonly LandControlService LandControl;
        internal readonly Templates Templates = new();
        internal readonly Items ItemBuilder = new();
        readonly ZoneEngine_New.Core.Playfield.Playfield _world = Blank<ZoneEngine_New.Core.Playfield.Playfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;
        readonly OrganizationService _organizations;
        readonly string _root;
        int _nextInstance = 910000;

        internal ZoneEngine_New.Core.Playfield.Playfield World => _world;

        /// <summary>Every line the service posted on a chat channel: (type, id, text).</summary>
        internal readonly List<(int Type, uint Id, string Text)> ChannelLines = [];

        /// <summary>The playfields the game data fake puts in the Shadowlands; every other one is on Rubi-Ka.</summary>
        internal readonly HashSet<int> ShadowlandsPlayfields = [];

        internal LandRig(SiteTiming timing = SiteTiming.StaticEurope, bool engineServices = false, LandControlMapData? map = null,
            LandControlCatalog? loaded = null)
        {
            string gameData = GameDataPaths.ResolveRuntimeRoot();
            OrganizationRules rules = OrganizationRules.Load(gameData, Log);
            if (!rules.Enabled)
                Assert.Inconclusive("Organizations are disabled in the runtime GameData at " + gameData + ": " + rules.DisabledReason);
            GoverningForm? form = rules.Forms.Values.FirstOrDefault(f => !f.SingleRank && f.LowestRank >= 3);
            if (form == null)
                Assert.Inconclusive("No governing form with four or more ranks in " + gameData);
            Log.Reset();

            // One land control district (index 1) covering the playfield's zone 0.
            _root = Path.Combine(Path.GetTempPath(), "lc-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_root, "Playfields", LcPlayfield.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            File.WriteAllText(Path.Combine(_root, GameDataPaths.PlayfieldDistrictsRelativePath(LcPlayfield)),
                "{\"zoneToDistrictMap\":\"AQ==\",\"districts\":[{\"districtIndex\":0,\"name\":\"Outside\",\"fightMode\":1},"
                + "{\"districtIndex\":1,\"name\":\"Test Field\",\"landControlMinLevel\":10,\"landControlMaxLevel\":300,\"fightMode\":1}]}");

            Items items = ItemBuilder;
            var catalog = loaded ?? new LandControlCatalog(new LandControlRules(), [TestSite(timing)],
                map == null ? null : new Dictionary<int, LandControlMapData> { [LcPlayfield] = map });
            Store = new MemoryLandControlStore((org, character) => org == LcOrganization && character == LcLeaderId ? (form.Id, 0, true)
                : org == LcOrganization && character == LcMemberId ? (form.Id, form.LowestRank, false) : null);
            IGameData gameDataFake = Fake<IGameData>((method, args) => method.Name switch
            {
                "get_Organizations" => rules,
                "get_RootPath" => gameData,
                nameof(IGameData.GetPlayfieldMetaData) => new PlayfieldMetaData
                {
                    UnknownV9A = ShadowlandsPlayfields.Contains((int)args![0]!) ? PlayfieldEntryFlags.ShadowlandsMetaDataBit : 0
                },
                // Every tower item's NPC hash has a template (the private NpcTemplates.json's tower hashes).
                nameof(IGameData.HasMobTemplate) => true,
                nameof(IGameData.TryResolveMobTemplate) => ResolveTowerTemplate(args!),
                "CanResolveMobHash" => true,
                "TryGetMobTemplate" => ResolveTowerTemplate([args![0], 1, null]) is true && (args[1] = new ZoneEngine_New.Core.Mobs.MobTemplate
                {
                    Hash = (string)args[0]!, Name = "Tower", MinLevel = 1, MaxLevel = 1,
                    Stats = new Dictionary<int, int> { [(int)CharacterStat.Level] = 1, [(int)CharacterStat.MaxHealth] = 1000 },
                }) != null,
                _ => throw new AssertFailedException("Unexpected game data call " + method.Name)
            });

            Leader = Online(LcLeaderId, "Leader", items);
            Member = Online(LcMemberId, "Member", items);
            foreach (Player player in new[] { Leader, Member })
                player.Organization = new PlayerOrganization(LcOrganization, "Notum Holders", "Member");

            var registry = new DynelRegistry();
            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", new Dictionary<int, Player> { [LcLeaderId] = Leader, [LcMemberId] = Member });
            Set(_manager, "_playfields", new Dictionary<int, ZoneEngine_New.Core.Playfield.Playfield> { [LcPlayfield] = _world });
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = LcPlayfield });
            Set(_world, "<ResourceId>k__BackingField", LcPlayfield);
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(_world, "_dynelRegistry", registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            Set(_world, "<Geometry>k__BackingField", new PlayfieldGeometryData());
            Set(_world, "<FightModes>k__BackingField", DistrictFightModes.Load(_root, LcPlayfield, Log));

            _flush = new InventoryFlushService(id => id == LcLeaderId ? Leader : id == LcMemberId ? Member : null, () => [Leader, Member], Persistence, Log);
            var ids = new Ids();
            var actions = new InventoryActionService(Persistence, _flush, ids, Log);
            var trades = new TradeService(Log, gameDataFake, Templates, new HashItemMinter(gameDataFake, Templates, items), ids, _flush, Persistence);
            IOrganizationStore organizationStore = Fake<IOrganizationStore>((method, _) => throw new AssertFailedException("Unexpected organization store call " + method.Name));
            _organizations = new OrganizationService(organizationStore, gameDataFake, new Lazy<PlayfieldManager>(() => _manager), Fake<IChatEngineLink>(), Log);
            var row = new OrgRow(LcOrganization, "Notum Holders", form.Id, LcLeaderId, string.Empty, string.Empty, string.Empty, 0, 0);
            // The leader has been a member for days; the member joined just now (contracts reach it after the delay).
            ((ConcurrentDictionary<int, OrgState>)Get(_organizations, "_cache"))[LcOrganization] = OrgState.From(row,
                [new(LcLeaderId, "Leader", 0, DateTime.UtcNow.AddDays(-3)), new(LcMemberId, "Member", form.LowestRank, DateTime.UtcNow)], rules);

            IChatEngineLink chat = Fake<IChatEngineLink>((method, args) =>
            {
                if (method.Name == nameof(IChatEngineLink.SendOrganizationMessage))
                    return true;
                if (method.Name == nameof(IChatEngineLink.SendChannelMessage))
                {
                    lock (ChannelLines)
                        ChannelLines.Add(((int)args![0]!, (uint)args[1]!, (string)args[3]!));
                    return true;
                }

                throw new AssertFailedException("Unexpected chat call " + method.Name);
            });
            LandControl = new LandControlService(Store, catalog, gameDataFake, items, Templates, actions, _flush, trades, _organizations,
                new Lazy<PlayfieldManager>(() => _manager), Log, chat) { SpawnsTowers = false };
            if (engineServices)
            {
                // The playfield's own service graph, as the engine builds it: the root land control service reaches it only
                // through PlayfieldManager (a hand-built graph hid a playfield without it, so every tower item failed to use).
                Set(_manager, "<Teams>k__BackingField", new ZoneEngine_New.Core.Teams.TeamService(null, () => DateTime.UtcNow, (_, action) => action()));
                Set(_manager, "<ItemTemplates>k__BackingField", Templates);
                Set(_manager, "<LandControl>k__BackingField", LandControl);
                Set(_world, "_playerHydrator", Blank<PlayerHydrator>());
                Set(_world, "_gameData", gameDataFake);
                Set(_world, "_items", items);
                Set(_world, "_hashItems", Blank<HashItemMinter>());
                Set(_world, "_inventoryRepository", Fake<IInventoryRepository>());
                Set(_world, "_instanceIds", ids);
                Set(_world, "_inventoryMoves", new InventoryMoveService(Log, _flush, actions));
                Set(_world, "_inventoryFlush", _flush);
                Set(_world, "_trades", trades);
                Set(_world, "_characterSnapshot", Blank<CharacterSnapshotService>());
                var build = (IServiceCollection)typeof(ZoneEngine_New.Core.Playfield.Playfield)
                    .GetMethod("BuildServices", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(_world, null)!;
                _services = build.BuildServiceProvider();
                registry = _services.GetRequiredService<DynelRegistry>();
                Set(_world, "_dynelRegistry", registry);
            }
            else
            {
                var locality = new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(LcPlayfield, null);
                _services = new ServiceCollection().AddSingleton(registry).AddSingleton(locality).AddSingleton(LandControl).AddSingleton(actions)
                    .AddSingleton(Blank<SpawnService>()).BuildServiceProvider();
            }

            Set(_world, "_serviceProvider", _services);
            foreach (Player player in new[] { Leader, Member })
            {
                player.Playfield = _world;
                player.Position = new Vector3(100, 10, 100);
                registry.Register(player);
            }

            // The tower items' NPC hashes as RDB has them (SMNE, SMMS).
            Templates.Known[ControllerItem] = new ItemTemplate { Id = ControllerItem, Name = "Control Tower - Neutral", Stats = { [CharacterStat.NpcHash] = 1397575237 } };
            Templates.Known[TurretItem] = new ItemTemplate { Id = TurretItem, Name = "Simple Missile Turret", Stats = { [CharacterStat.NpcHash] = 1397574995 } };
            Templates.Known[ContractItem] = new ItemTemplate { Id = ContractItem, Name = "Universal Advantage - Arcane Aim" };
            Templates.Known[ContractItem + 1] = new ItemTemplate { Id = ContractItem + 1, Name = "Universal Advantage - Other" };
            LandControl.Start(timers: false);
            Log.Reset();
        }

        /// <summary>TryResolveMobTemplate(hash, level, out template): a bare template of the hash at the level.</summary>
        static object ResolveTowerTemplate(object?[] args)
        {
            int level = args[1] is int requested ? requested : 1;
            args[2] = new ZoneEngine_New.Core.Mobs.MobTemplate
            {
                Hash = (string)args[0]!, Name = "Tower", MinLevel = level, MaxLevel = level,
                Stats = new Dictionary<int, int> { [(int)CharacterStat.Level] = level, [(int)CharacterStat.MaxHealth] = 1000 },
            };
            return true;
        }

        Player Online(int id, string name, Items items)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Log, items) { FirstName = name, Name = name };
            player.Inventory.Apply(new CharacterHydrationResult(), id, items);
            player.Stats.Set(CharacterStat.Level, 200);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            var session = new Session();
            player.EnterOnline(session);
            session.BindPlayer(player);
            return player;
        }

        /// <summary>An online level 200 player of another organization and side, standing at the site's centre.</summary>
        internal Player Attacker(int id, string name, int organizationId, string organizationName, int side)
        {
            Player player = Online(id, name, ItemBuilder);
            player.Organization = new PlayerOrganization(organizationId, organizationName, "Member");
            player.Stats.Set(CharacterStat.Side, side);
            player.Playfield = _world;
            player.Position = new Vector3(100, 10, 100);
            return player;
        }

        internal Item GiveTower(Player player, int itemId, int towerType, int quality)
        {
            // As items.dat has it (Control Tower - Clan 202920): one OnUse LandControlCreate on the user.
            var template = new ItemTemplate { Id = itemId, Quality = quality, Stats = { [CharacterStat.TowerType] = towerType } };
            template.SpellList[EventType.OnUse] = [new ItemSpell { FunctionType = (int)FunctionType.LandControlCreate }];
            return Give(player, itemId, quality, template);
        }

        internal Item GiveContract(Player player, int itemId, int quality)
        {
            var template = new ItemTemplate { Id = itemId, Quality = quality };
            template.SpellList[EventType.OnUse] = [new ItemSpell { FunctionType = (int)FunctionType.ScalingModify, Arguments = { 111, 36 } }];
            return Give(player, itemId, quality, template);
        }

        /// <summary>
        /// An Emergency Defense Shield Neutralizer as RDB 204180 has it: OnUse DisableDefenseShield, GfxEffect, LockSkill Field
        /// Quantum Physics 300 s, then SystemText "You disable the defense shield.", all on the user.
        /// </summary>
        internal Item GiveNeutralizer(Player player, int quality)
        {
            var template = new ItemTemplate { Id = NeutralizerItem, Quality = quality };
            template.SpellList[EventType.OnUse] =
            [
                new ItemSpell { FunctionType = (int)FunctionType.DisableDefenseShield, Target = (int)ItemTarget.User },
                new ItemSpell { FunctionType = (int)FunctionType.GfxEffect, Target = (int)ItemTarget.User, Arguments = { 13600, 100, 100, 255, 255, 255, 255 } },
                new ItemSpell { FunctionType = (int)FunctionType.LockSkill, Target = (int)ItemTarget.User, Arguments = { NeutralizerLockedSkill, 300 } },
                new ItemSpell { FunctionType = (int)FunctionType.SystemText, Target = (int)ItemTarget.User, Arguments = { "You disable the defense shield." } },
            ];
            return Give(player, NeutralizerItem, quality, template);
        }

        const int NeutralizerItem = 204180;

        Item Give(Player player, int itemId, int quality, ItemTemplate template)
        {
            var item = new Item { LowId = itemId, HighId = itemId, Quality = quality, StackCount = 1, Identity = Identity.None, Definition = template };
            item.AssignInstanceId(Interlocked.Increment(ref _nextInstance));
            item.IsPersisted = true;
            Container page = player.Inventory.Inventory;
            Assert.IsTrue(page.Add(page.FindFreeSlot(), item));
            return item;
        }

        internal Identity SlotOf(Player player, Item item)
            => new(IdentityType.Inventory, player.Inventory.Inventory.Content.Single(entry => ReferenceEquals(entry.Value, item)).Key);

        internal void OnTick(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        void Drain() => OnTick(() => ((PlayfieldInboundQueue)Get(_world, "_inbound")).Drain(null!, null!, _world));

        /// <summary>Runs the site queues, the ticks and both lanes until nothing more happens.</summary>
        internal void Settle()
        {
            for (int i = 0; i < 20; i++)
            {
                Assert.IsTrue(LandControl.WhenIdle().Wait(TimeSpan.FromSeconds(10)), "site queues finish");
                Drain();
                _flush.HardFlush(Leader);
                _flush.HardFlush(Member);
                Assert.IsTrue(LandControl.WhenIdle().Wait(TimeSpan.FromSeconds(10)), "site queues finish");
                Drain();
            }
        }

        public void Dispose()
        {
            LandControl.Dispose();
            _organizations.Dispose();
            _flush.Dispose();
            _services.Dispose();
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>
    /// The MySQL store's rules in memory: one lock stands for the row locks, a version per site, pending towers and
    /// contracts that only a confirmation makes count.
    /// </summary>
    sealed class MemoryLandControlStore(Func<int, int, (int Form, int Rank, bool Leader)?> membership) : ILandControlStore
    {
        readonly object _lock = new();
        readonly Dictionary<(int, int), LandControlSiteState> _sites = new();
        readonly List<LandControlContract> _contracts = [];
        long _nextTower = 1;

        static DateTime Now => DateTime.UtcNow;

        /// <summary>Puts a site as stored (tests set up a held site directly).</summary>
        internal void Put(LandControlSiteState state)
        {
            lock (_lock)
                _sites[state.Key] = state;
        }

        /// <summary>Makes every installed contract this much older (its activation delay passes).</summary>
        internal void AgeContracts(TimeSpan by)
        {
            lock (_lock)
                for (int i = 0; i < _contracts.Count; i++)
                    _contracts[i] = _contracts[i] with { InstalledAtUtc = _contracts[i].InstalledAtUtc - by };
        }

        internal void SetContractQuality(int slot, int quality)
        {
            lock (_lock)
            {
                int at = _contracts.FindIndex(c => c.Slot == slot);
                _contracts[at] = _contracts[at] with { Quality = quality };
            }
        }

        LandControlSiteState Get(int playfieldId, int site)
            => _sites.TryGetValue((playfieldId, site), out LandControlSiteState? state) ? state : new LandControlSiteState(playfieldId, site);

        LandControlSiteState Save(LandControlSiteState state)
        {
            LandControlSiteState previous = Get(state.PlayfieldId, state.Site);
            LandControlSiteState next = Copy(state, previous.Version + 1);
            _sites[next.Key] = next;
            return next;
        }

        static LandControlSiteState Copy(LandControlSiteState s, long version) => new(s.PlayfieldId, s.Site)
        {
            OrganizationId = s.OrganizationId, OrganizationName = s.OrganizationName, Side = s.Side, ControllerQuality = s.ControllerQuality,
            PlantedAtUtc = s.PlantedAtUtc, PlantedBy = s.PlantedBy, LastOrgAttackUtc = s.LastOrgAttackUtc, ShieldDisabledAtUtc = s.ShieldDisabledAtUtc,
            ShieldDisabledBy = s.ShieldDisabledBy, LostAtUtc = s.LostAtUtc, LoserOrganizationId = s.LoserOrganizationId,
            LostTerminated = s.LostTerminated, LoserSide = s.LoserSide, Version = version, Towers = s.Towers.ToArray(),
        };

        static LandControlSiteState Released(LandControlSiteState s, int? loser, DateTime? lost) => new(s.PlayfieldId, s.Site)
        {
            LostAtUtc = lost ?? s.LostAtUtc, LoserOrganizationId = lost == null ? s.LoserOrganizationId : loser, Version = s.Version,
        };

        public IReadOnlyList<LandControlSiteState> LoadAll()
        {
            lock (_lock)
                return _sites.Values.ToArray();
        }

        public LandControlSiteState Load(int playfieldId, int site)
        {
            lock (_lock)
                return Get(playfieldId, site);
        }

        public IReadOnlyDictionary<(int PlayfieldId, int Site), long> Versions()
        {
            lock (_lock)
                return _sites.ToDictionary(p => p.Key, p => p.Value.Version);
        }

        public TowerReserveResult ReserveTower(LandControlSite definition, TowerPlacementRequest request, Func<int, string> familyOf,
            LandControlRules rules, ControllerPermission permission)
        {
            lock (_lock)
            {
                if (membership(request.OrganizationId, request.CharacterId) is not { } member)
                    return new TowerReserveResult(TowerBuildRefusal.NotMember, 0, null);
                LandControlSiteState site = Get(definition.PlayfieldId, definition.Site);
                var organizationSites = _sites.Values.Where(s => s.OrganizationId == request.OrganizationId && s.Key != site.Key).ToArray();
                var planterTowers = _sites.Values.SelectMany(s => s.Towers).Where(t => t.PlantedBy == request.CharacterId).ToArray();
                TowerPlacementRequest checkedRequest = request with { MayPlantController = permission(member.Form, member.Rank, member.Leader) };
                TowerBuildRefusal refusals = TowerPlacement.Check(checkedRequest, definition, site, organizationSites, planterTowers, familyOf, rules, Now);
                if (refusals != TowerBuildRefusal.None)
                    return new TowerReserveResult(refusals, 0, null);
                var tower = new LandControlTower(_nextTower++, request.TowerType, request.ItemLowId, request.ItemHighId, request.Quality,
                    request.X, request.Y, request.Z, request.CharacterId, true, Now);
                LandControlSiteState next = request.TowerType == TowerTypes.Controller
                    ? new LandControlSiteState(site.PlayfieldId, site.Site)
                    {
                        OrganizationId = request.OrganizationId, OrganizationName = "Notum Holders", Side = request.Side, ControllerQuality = request.Quality,
                        PlantedBy = request.CharacterId, LostAtUtc = site.LostAtUtc, LoserOrganizationId = site.LoserOrganizationId,
                        Version = site.Version, Towers = [tower],
                    }
                    : Copy(site, site.Version) is var copy ? new LandControlSiteState(site.PlayfieldId, site.Site)
                    {
                        OrganizationId = copy.OrganizationId, OrganizationName = copy.OrganizationName, Side = copy.Side,
                        ControllerQuality = copy.ControllerQuality, PlantedAtUtc = copy.PlantedAtUtc, PlantedBy = copy.PlantedBy,
                        LastOrgAttackUtc = copy.LastOrgAttackUtc, ShieldDisabledAtUtc = copy.ShieldDisabledAtUtc, ShieldDisabledBy = copy.ShieldDisabledBy,
                        LostAtUtc = copy.LostAtUtc, LoserOrganizationId = copy.LoserOrganizationId, Version = copy.Version,
                        Towers = copy.Towers.Append(tower).ToArray(),
                    } : null!;
                return new TowerReserveResult(TowerBuildRefusal.None, tower.TowerId, Save(next));
            }
        }

        public bool ConfirmTower(int playfieldId, int site, long towerId)
        {
            lock (_lock)
            {
                LandControlSiteState state = Get(playfieldId, site);
                LandControlTower? tower = state.Towers.FirstOrDefault(t => t.TowerId == towerId);
                if (tower == null)
                    return false;
                if (!tower.Pending)
                    return true;
                LandControlSiteState next = Copy(state, state.Version);
                Save(new LandControlSiteState(playfieldId, site)
                {
                    OrganizationId = next.OrganizationId, OrganizationName = next.OrganizationName, Side = next.Side, ControllerQuality = next.ControllerQuality,
                    PlantedAtUtc = tower.IsController ? Now : next.PlantedAtUtc, PlantedBy = next.PlantedBy, LastOrgAttackUtc = next.LastOrgAttackUtc,
                    ShieldDisabledAtUtc = next.ShieldDisabledAtUtc, ShieldDisabledBy = next.ShieldDisabledBy, LostAtUtc = next.LostAtUtc,
                    LoserOrganizationId = next.LoserOrganizationId, Version = next.Version,
                    Towers = next.Towers.Select(t => t.TowerId == towerId ? t with { Pending = false } : t).ToArray(),
                });
                return true;
            }
        }

        public LandControlSiteState AbandonTower(int playfieldId, int site, long towerId)
        {
            lock (_lock)
            {
                LandControlSiteState state = Get(playfieldId, site);
                LandControlTower? tower = state.Towers.FirstOrDefault(t => t.TowerId == towerId && t.Pending);
                if (tower == null)
                    return state;
                if (tower.IsController)
                    return Save(Released(state, null, null));
                LandControlSiteState copy = Copy(state, state.Version);
                return Save(new LandControlSiteState(playfieldId, site)
                {
                    OrganizationId = copy.OrganizationId, OrganizationName = copy.OrganizationName, Side = copy.Side, ControllerQuality = copy.ControllerQuality,
                    PlantedAtUtc = copy.PlantedAtUtc, PlantedBy = copy.PlantedBy, Version = copy.Version,
                    Towers = copy.Towers.Where(t => t.TowerId != towerId).ToArray(),
                });
            }
        }

        public TowerDestroyResult DestroyTower(int playfieldId, int site, long towerId)
        {
            lock (_lock)
            {
                LandControlSiteState state = Get(playfieldId, site);
                LandControlTower? tower = state.Towers.FirstOrDefault(t => t.TowerId == towerId);
                if (tower == null)
                    return new TowerDestroyResult(false, false, null, state);
                if (tower.IsController)
                    return new TowerDestroyResult(true, true, state.OrganizationId, Save(Released(state, state.OrganizationId, Now)));
                LandControlSiteState copy = Copy(state, state.Version);
                LandControlSiteState next = Save(new LandControlSiteState(playfieldId, site)
                {
                    OrganizationId = copy.OrganizationId, OrganizationName = copy.OrganizationName, Side = copy.Side, ControllerQuality = copy.ControllerQuality,
                    PlantedAtUtc = copy.PlantedAtUtc, PlantedBy = copy.PlantedBy, Version = copy.Version,
                    Towers = copy.Towers.Where(t => t.TowerId != towerId).ToArray(),
                });
                return new TowerDestroyResult(true, false, null, next);
            }
        }

        public TowerDestroyResult TerminateTower(int playfieldId, int site, long towerId, int characterId)
        {
            lock (_lock)
            {
                LandControlSiteState state = Get(playfieldId, site);
                return state.Towers.Any(t => t.TowerId == towerId && t.MayBeTerminatedBy(characterId))
                    ? DestroyTower(playfieldId, site, towerId)
                    : new TowerDestroyResult(false, false, null, state);
            }
        }

        public IReadOnlyList<(int PlayfieldId, int Site)> RecordAttack(int organizationId)
        {
            lock (_lock)
            {
                var keys = _sites.Values.Where(s => s.OrganizationId == organizationId).Select(s => s.Key).ToArray();
                foreach ((int, int) key in keys)
                {
                    LandControlSiteState state = _sites[key];
                    LandControlSiteState copy = Copy(state, state.Version);
                    Save(new LandControlSiteState(key.Item1, key.Item2)
                    {
                        OrganizationId = copy.OrganizationId, OrganizationName = copy.OrganizationName, Side = copy.Side,
                        ControllerQuality = copy.ControllerQuality, PlantedAtUtc = copy.PlantedAtUtc, PlantedBy = copy.PlantedBy,
                        LastOrgAttackUtc = Now, Version = copy.Version, Towers = copy.Towers,
                    });
                }

                return keys;
            }
        }

        public LandControlSiteState? DisableShield(int playfieldId, int site, int characterId)
        {
            lock (_lock)
            {
                LandControlSiteState state = Get(playfieldId, site);
                if (!state.IsPlanted)
                    return null;
                LandControlSiteState copy = Copy(state, state.Version);
                return Save(new LandControlSiteState(playfieldId, site)
                {
                    OrganizationId = copy.OrganizationId, OrganizationName = copy.OrganizationName, Side = copy.Side, ControllerQuality = copy.ControllerQuality,
                    PlantedAtUtc = copy.PlantedAtUtc, PlantedBy = copy.PlantedBy, LastOrgAttackUtc = copy.LastOrgAttackUtc,
                    ShieldDisabledAtUtc = Now, ShieldDisabledBy = characterId, Version = copy.Version, Towers = copy.Towers,
                });
            }
        }

        public IReadOnlyList<LandControlSiteState> RemoveTowersOf(int characterId)
        {
            lock (_lock)
            {
                var changed = new List<LandControlSiteState>();
                foreach (LandControlSiteState state in _sites.Values.Where(s => s.Towers.Any(t => t.PlantedBy == characterId)).ToArray())
                {
                    if (state.Towers.Any(t => t.PlantedBy == characterId && t.IsController))
                    {
                        changed.Add(Save(Released(state, state.OrganizationId, Now)));
                        continue;
                    }

                    LandControlSiteState copy = Copy(state, state.Version);
                    changed.Add(Save(new LandControlSiteState(state.PlayfieldId, state.Site)
                    {
                        OrganizationId = copy.OrganizationId, OrganizationName = copy.OrganizationName, Side = copy.Side,
                        ControllerQuality = copy.ControllerQuality, PlantedAtUtc = copy.PlantedAtUtc, PlantedBy = copy.PlantedBy, Version = copy.Version,
                        Towers = copy.Towers.Where(t => t.PlantedBy != characterId).ToArray(),
                    }));
                }

                return changed;
            }
        }

        /// <summary>The organizations that still exist (a disbanded one is removed here).</summary>
        internal readonly HashSet<int> Organizations = [LcOrganization, 777];

        public IReadOnlyList<LandControlSiteState> RemoveOrphaned()
        {
            lock (_lock)
            {
                var changed = new List<LandControlSiteState>();
                foreach (LandControlSiteState state in _sites.Values.Where(s => s.IsOwned).ToArray())
                {
                    int organization = state.OrganizationId!.Value;
                    if (!Organizations.Contains(organization))
                    {
                        if (Release(state.PlayfieldId, state.Site) is { } released)
                            changed.Add(released);
                        continue;
                    }

                    foreach (int planter in state.Towers.Select(t => t.PlantedBy).Distinct()
                        .Where(id => organization == LcOrganization && membership(organization, id) == null).ToArray())
                        changed.AddRange(RemoveTowersOf(planter));
                }

                return changed;
            }
        }

        public LandControlSiteState? Release(int playfieldId, int site)
        {
            lock (_lock)
            {
                LandControlSiteState state = Get(playfieldId, site);
                return state.IsOwned ? Save(Released(state, state.OrganizationId, Now)) : null;
            }
        }

        public TowerTerminateResult Terminate(LandControlSite definition, int organizationId, int characterId, LandControlRules rules,
            ControllerPermission permission)
        {
            lock (_lock)
            {
                if (membership(organizationId, characterId) is not { } member)
                    return new TowerTerminateResult(TowerTerminateStatus.NotMember, null);
                if (!permission(member.Form, member.Rank, member.Leader))
                    return new TowerTerminateResult(TowerTerminateStatus.RankTooLow, null);
                LandControlSiteState state = Get(definition.PlayfieldId, definition.Site);
                if (!state.IsPlanted || state.OrganizationId != organizationId)
                    return new TowerTerminateResult(TowerTerminateStatus.NotOwner, state);
                if (!state.InTerminateWindow(Now, definition.Timing, rules))
                    return new TowerTerminateResult(TowerTerminateStatus.OutsideWindow, state);
                LandControlSiteState released = new(state.PlayfieldId, state.Site)
                {
                    LostAtUtc = Now, LoserOrganizationId = organizationId, LostTerminated = true, LoserSide = state.Side, Version = state.Version,
                };
                return new TowerTerminateResult(TowerTerminateStatus.Terminated, Save(released));
            }
        }

        public IReadOnlyList<(int PlayfieldId, int Site, long TowerId)> StalePending(TimeSpan olderThan) => [];

        public IReadOnlyList<LandControlContract> LoadContracts()
        {
            lock (_lock)
                return _contracts.ToArray();
        }

        public ContractReserveResult ReserveContract(int organizationId, int characterId, int itemLowId, int itemHighId, int quality, string family,
            Func<int, string> familyOf)
        {
            lock (_lock)
            {
                if (membership(organizationId, characterId) is not { Leader: true })
                    return new ContractReserveResult(ContractReserveStatus.NotLeader, -1);
                var mine = _contracts.Where(c => c.OrganizationId == organizationId).ToArray();
                if (mine.Any(c => familyOf(c.ItemLowId) == family))
                    return new ContractReserveResult(ContractReserveStatus.AlreadyInstalled, -1);
                int slot = Enumerable.Range(0, LandControlLimits.ContractSlots).Where(s => mine.All(c => c.Slot != s)).DefaultIfEmpty(-1).First();
                if (slot < 0)
                    return new ContractReserveResult(ContractReserveStatus.Full, -1);
                _contracts.Add(new LandControlContract(organizationId, slot, itemLowId, itemHighId, quality, characterId, Now, true));
                return new ContractReserveResult(ContractReserveStatus.Reserved, slot);
            }
        }

        public bool ConfirmContract(int organizationId, int slot)
        {
            lock (_lock)
            {
                int at = _contracts.FindIndex(c => c.OrganizationId == organizationId && c.Slot == slot);
                if (at < 0)
                    return false;
                _contracts[at] = _contracts[at] with { Pending = false, InstalledAtUtc = Now };
                return true;
            }
        }

        public void AbandonContract(int organizationId, int slot)
        {
            lock (_lock)
                _contracts.RemoveAll(c => c.OrganizationId == organizationId && c.Slot == slot && c.Pending);
        }

        public int AbandonStaleContracts(TimeSpan olderThan) => 0;

        public LandControlContract? RemoveContract(int organizationId, int slot, int characterId)
        {
            lock (_lock)
            {
                if (membership(organizationId, characterId) is not { Leader: true })
                    return null;
                int at = _contracts.FindIndex(c => c.OrganizationId == organizationId && c.Slot == slot && !c.Pending);
                if (at < 0)
                    return null;
                LandControlContract removed = _contracts[at];
                _contracts.RemoveAt(at);
                return removed;
            }
        }

        public void RestoreContract(LandControlContract contract)
        {
            lock (_lock)
            {
                var taken = _contracts.Where(c => c.OrganizationId == contract.OrganizationId).Select(c => c.Slot).ToHashSet();
                int slot = !taken.Contains(contract.Slot) ? contract.Slot
                    : Enumerable.Range(0, LandControlLimits.ContractSlots).First(s => !taken.Contains(s));
                _contracts.Add(contract with { Slot = slot, Pending = false });
            }
        }
    }
}
