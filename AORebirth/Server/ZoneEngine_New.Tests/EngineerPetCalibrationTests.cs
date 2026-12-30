namespace ZoneEngine_New.Tests
{
    using System;
    using System.Linq;
    using System.Runtime.CompilerServices;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Pets;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.Trade;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// The Engineer's level 220 robots against the original game's, from a fight with a Punching Bag there (2026-12-30):
    /// the summoned pet's health, each weapon's crit, the lowest and highest normal hits, and the seconds between swings. A
    /// crit is the weapon's maximum less a tenth of the bag's armour plus the crit bonus, with no roll, so each one gives
    /// the pet's attack rating. The pets are summoned from the runtime GameData by the engine's own <see cref="PetService"/>.
    /// </summary>
    [TestClass]
    public sealed class EngineerPetCalibrationTests
    {
        const int PlayfieldId = 127;

        /// <summary>
        /// The bag's armour. Ravening's Acidic Bite (-1000 to every armour class) raised every later crit by 77, all of a
        /// tenth of it.
        /// </summary>
        const int BagArmor = 765;

        /// <summary>Omni-Pol Pacification Logic System (205249), the buff between the two sets of crits.</summary>
        const int PacificationAddAllOff = 446;

        /// <summary>Formula 22 (275016).</summary>
        const int FormulaInitiative = 240;

        /// <summary>Rounding between the measured crits and the formula.</summary>
        const int Rounding = 4;

        /// <summary>One monster weapon by its low item id: its crit without and with the Add All Off. buff (0: not seen).</summary>
        sealed record Swing(int LowId, int Crit, int BuffedCrit);

        [TestMethod]
        public void TheRaveningM60FightsAsInTheOriginalGame()
            => Check("RMM6", health: 23203, lowestSeen: 1218, highestSeen: 4901,
            [
                new(275987, 4721, 5275),
                new(275984, 4721, 5275),
                new(275981, 5646, 6307),
                new(275978, 4721, 5275),
                new(275975, 0, 7328)
            ]);

        [TestMethod]
        public void TheWidowmakerBattleDroneFightsAsInTheOriginalGame()
            => Check("WIBA", health: 69609, lowestSeen: 1493, highestSeen: 4736,
            [
                new(234629, 6470, 7344),
                new(234626, 5669, 6436),
                new(234623, 5669, 6436),
                new(234620, 5669, 6436),
                new(234617, 6470, 7344)
            ]);

        static void Check(string hash, int health, int lowestSeen, int highestSeen, Swing[] swings)
        {
            using var zone = new Zone();
            NpcCharacter pet = zone.Summon(hash);
            NpcCharacter bag = zone.Bag();

            Assert.AreEqual(220, pet.Stats.GetOrZero(CharacterStat.Level));
            Assert.AreEqual(health, pet.Stats.GetOrZero(CharacterStat.MaxHealth), "maximum health");
            Assert.AreEqual(health, pet.Stats.GetOrZero(CharacterStat.Health), "summoned at full health");

            CharacterWeapon[] weapons = [.. pet.Weapons.OrderBy(pair => pair.Key).Select(pair => pair.Value).OfType<CharacterWeapon>()];
            CollectionAssert.AreEquivalent(swings.Select(swing => swing.LowId).ToArray(),
                weapons.Select(weapon => weapon.DamageItem!.LowId).ToArray(), "the five attacks");

            // Every normal hit seen there can be rolled here.
            (int Lowest, int Highest)[] rolls = [.. weapons.Select(weapon => Rolls(pet, bag, weapon.DamageItem!))];
            Assert.IsTrue(rolls.Min(roll => roll.Lowest) <= lowestSeen, "lowest hit " + rolls.Min(roll => roll.Lowest));
            Assert.IsTrue(rolls.Max(roll => roll.Highest) >= highestSeen, "highest hit " + rolls.Max(roll => roll.Highest));

            Crits(pet, bag, weapons, swings, swing => swing.Crit, "unbuffed");
            pet.Stats.Set(CharacterStat.AMSModifier, PacificationAddAllOff);
            Crits(pet, bag, weapons, swings, swing => swing.BuffedCrit, "with Add All Off.");

            // The seconds between two swings there: as summoned, with the Aggressive-Defensive trimmer, and with Formula 22 too.
            Assert.AreEqual(2.96, SwingSeconds(pet, weapons, aggDef: 0), 0.05, "as summoned");
            Assert.AreEqual(1.95, SwingSeconds(pet, weapons, aggDef: 100), 0.05, "with the trimmer");
            foreach (CharacterStat initiative in new[] { CharacterStat.MeleeInit, CharacterStat.RangedInit, CharacterStat.PhysicalInit })
                pet.Stats.Set(initiative, pet.Stats.GetOrZero(initiative) + FormulaInitiative);
            Assert.AreEqual(1.82, SwingSeconds(pet, weapons, aggDef: 100), 0.05, "with the trimmer and Formula 22");
        }

        static void Crits(NpcCharacter pet, NpcCharacter bag, CharacterWeapon[] weapons, Swing[] swings, Func<Swing, int> expected, string when)
        {
            pet.Stats.Set(CharacterStat.CriticalIncrease, 1000);
            foreach (Swing swing in swings.Where(swing => expected(swing) > 0))
            {
                Item item = weapons.Select(weapon => weapon.DamageItem!).First(found => found.LowId == swing.LowId);
                DamageCalculator.DamageResult crit = DamageCalculator.CalculateFromWeapon(pet, bag, item);
                Assert.AreEqual(HitType.Critical, crit.HitType);
                Assert.AreEqual(expected(swing), crit.Damage, Rounding, "weapon " + swing.LowId + " crit, " + when);
            }

            pet.Stats.Set(CharacterStat.CriticalIncrease, 0);
        }

        static (int Lowest, int Highest) Rolls(NpcCharacter pet, NpcCharacter bag, Item weapon)
        {
            int lowest = int.MaxValue;
            int highest = 0;
            for (int i = 0; i < 20000; i++)
            {
                DamageCalculator.DamageResult hit = DamageCalculator.CalculateFromWeapon(pet, bag, weapon, canCrit: false);
                Assert.IsTrue(hit.IsHit, "the bag does not evade");
                lowest = Math.Min(lowest, hit.Damage);
                highest = Math.Max(highest, hit.Damage);
            }

            return (lowest, highest);
        }

        static double SwingSeconds(NpcCharacter pet, CharacterWeapon[] weapons, int aggDef)
        {
            pet.Stats.Set(CharacterStat.AggDef, aggDef);
            foreach (CharacterWeapon weapon in weapons)
                weapon.RefreshEffectiveSpeeds();
            return weapons.Select(weapon => weapon.AttackSpeed).Distinct().Single();
        }

        /// <summary>A bare playfield with the runtime GameData, its items, and the engine's spawn and pet services.</summary>
        sealed class Zone : IDisposable
        {
            readonly DynelRegistry _registry = new();
            readonly GameDataStore _data;
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            internal Zone()
            {
                var logger = new StubLogger();
                _data = new GameDataStore(logger);
                var catalog = new ItemTemplateCatalog(_data, logger);
                var items = new ItemBuilder(catalog, new StubInstanceIdAllocator(), logger);
                Playfield? playfield = null;
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(new PlayfieldLocality(PlayfieldId, null))
                    .AddSingleton<IGameData>(_data)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                    .AddSingleton<IItemBuilder>(items)
                    .AddSingleton<IItemTemplateCatalog>(catalog)
                    .AddSingleton(new GameplaySettings())
                    .AddSingleton(services => new SpawnService(services, _registry, logger, playfield!, Blank<PlayfieldManager>(), _data,
                        items, new HashItemMinter(_data, catalog, items), Blank<InventoryFlushService>(), Blank<TradeService>(),
                        Blank<CharacterSnapshotService>()))
                    .BuildServiceProvider();
                _playfield = playfield = BarePlayfield.Create(PlayfieldId, _services);
            }

            internal NpcCharacter Summon(string hash)
            {
                if (!_data.TryResolveMobTemplate(hash, 220, out MobTemplate _))
                    Assert.Inconclusive("The runtime GameData has no " + hash + " (set AO_REBIRTH_GAMEDATA_PATH).");
                Player engineer = TestWorld.CreatePlayer(1, "Engineer");
                engineer.Playfield = _playfield;
                engineer.Position = new Vector3(0, 0, 0);
                engineer.Stats.Set(CharacterStat.Level, 220);
                engineer.Stats.Set(CharacterStat.MaxHealth, 20000);
                engineer.Stats.Set(CharacterStat.Health, 20000);
                var session = new RecordingZoneSession { State = SessionState.InPlay };
                session.BindPlayer(engineer);
                engineer.Session = session;
                _registry.Register(engineer);

                NpcCharacter? pet = new PetService(_playfield, _data, new StubLogger()).Summon(engineer, hash, 220, -1);
                Assert.IsNotNull(pet, hash + " was summoned");
                return pet;
            }

            internal NpcCharacter Bag()
            {
                var bag = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 900001 }, new StubItemBuilder())
                {
                    Name = "Punching Bag", Playfield = _playfield, Attackable = true, Position = new Vector3(1, 0, 0)
                };
                bag.Stats.Set(CharacterStat.Level, 300);
                bag.Stats.Set(CharacterStat.MaxHealth, 4666667);
                bag.Stats.Set(CharacterStat.Health, 4666667);
                bag.Stats.Set(CharacterStat.AggDef, 100);
                foreach (CharacterStat armor in new[] { CharacterStat.MeleeAC, CharacterStat.ProjectileAC })
                    bag.Stats.Set(armor, BagArmor);
                _registry.Register(bag);
                return bag;
            }

            public void Dispose() => _services.Dispose();

            static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        }
    }
}
