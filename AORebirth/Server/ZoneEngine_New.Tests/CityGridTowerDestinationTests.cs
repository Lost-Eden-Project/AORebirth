namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol;
using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Cities;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.LandControl;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// The Grid's Exit to Controller offers the organization's tower fields on the player's path: stepping into it lists
/// every field the organization holds with a standing control tower, before its city, as retail does (capture
/// 20261130-015420Z: the district's name, the controller's QL and the field type), and the client's answer takes the
/// character beside that control tower. Fails if a field the organization does not hold is offered, if an answer moves
/// the character with a row not offered, or after the field was lost or its control tower replaced.
/// </summary>
public sealed partial class CityPlotTests
{
    const int GridControllerQuality = 175;
    const long GridControllerId = 4711;

    /// <summary>The test field's control tower, 40 m west of the field's centre (100, 100).</summary>
    static LandControlSiteState HeldField(int organizationId, long controllerId = GridControllerId, long version = 1)
        => new(LcPlayfield, LcSite)
        {
            Version = version, OrganizationId = organizationId, OrganizationName = "Lost Eden", ControllerQuality = GridControllerQuality,
            PlantedAtUtc = DateTime.UtcNow.AddDays(-2),
            Towers = [new(controllerId, TowerTypes.Controller, ControllerItem, ControllerItem, GridControllerQuality, 60, 10, 100, BuyerId, false,
                DateTime.UtcNow.AddDays(-2))],
        };

    /// <summary>A land rig whose store knows both organizations: the orphan guard gives up a field of one it does not know.</summary>
    static LandRig NewLandRig()
    {
        var land = new LandRig();
        land.Store.Organizations.UnionWith([OrganizationId, OrganizationId + 1]);
        return land;
    }

    [TestMethod]
    public void TheExitToControllerOffersTheOrganizationsTowerFieldsBeforeItsCityAndLandsBesideTheControlTower()
    {
        using var rig = new Rig(grid: GridWithDoor());
        using var land = NewLandRig();
        BuildGridHouse(rig);
        rig.HostAlso(LcPlayfield);
        land.Store.Put(HeldField(OrganizationId));
        land.LandControl.SyncNow();
        using var scene = new GridScene(rig, rig.Member, land.LandControl);
        rig.Member.Stats.Set(CharacterStat.ExternalPlayfieldInstance, Playfield, StatDetail.Base);

        GridDestinationSelectMessage window = scene.StepIn();
        Assert.AreEqual(2, window.Destinations.Count, "the tower field and the city");
        GridDestination field = window.Destinations[0];
        Assert.AreEqual(LcPlayfield, field.Unknown1, "the row names the field's playfield");
        Assert.AreEqual(new Identity(CityService.GridTowerType, (int)GridControllerId), field.Identity, "and its control tower");
        Assert.AreEqual("Test Field", field.Name, "under the district's name");
        Assert.AreEqual(GridControllerQuality, field.Unknown2, "the controller's QL, as retail sends it");
        Assert.AreEqual(4, field.Unknown3, "the field type (QL 175 is a type IV field, as retail's row has it)");
        Assert.AreEqual(CityService.CityGridTerminalName, window.Destinations[1].Name, "the city comes last");

        scene.Answer(Pick(window, 0));
        scene.Answer(Closed(window));
        scene.Answer(Pick(window, 0));

        var move = scene.Transfers.Single();
        Assert.AreSame(rig.Field, move.World, "the member goes to the field's playfield");
        Assert.AreEqual(60 + CityService.GridTowerClearance, move.Landing.x, 0.001, "beside the control tower, towards the field's centre");
        Assert.AreEqual(10, move.Landing.y, 0.001);
        Assert.AreEqual(100, move.Landing.z, 0.001);
        Assert.AreEqual(0, rig.Member.Stats.GetOrZero(CharacterStat.ExternalPlayfieldInstance), "no door back into the Grid is kept");
    }

