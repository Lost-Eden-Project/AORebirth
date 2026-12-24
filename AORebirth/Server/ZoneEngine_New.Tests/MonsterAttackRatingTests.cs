namespace ZoneEngine_New.Tests
{
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using AORebirth.Core.GameData;
    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Pets;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// A monster's weapon hit (Gameplay.json monsterAttack, Reimagine's live measurements,
    /// anarchaeology.github.io/theory/mob-damage.html): its fight agg/def boosts its weapon skill by agg/def / 8 percent
    /// (rounded down, at most 18%), Add All Off. unboosted; the rating scales damage only up to ~3950 or the held weapon's
    /// MBS; min, max and crit bonus round up; and a hit past 10000 counts half, past 13000 a quarter. Every swing here hits
    /// (the target has no defense) and never crits (the target's Critical Decrease is far past the chance), and the weapon's
    /// min equals its max, so each damage is exact.
    /// </summary>
    [TestClass]
    public sealed class MonsterAttackRatingTests
    {
        const string MobHash = "MATK";

        [TestMethod]
        public void TheFightAggDefBoostsTheWeaponSkillAndAddAllOffIsNotBoosted()
        {
            using var world = new World();
            NpcCharacter mob = world.Npc(1001, level: 200, martialArts: 1000);
            Player tank = world.Player(101, level: 200);
            Item fist = Weapon(100);

            // Out of a fight: no boost. AR 1000 x 100 = 100 x 3.5.
            Assert.IsNull(mob.Brain!.FightAggDef);
            Assert.AreEqual(350, Hit(mob, tank, fist), "no fight, no boost");

            // Four targets at even level: agg/def 80, boost 10%, AR 1100 -> 100 x 3.75.
            mob.Brain.AddThreatFrom(tank, 100f, fromDamage: true);
            for (int i = 0; i < 3; i++)
                mob.Brain.AddThreatFrom(world.Player(102 + i, level: 200), 10f, fromDamage: true);
            Assert.AreEqual(80, mob.Brain.FightAggDef);
            Assert.AreEqual(375, Hit(mob, tank, fist), "10% boost on the weapon skill");

            // Add All Off. comes on after the boost: 1100 + 400 = 1500 -> 100 x 4.75, not (1400 x 1.1) -> 485.
            mob.Stats.Set(CharacterStat.AMSModifier, 400);
            Assert.AreEqual(475, Hit(mob, tank, fist), "Add All Off. is not boosted");

            // Eight targets: agg/def 150, boost held at 18%: AR 1180 + 400 = 1580 -> 100 x 4.95.
            for (int i = 0; i < 4; i++)
                mob.Brain.AddThreatFrom(world.Player(110 + i, level: 200), 10f, fromDamage: true);
            Assert.AreEqual(150, mob.Brain.FightAggDef);
            Assert.AreEqual(495, Hit(mob, tank, fist), "the boost stops at 18%");
        }

        [TestMethod]
        public void TheRatingScalesDamageOnlyUpToTheMonsterCapOrTheWeaponsMbs()
        {
            using var world = new World();
            NpcCharacter boss = world.Npc(1001, level: 220, martialArts: 6000);
            Player tank = world.Player(101);
            Item hand = Weapon(100);

            // AR 6000 scales as 3950: 100 x 10.875 = 1087.5, rounded up.
            Assert.AreEqual(1088, Hit(boss, tank, hand), "past the cap");

            // An Add All Off. debuff that leaves the rating over the cap does nothing to damage (live: -499 on Anansi's hand).
            boss.Stats.Set(CharacterStat.AMSModifier, -499);
            Assert.AreEqual(1088, Hit(boss, tank, hand), "a debuff above the cap");

            // One that takes it below the cap does: AR 3000 -> 100 x 8.5.
            boss.Stats.Set(CharacterStat.AMSModifier, -3000);
            Assert.AreEqual(850, Hit(boss, tank, hand), "a debuff below the cap");

            // A held weapon's MBS lower than the cap caps it there (Mikkelsen's shark: 2700).
            boss.Stats.Set(CharacterStat.AMSModifier, 0);
            Assert.AreEqual(775, Hit(boss, tank, Weapon(100, mbs: 2700)), "the weapon's MBS");
        }

        [TestMethod]
        public void AMonsterHitPastTenThousandCountsHalfAndPastThirteenThousandAQuarter()
        {
            using var world = new World();
            // AR 3600: x 10 exactly.
            NpcCharacter boss = world.Npc(1001, level: 220, martialArts: 3600);
            Player tank = world.Player(101);

            Assert.AreEqual(9000, Hit(boss, tank, Weapon(900)), "under 10000: whole");
            Assert.AreEqual(10500, Hit(boss, tank, Weapon(1100)), "10000 + 1000 / 2");
            Assert.AreEqual(11750, Hit(boss, tank, Weapon(1400)), "10000 + 3000 / 2 + 1000 / 4");

            // The cap comes after armour and flat damage: a crit (max after armour + crit bonus, no roll) on a 100-1400
            // weapon with a 50 crit bonus at x 10 is 14000 - 10000 AC / 10 + 500 = 13500, plus 500 Add Melee Damage =
            // 14000, which lands 11750 (the page's example). Capped before armour (15000 -> 12000 - 1000) it would be 11000.
            tank.Stats.Set(CharacterStat.MeleeAC, 10000);
            tank.Stats.Set(CharacterStat.CritialResistance, 0);
            boss.Stats.Set(CharacterStat.CriticalIncrease, 1000);
            boss.Stats.Set(CharacterStat.MeleeDamageModifier, 500);
            Item spread = Weapon(100, max: 1400, critBonus: 50);
            DamageCalculator.DamageResult crit = DamageCalculator.CalculateFromWeapon(boss, tank, spread);
            Assert.IsTrue(crit.IsHit);
            Assert.AreEqual(HitType.Critical, crit.HitType);
            Assert.AreEqual(11750, crit.Damage, "10000 + 3000 / 2 + 1000 / 4, after armour and Add Damage");
        }

        [TestMethod]
        public void APetGetsNoBoostFromItsOwnSlider()
        {
            using var world = new World();
            Player owner = world.Player(101);
            NpcCharacter pet = world.Pet(owner, 2001, martialArts: 1000);
            NpcCharacter mob = world.Npc(1001, level: 200, martialArts: 0);
            pet.Stats.Set(CharacterStat.AggDef, 150);

            Assert.IsNull(pet.Brain!.FightAggDef, "a pet has no fight agg/def");
            Assert.AreEqual(350, Hit(pet, mob, Weapon(100)), "AR 1000, unboosted");
        }

        static int Hit(Character attacker, Character target, Item weapon)
        {
            DamageCalculator.DamageResult result = DamageCalculator.CalculateFromWeapon(attacker, target, weapon);
            Assert.IsTrue(result.IsHit, "a target without defense is always hit");
            Assert.AreEqual(HitType.Normal, result.HitType);
            return result.Damage;
        }

        /// <summary>A Martial Arts natural attack hitting for exactly <paramref name="damage"/> before the multiplier.</summary>
        static Item Weapon(int damage, int mbs = 0, int? max = null, int critBonus = 0)
        {
            var stats = new Dictionary<CharacterStat, int>
            {
                [CharacterStat.MinDamage] = damage,
                [CharacterStat.MaxDamage] = max ?? damage,
                [CharacterStat.DamageBonus] = critBonus
            };
            if (mbs > 0)
                stats[CharacterStat.AMSCap] = mbs;
            return new Item
            {
                LowId = 900001,
                Definition = new ItemTemplate
                {
                    Id = 900001,
                    Stats = stats,
                    Attack = { [CharacterStat.MartialArts] = 100 }
                }
            };
        }

        sealed class World : System.IDisposable
        {
            const int PlayfieldId = 4001;

            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            internal World()
            {
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    // The real ArMultipliers.json: NPCs gain its flat fallback past AR 1000 (1.0, AR / 400 + 1).
                    .AddSingleton<IGameData>(new StubGameData(HashItemCatalog.Parse("{}"), rootPath: GameDataPaths.ResolveRuntimeRoot()))
                    .AddSingleton(new GameplaySettings())
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
                Set("<MetaData>k__BackingField", new PlayfieldMetaData());
            }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            internal NpcCharacter Npc(int instance, int level, int martialArts, string hash = MobHash)
            {
                var at = new Vector3(0, 0, 0);
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new StubItemBuilder())
                {
                    Playfield = _playfield,
                    Attackable = true,
                    Position = at,
                    SpawnHash = hash,
                    MobTemplate = new MobTemplate { Hash = hash }
                };
                npc.Stats.Set(CharacterStat.Level, level);
                npc.Stats.Set(CharacterStat.MaxHealth, 100000);
                npc.Stats.Set(CharacterStat.Health, 100000);
                npc.Stats.Set(CharacterStat.BreedHostility, 100);
                npc.Stats.Set(CharacterStat.Side, 3);
                npc.Stats.Set(CharacterStat.MartialArts, martialArts);
                // Never crits: Critical Decrease far past any crit chance.
                npc.Stats.Set(CharacterStat.CritialResistance, 1000);
                var weapon = new CharacterWeapon();
                weapon.ConfigureBaseSpeeds(3.0, 3.0);
                npc.SetWeapon(WeaponSlot.MainHand, weapon);
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
                NpcBrain.Create(npc, at);
                return npc;
            }

            internal NpcCharacter Pet(Player owner, int instance, int martialArts)
            {
                NpcCharacter pet = Npc(instance, level: 200, martialArts: martialArts, hash: "SPET");
                pet.Position = new Vector3(1.5f, 0, 0);
                pet.BindPet(new PetController(owner, PetTypes.Attack, "synthetic-pet", 200, expiresUtc: null));
                return pet;
            }

            internal Player Player(int instance, int level = 220)
            {
                Player player = TestWorld.CreatePlayer(instance, "Fighter" + instance);
                player.Playfield = _playfield;
                player.Position = new Vector3(2, 0, 0);
                player.Stats.Set(CharacterStat.Level, level);
                player.Stats.Set(CharacterStat.MaxHealth, 20000);
                player.Stats.Set(CharacterStat.Health, 20000);
                // Never crit against: Critical Decrease far past any crit chance.
                player.Stats.Set(CharacterStat.CritialResistance, 1000);
                _registry.Register(player);
                _locality.RegisterDynel(player);
                return player;
            }

            public void Dispose() => _services.Dispose();
        }
    }
}
