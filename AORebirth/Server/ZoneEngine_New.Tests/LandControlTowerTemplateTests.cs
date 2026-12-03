namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Inventory.Dat;
using ZoneEngine_New.Core.LandControl;
using ZoneEngine_New.Core.Mobs;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// A land control tower is the NpcTemplates.json template of its item's NPC hash. Every plantable tower item in the
/// private items.dat must find one at its own QL with a body and health, or planting it would be refused (and before
/// this, a tower type without data took the item and spawned nothing).
/// </summary>
[TestClass]
public sealed class LandControlTowerTemplateTests
{
    const int TowerTypeStat = 388;
    const int NpcHashStat = 356;

    [TestMethod]
    public void EveryTowerItemHasAnNpcTemplateWithABodyAndHealthAtItsQuality()
    {
        string? root = Environment.GetEnvironmentVariable("AO_REBIRTH_GAMEDATA_PATH");
        string items = string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, "items.dat");
        string npcs = string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, "NpcTemplates.json");
        if (!File.Exists(items) || !File.Exists(npcs))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (items.dat and NpcTemplates.json).");

        NpcTemplateCatalog catalog = NpcTemplateCatalog.Parse(File.ReadAllText(npcs));
        List<DatItemTemplate> all = ItemsDatReader.Read(items);
        Dictionary<int, DatItemTemplate> byId = all.GroupBy(i => i.ID).ToDictionary(g => g.Key, g => g.First());
        string weaponsPath = Path.Combine(root!, "MonsterWeapons.json");
        Dictionary<string, int[]> monsterWeapons = File.Exists(weaponsPath)
            ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int[]>>(File.ReadAllText(weaponsPath))!
            : new Dictionary<string, int[]>();
        var towers = all
            .Where(item => item.Stats.ContainsKey(TowerTypeStat) && !IsTestItem(item.Name ?? string.Empty))
            .ToList();
        Assert.IsTrue(towers.Count > 200, "items.dat holds the retail tower items");
        Assert.IsTrue(towers.Any(t => t.Stats[TowerTypeStat] == 3) && towers.Any(t => t.Stats[TowerTypeStat] == 6),
            "the DNA-Stunning (3) and Uncloak (6) pulse turrets are plantable items");

        var problems = new List<string>();
        foreach (DatItemTemplate tower in towers)
        {
            string hash = Core.Cities.CityService.HashText(tower.Stats.GetValueOrDefault(NpcHashStat)) ?? string.Empty;
            string what = tower.ID + " " + tower.Name + " QL" + tower.Quality + " hash " + hash;
            if (!catalog.HasTemplate(hash) || !catalog.TryResolve(hash, tower.Quality, out MobTemplate template) || template.UnresolvedPlaceholder)
            {
                problems.Add(what + ": no template");
                continue;
            }

            if (template.Stats.GetValueOrDefault((int)CharacterStat.Level) != tower.Quality)
                problems.Add(what + ": template level " + template.Stats.GetValueOrDefault((int)CharacterStat.Level) + " is not the tower's QL");
            if (template.Stats.GetValueOrDefault((int)CharacterStat.MaxHealth) <= 0)
                problems.Add(what + ": no MaxHealth");
            if (template.Stats.GetValueOrDefault((int)CharacterStat.MonsterData) <= 0 || template.Stats.GetValueOrDefault((int)CharacterStat.Mesh) <= 0)
                problems.Add(what + ": no MonsterData body or tower Mesh");

            // Its weapons: two monster weapon equippers whose hashes MonsterWeapons.json arms, as the retail tower's
            // SpecialAttackWeapon lists two; every other piece of equipment an effect item that exists.
            int equippers = 0;
            foreach (List<int> pair in template.Equipment)
            {
                if (pair.Count == 0 || !byId.TryGetValue(pair[0], out DatItemTemplate? piece))
                {
                    problems.Add(what + ": equipment " + (pair.Count > 0 ? pair[0] : 0) + " is not in items.dat");
                    continue;
                }

                string? weaponHash = piece.Events.SelectMany(e => e.Functions).Where(f => f.FunctionType == (int)AORebirth.Enums.FunctionType.EquipMonsterWeapon)
                    .SelectMany(f => f.Arguments.Values).Select(v => v.ToString().Trim('"')).FirstOrDefault();
                if (weaponHash == null)
                    continue;
                if (!monsterWeapons.ContainsKey(weaponHash))
                    problems.Add(what + ": weapon hash " + weaponHash + " is not in MonsterWeapons.json");
                equippers++;
            }

            if (equippers != 2)
                problems.Add(what + ": " + equippers + " weapons, not 2");
        }

        Assert.AreEqual(0, problems.Count, string.Join(Environment.NewLine, problems.Take(40)));
    }

    [TestMethod]
    public void TowerTemplatesHoldTheRetailCaptureNumbers()
    {
        string? root = Environment.GetEnvironmentVariable("AO_REBIRTH_GAMEDATA_PATH");
        string npcs = string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, "NpcTemplates.json");
        if (!File.Exists(npcs))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData.");

        NpcTemplateCatalog catalog = NpcTemplateCatalog.Parse(File.ReadAllText(npcs));
        int Stat(string hash, int quality, CharacterStat stat)
        {
            Assert.IsTrue(catalog.TryResolve(hash, quality, out MobTemplate template), hash + " QL" + quality);
            return template.Stats.GetValueOrDefault((int)stat);
        }

        // The retail capture of 2026-12-03 (InfoPacket MaxHealth, SimpleCharFullUpdate, PlayfieldAllTowers), at the
        // standard template bands plus 250, where the health curve bends (1, 10, 20, 30, 50, 90, 130, 150, 195, 220, 250,
        // 300), within rounding.
        Assert.IsTrue(catalog.TryGetLeaf("ELCO", out NpcLeaf leaf));
        CollectionAssert.AreEqual(new[] { 1, 10, 20, 30, 50, 90, 130, 150, 195, 220, 250, 300 }, leaf.Bands.Select(b => b.Level).ToArray(),
            "a tower template has the standard bands");
        void Health(string hash, int quality, int retail)
            => Assert.AreEqual(retail, Stat(hash, quality, CharacterStat.MaxHealth), 5.0, hash + " QL" + quality + " health");
        Health("ELCO", 10, 34050);        // Control Tower - Clan, alone on its site
        Health("ELCO", 150, 2005281);
        Health("SOTE", 150, 280740);      // Solar Turret
        Health("GFCS", 150, 267371);      // Guardian Conductor of Transfer
        Health("GFCS", 195, 401540);      // the conductors' knee: 2,981 a QL below it, 65,426 above
        Health("SUTE", 250, 4200000);     // Solar Turret at the second knee (106,667 a QL above it)
        Health("GNCA", 266, 5706667);     // Guardian Conductor of Transfer, between the 250 and 300 bands

        Assert.AreEqual(201635, Stat("ELCO", 150, CharacterStat.MonsterData), "a controller below QL 201");
        Assert.AreEqual(201636, Stat("HBCO", 220, CharacterStat.MonsterData), "and from QL 201");
        Assert.AreEqual(201342, Stat("HBCO", 220, CharacterStat.Mesh), "the tower mesh goes with the body");
        Assert.AreEqual(201634, Stat("MSCN", 129, CharacterStat.MonsterData), "Massive Cannon Turret");
        Assert.AreEqual(201634, Stat("MICN", 250, CharacterStat.MonsterData), "a turret keeps its body past QL 200");
        Assert.AreEqual(201637, Stat("GTCA", 150, CharacterStat.MonsterData), "Guardian Conductor of Ransacking");
        Assert.AreEqual(117, Stat("GFCS", 150, CharacterStat.Scale), "MonsterScale 117 at QL 150");
        Assert.AreEqual(1497, Stat("ELCO", 150, CharacterStat.MeleeInit), "SpecialAttackWeapon initiative");
        Assert.AreEqual(1148, Stat("GFCS", 150, CharacterStat.MeleeInit), "a conductor's is lower");
        Assert.AreEqual(1472, Stat("ELCO", 150, CharacterStat.NanoCInit), "and its nano initiative");
        // Martial Arts, the tower weapons' attack skill: 80% of the most the capture's hits allow (655 at QL 150).
        Assert.AreEqual(524, Stat("ELCO", 150, CharacterStat.MartialArts));
        Assert.AreEqual(524, Stat("GFCS", 150, CharacterStat.MartialArts), "alike for every tower kind");
    }

    static bool IsTestItem(string name)
        => name.Contains("TEST", StringComparison.Ordinal) || name.Contains("test", StringComparison.Ordinal) || name.StartsWith("LC - ", StringComparison.Ordinal);
}