    [TestMethod]
    public void OnlyTheOrganizationsOwnStandingControlTowersAreOffered()
    {
        using var rig = new Rig(grid: GridWithDoor());
        using var land = NewLandRig();
        rig.HostAlso(LcPlayfield);

        // Another organization's field, and no Grid House: nothing to offer.
        land.Store.Put(HeldField(OrganizationId + 1));
        land.LandControl.SyncNow();
        using (var scene = new GridScene(rig, rig.Member, land.LandControl))
        {
            int texts = scene.Texts;
            scene.Step(AtExitToController);
            Assert.AreEqual(0, scene.Windows.Count, "another organization's field is not offered");
            Assert.AreEqual(texts + 1, scene.Texts, "the member is told why");
        }

        // The organization's field while its control tower is still being planted.
        LandControlSiteState pending = HeldField(OrganizationId, version: 2);
        land.Store.Put(new LandControlSiteState(LcPlayfield, LcSite)
        {
            Version = 2, OrganizationId = OrganizationId, ControllerQuality = GridControllerQuality, PlantedAtUtc = pending.PlantedAtUtc,
            Towers = [pending.Towers[0] with { Pending = true }],
        });
        land.LandControl.SyncNow();
        using (var scene = new GridScene(rig, rig.Member, land.LandControl))
        {
            scene.Step(AtExitToController);
            Assert.AreEqual(0, scene.Windows.Count, "a control tower still being planted is no destination");
        }

        // Standing: the window is the one field.
        land.Store.Put(HeldField(OrganizationId, version: 3));
        land.LandControl.SyncNow();
        using (var scene = new GridScene(rig, rig.Member, land.LandControl))
            Assert.AreEqual(LcPlayfield, scene.StepIn().Destinations.Single().Unknown1);
    }

    [TestMethod]
    public void ATowerAnswerThatIsNotTheRowAsOfferedMovesNoOne()
    {
        using var rig = new Rig(grid: GridWithDoor());
        using var land = NewLandRig();
        rig.HostAlso(LcPlayfield);
        land.Store.Put(HeldField(OrganizationId));
        land.LandControl.SyncNow();
        using var scene = new GridScene(rig, rig.Member, land.LandControl);

        var forged = new List<Func<GridDestinationSelectMessage, GridSelectedMessage>>
        {
            w => Edit(Pick(w, 0), m => m.Destination = new Identity(CityService.GridTowerType, (int)GridControllerId + 1)),
            w => Edit(Pick(w, 0), m => m.Destination = new Identity((IdentityType)CityService.CityIdentityType, (int)GridControllerId)),
            w => Edit(Pick(w, 0), m => m.Playfield = Playfield),
            w => Edit(Pick(w, 0), m => m.Index = 1),
            w => Edit(Pick(w, 0), m => m.Index = -2),
        };
        foreach (Func<GridDestinationSelectMessage, GridSelectedMessage> forge in forged)
        {
            GridDestinationSelectMessage window = scene.StepIn();
            scene.Answer(forge(window));
            scene.Answer(Pick(window, 0));
            scene.Step(BesideExitToController);
        }

        Assert.AreEqual(0, scene.Transfers.Count, "no forged row moves the member");
    }

    [TestMethod]
    public void TheFieldAndItsControlTowerAreCheckedWhenTheAnswerComes()
    {
        using var rig = new Rig(grid: GridWithDoor());
        using var land = NewLandRig();
        rig.HostAlso(LcPlayfield);
        land.Store.Put(HeldField(OrganizationId));
        land.LandControl.SyncNow();
        using var scene = new GridScene(rig, rig.Member, land.LandControl);

        // The field is lost while the window is open.
        GridDestinationSelectMessage window = scene.StepIn();
        land.Store.Put(HeldField(OrganizationId + 1, version: 2));
        land.LandControl.SyncNow();
        int texts = scene.Texts;
        scene.Answer(Pick(window, 0));
        Assert.AreEqual(0, scene.Transfers.Count, "a lost field takes no one there");
        Assert.AreEqual(texts + 1, scene.Texts, "and the member is told the destination is gone");

        // Taken back with a new control tower while the window for the old one is open.
        land.Store.Put(HeldField(OrganizationId, version: 3));
        land.LandControl.SyncNow();
        scene.Step(BesideExitToController);
        window = scene.StepIn();
        land.Store.Put(HeldField(OrganizationId, controllerId: GridControllerId + 1, version: 4));
        land.LandControl.SyncNow();
        scene.Answer(Pick(window, 0));
        Assert.AreEqual(0, scene.Transfers.Count, "the window's control tower no longer stands");

        // The member leaves the organization while the window is open.
        scene.Step(BesideExitToController);
        window = scene.StepIn();
        rig.Member.Organization = null;
        scene.Answer(Pick(window, 0));
        Assert.AreEqual(0, scene.Transfers.Count, "an ex-member is not taken to the field");
    }

