namespace ZoneEngine_New.Tests;

using System;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.LandControl;

/// <summary>
/// Bug #959: an organization holding a QL 215 (Type VI) field could not plant a QL 200 (Type V) control tower, as if the
/// two read as one type. The field types differ; the "one tower of each kind per planter" rule was refusing it, because
/// every control tower of a side shares one name and the planter already stood one. A control tower is the
/// organization's, held to the controller limits, not one of the planter's own towers.
/// </summary>
[TestClass]
public sealed class ControlTowerPlanterUniqueTests
{
    const int Playfield = 505;
    const int Organization = 5151;
    const int Planter = 62001;
    const int ControllerItem = 202929;
    const int TurretItem = 203044;

    static readonly LandControlRules Rules = new();
    static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    static string Family(int id) => id == ControllerItem ? "Control Tower - Clan" : id == TurretItem ? "Simple Missile Turret" : "Other " + id;

    static LandControlSite Site(int site) => new()
    {
        PlayfieldId = Playfield, Site = site, Name = "Field " + site, District = "Field " + site, MinLevel = 10, MaxLevel = 300,
        CentreX = 100, CentreZ = 100, Timing = SiteTiming.StaticEurope, Enabled = true,
    };

    static TowerPlacementRequest Controller(int quality)
        => new(Planter, 200, 1, Organization, true, TowerTypes.Controller, ControllerItem, ControllerItem, quality,
            Family(ControllerItem), 100, 10, 100);

    [TestMethod]
    public void APlanterWhoseOrganizationHoldsATypeSixFieldPlantsATypeFiveControlTower()
    {
        Assert.AreNotEqual(Rules.FieldTypeOf(215), Rules.FieldTypeOf(200), "QL 215 and QL 200 are different field types");

        LandControlTower standing = new(1, TowerTypes.Controller, ControllerItem, ControllerItem, 215, 100, 10, 100, Planter, false, Now.AddDays(-1));
        LandControlSiteState typeSix = new(Playfield, 1)
        {
            OrganizationId = Organization, OrganizationName = "Notum Holders", Side = 1, ControllerQuality = 215,
            PlantedAtUtc = Now.AddDays(-1), PlantedBy = Planter, Towers = [standing],
        };
        var free = new LandControlSiteState(Playfield, 2);

        TowerBuildRefusal refusals = TowerPlacement.Check(Controller(200), Site(2), free, [typeSix], [standing], Family, Rules, Now);

        Assert.AreEqual(TowerBuildRefusal.None, refusals, "refused: " + TowerPlacement.First(refusals));
    }

    [TestMethod]
    public void TheSameFieldTypeTwiceIsStillRefusedAndAPlantersOwnTurretStaysUnique()
    {
        LandControlTower standing = new(1, TowerTypes.Controller, ControllerItem, ControllerItem, 215, 100, 10, 100, Planter, false, Now.AddDays(-1));
        LandControlSiteState typeSix = new(Playfield, 1)
        {
            OrganizationId = Organization, OrganizationName = "Notum Holders", Side = 1, ControllerQuality = 215,
            PlantedAtUtc = Now.AddDays(-1), PlantedBy = Planter, Towers = [standing],
        };
        var free = new LandControlSiteState(Playfield, 2);

        Assert.IsTrue(TowerPlacement.Check(Controller(220), Site(2), free, [typeSix], [standing], Family, Rules, Now)
            .HasFlag(TowerBuildRefusal.ControllerTypeLimit), "a second Type VI field");

        LandControlTower turret = new(2, TowerTypes.Turret, TurretItem, TurretItem, 150, 160, 10, 100, Planter, false, Now);
        var another = new TowerPlacementRequest(Planter, 200, 1, Organization, false, TowerTypes.Turret, TurretItem, TurretItem, 150,
            Family(TurretItem), 130, 10, 130);
        Assert.IsTrue(TowerPlacement.Check(another, Site(1), typeSix, [], [standing, turret], Family, Rules, Now)
            .HasFlag(TowerBuildRefusal.UniqueTower), "one turret of a kind per planter");
    }
}
