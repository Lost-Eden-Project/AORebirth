namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Mobs;

    /// <summary>
    /// A template's hand weapons are a pool: each spawn carries one, picked at random (bug #461, team request 146). Stock's
    /// Upper Plateau cyborgs (CY06-CY09, The Perpetual Wastelands) list about 100 rifles after their fists and kick; every
    /// one of ours carried the first rifle on the list, Ill-Treated Supernova Mk VI 122577, because all of them were
    /// equipped and the hand shows the first. Captured cyborgs of one type carry different rifles from the list.
    /// </summary>
    [TestClass]
    public sealed class NpcHandWeaponPoolTests
    {
        const int RightFist = 120699;
        const int LeftFist = 120702;
        const int Kick = 120705;
        const int Armor = 50;
        static readonly int[] Rifles = [122577, 121814, 122583, 122435, 123149];

        [TestMethod]
        public void EachSpawnCarriesOneRifleFromTheListAndEveryRifleTurnsUp()
        {
            StubCatalog catalog = Cyborg();
            var carried = new HashSet<int>();
            for (int spawn = 0; spawn < 400; spawn++)
            {
                NpcCharacter cyborg = Spawn(catalog, spawn + 1, CyborgEquipment());

                int[] hand = Equipped(cyborg).Where(Rifles.Contains).ToArray();
                Assert.AreEqual(1, hand.Length, "a cyborg carries exactly one rifle from its list");
                cyborg.RebaseWeapons();
                Assert.AreEqual(hand[0], cyborg.VisualRightHand!.LowId, "the rifle it carries is the one in its hand");
                carried.Add(hand[0]);
            }

            CollectionAssert.AreEquivalent(Rifles, carried.ToArray(), "every rifle on the list is carried by some cyborg");
        }

        [TestMethod]
        public void FistsKickAndArmourStayWithTheRifle()
        {
            NpcCharacter cyborg = Spawn(Cyborg(), 1, CyborgEquipment());

            int[] equipped = Equipped(cyborg);
            foreach (int kept in new[] { RightFist, LeftFist, Kick, Armor })
                CollectionAssert.Contains(equipped, kept, "only the rifles are a pool");
            Assert.AreEqual(5, equipped.Length, "three fists and kick, the armour, one rifle");
        }

        [TestMethod]
        public void ATemplateWithOneWeaponKeepsIt()
        {
            // The Foreman's Base Protectors: all 23 captured carry their one Gripo-Com AKR 1K20.
            StubCatalog catalog = Cyborg();
            Rifle(catalog, 123976);
            for (int spawn = 0; spawn < 20; spawn++)
            {
                NpcCharacter guard = Spawn(catalog, spawn + 1, [[RightFist, RightFist], [123976, 123976], [Armor, Armor]]);
                CollectionAssert.AreEquivalent(new[] { RightFist, 123976, Armor }, Equipped(guard));
            }
        }

        [TestMethod]
        public void AHandPropIsNoWeaponAndStays()
        {
            // Carlo Pinnetti's The Briefcase: weapon class with a mesh, no attack. Not one of the hand weapons.
            StubCatalog catalog = Cyborg();
            catalog.Add(7001, 1);
            catalog.Require(7001).Stats[CharacterStat.ItemClass] = (int)ItemClass.Weapon;
            catalog.Require(7001).Stats[CharacterStat.WeaponMesh] = 600;

            NpcCharacter carrier = Spawn(catalog, 1, [[7001, 7001], [Rifles[0], Rifles[0]], [Rifles[1], Rifles[1]]]);

            int[] equipped = Equipped(carrier);
            CollectionAssert.Contains(equipped, 7001);
            Assert.AreEqual(1, equipped.Count(Rifles.Contains));
        }

        [TestMethod]
        public void OneBossModifierAndOneRifleAreKeptSideBySide()
        {
            StubCatalog catalog = Cyborg();
            var named = new NamedCatalog(catalog);
            foreach (int id in new[] { 8001, 8002, 8003 })
                named.Put(new ItemTemplate { Id = id, Quality = 1, Name = "Boss Modifier Item (" + id.ToString(CultureInfo.InvariantCulture) + ")" });

            List<List<int>> equipment = CyborgEquipment();
            equipment.AddRange([[8001, 8001], [8002, 8002], [8003, 8003]]);
            NpcCharacter boss = Spawn(named, 1, equipment);

            int[] equipped = Equipped(boss);
            Assert.AreEqual(1, equipped.Count(id => id is >= 8001 and <= 8003), "one boss modifier");
            Assert.AreEqual(1, equipped.Count(Rifles.Contains), "one rifle");
        }

        static StubCatalog Cyborg()
        {
            var catalog = new StubCatalog();
            foreach (int fist in new[] { RightFist, LeftFist, Kick })
            {
                catalog.Add(fist, 1);
                // Monster weapon equippers (NPC class): their attack is the monster weapon they expand to, never a pool.
                catalog.Require(fist).Stats[CharacterStat.ItemClass] = (int)ItemClass.Npc;
            }

            catalog.Add(Armor, 1);
            catalog.Require(Armor).Stats[CharacterStat.ItemClass] = (int)ItemClass.Armor;
            foreach (int rifle in Rifles)
                Rifle(catalog, rifle);
            return catalog;
        }

        static void Rifle(StubCatalog catalog, int id)
        {
            catalog.Add(id, 1);
            ItemTemplate template = catalog.Require(id);
            template.Stats[CharacterStat.ItemClass] = (int)ItemClass.Weapon;
            template.Stats[CharacterStat.InitiativeType] = (int)CharacterStat.RangedInit;
            template.Stats[CharacterStat.WeaponMesh] = id;
        }

        static List<List<int>> CyborgEquipment()
        {
            var equipment = new List<List<int>> { new() { RightFist, RightFist }, new() { LeftFist, LeftFist }, new() { Kick, Kick } };
            foreach (int rifle in Rifles)
                equipment.Add([rifle, rifle]);
            equipment.Add([Armor, Armor]);
            return equipment;
        }

        static NpcCharacter Spawn(IItemTemplateCatalog catalog, int instance, List<List<int>> equipment)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new CatalogItems(catalog))
            {
                MobTemplate = new MobTemplate { Name = "Cyborg Sergeant Major", Equipment = equipment }
            };
            npc.Stats.Set(CharacterStat.Level, 150);
            npc.FillEquipment(new StubGameData(HashItemCatalog.Parse("{}")));
            return npc;
        }

        static int[] Equipped(NpcCharacter npc) => npc.Equipment.Content.Values.Select(item => item.LowId).ToArray();

        /// <summary>The stub catalog, plus templates that need a name (StubCatalog adds none).</summary>
        sealed class NamedCatalog(StubCatalog inner) : IItemTemplateCatalog
        {
            readonly Dictionary<int, ItemTemplate> _named = new();

            public void Put(ItemTemplate template) => _named[template.Id] = template;

            public bool TryGet(int aoid, out ItemTemplate template)
                => _named.TryGetValue(aoid, out template!) || inner.TryGet(aoid, out template);

            public ItemTemplate Require(int aoid) => TryGet(aoid, out ItemTemplate template) ? template : throw new KeyNotFoundException();
        }

        sealed class CatalogItems(IItemTemplateCatalog catalog) : IItemBuilder
        {
            int _next = 900000;

            public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
                Identity? identity = null, byte[]? statsBlob = null) => new()
                {
                    LowId = lowId, HighId = highId, Quality = quality, Source = source, InstanceId = instanceId,
                    Definition = catalog.Require(lowId)
                };

            public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            {
                Item item = Create(lowId, highId, quality, source, stackCount);
                item.AssignInstanceId(++_next);
                return item;
            }

            public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => catalog.Require(lowId);

            public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
        }
    }
}