    /// <summary>The Garden of Redeemed Nascense's Grid beam (template 95351, OnTargetInVicinity function 53200), as Dynels.dat places it.</summary>
    static readonly GridBeam GardenGridBeam = new(4676, -1073540540,
        new Vector3(290.64148, 123.68172, 499.60205), new Vector3(284.64148, 123.68172, 499.60205));

    [TestMethod]
    public void AShadowlandsFieldIsOfferedAtAGardensGridBeamAndNotAtTheGrid()
    {
        using var rig = new Rig(grid: GridWithDoor());
        using var land = NewLandRig();
        BuildGridHouse(rig);
        rig.HostAlso(LcPlayfield);
        rig.ShadowlandsPlayfields.Add(LcPlayfield);
        rig.PlayfieldNames[GardenGridBeam.PlayfieldId] = "Garden of Redeemed Nascense";
        rig.PlayfieldNames[LcPlayfield] = "Nascense Frontier";
        land.Store.Put(HeldField(OrganizationId));
        land.LandControl.SyncNow();
        var tower = new Identity(CityService.GridTowerType, (int)GridControllerId);

        // The Grid: only the city, and an answer naming the Shadowlands field moves no one.
        using (var scene = new GridScene(rig, rig.Member, land.LandControl))
        {
            GridDestinationSelectMessage window = scene.StepIn();
            Assert.AreEqual(CityService.CityGridTerminalName, window.Destinations.Single().Name, "the Grid offers no Shadowlands field");
            scene.Answer(Edit(Pick(window, 0), m => { m.Playfield = LcPlayfield; m.Destination = tower; }));
            Assert.AreEqual(0, scene.Transfers.Count, "the Shadowlands field cannot be asked for at the Grid");
        }

        // A garden's Grid beam: only the Shadowlands field, and it lands beside the control tower.
        using (var scene = new GridScene(rig, rig.Member, land.LandControl, GardenGridBeam))
        {
            GridDestinationSelectMessage window = scene.StepIn();
            GridDestination field = window.Destinations.Single();
            Assert.AreEqual(LcPlayfield, field.Unknown1, "the garden offers the Shadowlands field");
            Assert.AreEqual(tower, field.Identity);

            scene.Answer(Pick(window, 0));
            scene.Answer(Pick(window, 0));
            var move = scene.Transfers.Single();
            Assert.AreSame(rig.Field, move.World, "the member goes to the field's playfield, once");
            Assert.AreEqual(60 + CityService.GridTowerClearance, move.Landing.x, 0.001, "beside the control tower, towards the field's centre");
            Assert.AreEqual(100, move.Landing.z, 0.001);
        }
    }

    [TestMethod]
    [DataRow("Garden of Redeemed Nascense", "Inferno")]
    [DataRow("Garden of Redeemed Nascense", "South of Elysium")]
    [DataRow("Garden of Redeemed Nascense", null)]
    [DataRow(null, "Nascense Frontier")]
    [DataRow(null, null)]
    public void AGardensGridBeamOffersNoFieldOfAnotherShadowlandsZone(string? garden, string? field)
    {
        using var rig = new Rig(grid: GridWithDoor());
        using var land = NewLandRig();
        rig.HostAlso(LcPlayfield);
        rig.ShadowlandsPlayfields.Add(LcPlayfield);
        if (garden != null)
            rig.PlayfieldNames[GardenGridBeam.PlayfieldId] = garden;
        if (field != null)
            rig.PlayfieldNames[LcPlayfield] = field;
        land.Store.Put(HeldField(OrganizationId));
        land.LandControl.SyncNow();

        using var scene = new GridScene(rig, rig.Member, land.LandControl, GardenGridBeam);
        int texts = scene.Texts;
        scene.Step(GardenGridBeam.At);
        Assert.AreEqual(0, scene.Windows.Count, "a field of another zone would skip the way there");
        Assert.AreEqual(texts + 1, scene.Texts, "the member is told there is nothing to take them to");
        scene.Answer(new GridSelectedMessage
        {
            Identity = rig.Member.Identity, Token = new Identity((IdentityType)4, 1), Index = 0, Playfield = LcPlayfield,
            Destination = new Identity(CityService.GridTowerType, (int)GridControllerId)
        });
        Assert.AreEqual(0, scene.Transfers.Count, "and asking for it anyway moves no one");
    }