/// <summary>Planting through <see cref="LandControlService"/>: a tower is its item's NPC template, or it is not planted.</summary>
public sealed partial class CityPlotTests
{
    const int HashlessTowerItem = 203999;

    [TestMethod]
    public void ATowerItemWithoutAnNpcTemplateIsRefusedAndKeepsItsItem()
    {
        // Live before: a DNA-Stunning or Uncloak Pulse Turret (TowerType 3, 6) had no tower data, so planting one took the
        // item and stored a tower nothing ever stood for.
        using var rig = new LandRig();
        rig.Templates.Known[HashlessTowerItem] = new ItemTemplate { Id = HashlessTowerItem, Name = "Hashless Tower" };
        Item controller = rig.GiveTower(rig.Leader, HashlessTowerItem, TowerTypes.Controller, 150);
        Identity slot = rig.SlotOf(rig.Leader, controller);
        rig.OnTick(() => Assert.IsFalse(rig.LandControl.Plant(rig.Leader, controller, slot), "the plant is refused"));
        rig.Settle();

        Assert.IsTrue(rig.Leader.Inventory.Inventory.Content.Values.Contains(controller), "the item is kept");
        Assert.AreEqual(0, rig.Persistence.Retired(controller.InstanceId), "and never retired");
        LandControlSiteState site = rig.Store.Load(LcPlayfield, LcSite);
        Assert.IsFalse(site.IsOwned, "no site is claimed");
        Assert.AreEqual(0, site.Towers.Count, "no tower row is stored");
        Assert.AreEqual(0, rig.LandControl.RequestsInFlight(rig.Leader));
    }