    /// <summary>The runtime GameData's own names: every garden (4676-4699) reaches exactly its zone's tower field playfields.</summary>
    [TestMethod]
    public void EveryGardenReachesTheTowerFieldPlayfieldsOfItsOwnZone()
    {
        var data = new ZoneEngine_New.Core.GameData.GameDataStore(new Logger());
        string Name(int playfieldId) => data.GetPlayfieldMetaData(playfieldId)?.PlayfieldName ?? string.Empty;
        if (Name(4676).Length == 0)
            Assert.Inconclusive("The runtime GameData at " + data.RootPath + " has no garden 4676.");
        int[] fields = new LandControlCatalog(data.RootPath).Sites.Select(s => s.PlayfieldId).Distinct()
            .Where(id => PlayfieldEntryFlags.ExpansionPlayfield(data.GetPlayfieldMetaData(id)) == 1).Order().ToArray();
        if (fields.Length == 0)
            Assert.Inconclusive("The runtime GameData at " + data.RootPath + " has no Shadowlands tower field.");

        int[] nascense = [4676, 4677], elysium = [4678, 4679, 4680, 4681], scheol = [4682, 4683, 4698, 4699],
            adonis = [4684, 4685, 4686, 4687], penumbra = [4688, 4689, 4690, 4691], inferno = [4692, 4693, 4694, 4695], pandemonium = [4696, 4697];
        var expected = new Dictionary<int[], int[]>
        {
            [nascense] = [4310, 4311], [elysium] = [4540, 4543, 4544], [scheol] = [4880], [adonis] = [4872], [penumbra] = [4321],
            [inferno] = [4605], [pandemonium] = [],
        };
        CollectionAssert.AreEquivalent(expected.Values.SelectMany(f => f).ToArray(), fields, "every field playfield belongs to one zone");
        foreach ((int[] gardens, int[] own) in expected)
            foreach (int garden in gardens)
                CollectionAssert.AreEqual(own, fields.Where(f => CityService.IsInZone(Name(f), CityService.GardenZone(Name(garden)))).ToArray(),
                    "garden " + garden + " " + Name(garden));
    }

    [TestMethod]
    public void AGardensGridBeamOffersNoRubiKaFieldAndNoCity()
    {
        using var rig = new Rig(grid: GridWithDoor());
        using var land = NewLandRig();
        BuildGridHouse(rig);
        rig.HostAlso(LcPlayfield);
        land.Store.Put(HeldField(OrganizationId));
        land.LandControl.SyncNow();

        using var scene = new GridScene(rig, rig.Member, land.LandControl, GardenGridBeam);
        int texts = scene.Texts;
        scene.Step(GardenGridBeam.At);
        Assert.AreEqual(0, scene.Windows.Count, "a Rubi-Ka field and the city are the Grid's, not the garden's");
        Assert.AreEqual(texts + 1, scene.Texts, "the member is told there is nothing to take them to");

        // A forged answer with no window open moves no one.
        scene.Answer(new GridSelectedMessage
        {
            Identity = rig.Member.Identity, Token = new Identity((IdentityType)4, 1), Index = 0, Playfield = LcPlayfield,
            Destination = new Identity(CityService.GridTowerType, (int)GridControllerId)
        });
        Assert.AreEqual(0, scene.Transfers.Count);
    }

    static GridSelectedMessage Pick(GridDestinationSelectMessage window, int index) => new()
    {
        Identity = window.Identity,
        Token = window.Token,
        Index = index,
        Playfield = window.Destinations[index].Unknown1,
        Destination = window.Destinations[index].Identity
    };

    sealed partial class Rig
    {
        /// <summary>The rig's playfield also stands for <paramref name="playfieldId"/> on this instance (a tower field's moves land on it).</summary>
        internal void HostAlso(int playfieldId)
        {
            lock ((Lock)Get(_manager, "_sync"))
                ((Dictionary<int, ZoneEngine_New.Core.Playfield.Playfield>)Get(_manager, "_playfields"))[playfieldId] = _world;
        }
    }
}