    [TestMethod]
    public void ATowerIsTheNpcTemplateOfItsItemsHashAtItsQuality()
    {
        using var rig = new LandRig();
        Assert.IsTrue(rig.LandControl.TryTowerTemplate(ControllerItem, 150, out Core.Mobs.MobTemplate template, out int npcHash, out string? name));
        Assert.AreEqual("SMNE", template.Hash, "the controller item's own NPC hash");
        Assert.AreEqual(1397575237, npcHash);
        Assert.AreEqual(150, template.Stats.GetValueOrDefault((int)CharacterStat.Level), "at the tower's QL");
        Assert.AreEqual("Control Tower - Neutral", name, "named as its item");
        Assert.IsFalse(rig.LandControl.TryTowerTemplate(HashlessTowerItem, 150, out _, out _, out _), "an unknown item has no tower");
    }

    [TestMethod]
    public void AControllersHealthRisesThreePercentForEveryOtherTowerAndKeepsItsShare()
    {
        using var rig = new LandRig();
        var controller = new TowerNpc(new Identity(IdentityType.SimpleChar, 77010), new Items())
        {
            Service = rig.LandControl, PlayfieldId = LcPlayfield, Site = LcSite, TowerId = 1, TowerType = TowerTypes.Controller, Quality = 275,
            TemplateMaxHealth = 50_000_000,
        };
        controller.Stats.Set(CharacterStat.MaxHealth, 50_000_000);
        controller.Stats.Set(CharacterStat.Health, 25_000_000);

        // Retail: a QL 275 controller (50,000,000 alone) with 7 towers on its site had 60,500,000.
        rig.LandControl.ApplyControllerHealth(controller, 7);
        Assert.AreEqual(60_500_000, controller.Stats.GetOrZero(CharacterStat.MaxHealth));
        Assert.AreEqual(30_250_000, controller.Stats.GetOrZero(CharacterStat.Health), "a planted tower neither heals nor wounds it");

        rig.LandControl.ApplyControllerHealth(controller, 0);
        Assert.AreEqual(50_000_000, controller.Stats.GetOrZero(CharacterStat.MaxHealth), "its towers gone, it is back to its own");
        Assert.AreEqual(25_000_000, controller.Stats.GetOrZero(CharacterStat.Health));
    }

    [TestMethod]
    public void ATowerFightsTheNearestPlayerWhoMayAttackItWithinItsWeaponsReach()
    {
        using var rig = new LandRig(SiteTiming.Dynamic);
        // In its 5% hour with the shield down: anyone outside the owning organization may attack it.
        rig.Store.Put(Planted(LcSite, 200, DateTime.UtcNow.AddHours(-23.5), [], version: 1));
        rig.Store.DisableShield(LcPlayfield, LcSite, LcMemberId);
        rig.LandControl.SyncNow();
        rig.Settle();
        var tower = new TowerNpc(new Identity(IdentityType.SimpleChar, 77011), new Items())
        {
            Service = rig.LandControl, PlayfieldId = LcPlayfield, Site = LcSite, TowerId = LcSite * 100, TowerType = TowerTypes.Turret, Quality = 200,
        };
        tower.Playfield = rig.Leader.Playfield;
        tower.Position = new Vector3(100, 10, 100);
        rig.Member.Organization = null;
        var players = new List<Player> { rig.Leader, rig.Member };

        rig.OnTick(() => rig.LandControl.Fight(tower, players));
        Assert.AreEqual(0, tower.FightingTarget.Instance, "an unarmed tower fights nobody");

        // A 40 m monster weapon, as the turret's template equips.
        var gun = new ItemTemplate { Id = 202462, Stats = { [CharacterStat.AttackRange] = 40 } };
        tower.SetWeapon(WeaponSlot.Npc0, new CharacterWeapon
        {
            Item = new Item { LowId = 202462, HighId = 202462, Quality = 200, Definition = gun }, Wielder = tower,
        });
        rig.OnTick(() => rig.LandControl.Fight(tower, players));
        Assert.AreEqual(rig.Member.Identity, tower.FightingTarget, "the outsider in reach; never its owners");

        rig.Member.Position = new Vector3(400, 10, 400);
        rig.OnTick(() => rig.LandControl.Fight(tower, players));
        Assert.AreEqual(0, tower.FightingTarget.Instance, "out of its weapons' reach it stops");
    }
}
