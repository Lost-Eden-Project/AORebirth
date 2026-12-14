namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.IO;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using AORebirth.Core.GameData;
    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.MessageHandlers;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Pets;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// A monster's agg/def slider comes from its fight, not its template (Gameplay.json monsterAggDef, Reimagine's live
    /// measurements across Rubi-Ka, the Shadowlands, aliens and bosses): 20 for every live target on its hate list,
    /// pets and other NPCs included, plus 3 for every level it has over the target it is on, held from 0 to 150. The
    /// level term waits for the target to settle, is dropped while a pet flicker has the mob on the owner, and the
    /// template's slider is back once nobody is left. The full AggDef is not held to 100 for the swing clock, while
    /// the hit curve takes at most 100 and a player's own slider request is held to 100.
    /// </summary>
    [TestClass]
    public sealed class HateAggDefTests
    {
        const string HecklerHash = "HKLR";

        const double WeaponBaseSeconds = 3.0;

        // Enough game time for one brain think, whatever the brain's start phase.
        const double Think = 0.6;

        // Thinks after a target swap until the level term counts: topTargetSettleSeconds (2 s) held after the swap is seen.
        const int SettleThinks = 6;

        [TestMethod]
        public void TwentyATargetAtOnceAndThreeALevelOverTheOneItFightsOnceSettled()
        {
            using var world = new World();
            NpcCharacter heckler = world.Npc(HecklerHash, 1001, aggDef: 50, level: 200);
            Player tank = world.Player(101, level: 220);
            Player doc = world.Player(102, level: 220);
            Player twink = world.Player(103, level: 180);

            // The pull: one target, no settled top yet.
            heckler.Brain!.AddThreatFrom(tank, 100f, fromDamage: true);
            Assert.AreEqual(20, heckler.Stats.GetOrZero(CharacterStat.AggDef), "one target at the pull");
            heckler.Brain.AddThreatFrom(doc, 10f, fromDamage: true);
            heckler.Brain.AddThreatFrom(twink, 10f, fromDamage: true);
            Assert.AreEqual(60, heckler.Stats.GetOrZero(CharacterStat.AggDef), "three targets, each at once");

            // The brain takes the tank; held for less than the settle time the level term stays out.
            heckler.Brain.Tick(Think);
            Assert.AreEqual(tank.Identity, heckler.Brain.CurrentTarget);
            Assert.AreEqual(60, heckler.Stats.GetOrZero(CharacterStat.AggDef), "a target just taken is no clear top yet");

            // Settled on a 220 at level 200: 60 + 3 x (200 - 220) = 0.
            for (int i = 0; i < SettleThinks; i++)
                heckler.Brain.Tick(Think);
            Assert.AreEqual(tank.Identity, heckler.Brain.CurrentTarget);
            Assert.AreEqual(0, heckler.Stats.GetOrZero(CharacterStat.AggDef), "twenty levels under its tank: full def");

            // The twink out-threats the tank: at the next aggro decision the swap drops the term again until the twink
            // has been held as long.
            heckler.Brain.AddThreatFrom(twink, 1000f, fromDamage: true);
            TickUntilOn(heckler.Brain, twink);
            Assert.AreEqual(60, heckler.Stats.GetOrZero(CharacterStat.AggDef), "a swap: no clear top until settled");
            for (int i = 0; i < SettleThinks; i++)
                heckler.Brain.Tick(Think);
            Assert.AreEqual(120, heckler.Stats.GetOrZero(CharacterStat.AggDef), "settled on a 180 at level 200: 60 + 60");
            Assert.AreEqual(120, heckler.Stats.GetOrZero(CharacterStat.AggDef, StatDetail.Base), "written to the base slider");
        }

        [TestMethod]
        public void PetsAndOtherNpcsOnTheListCountAsTargets()
        {
            using var world = new World();
            NpcCharacter heckler = world.Npc(HecklerHash, 1001, aggDef: 50);
            Player owner = world.Player(101);
            NpcCharacter pet = world.Pet(owner, 2001);
            NpcCharacter rival = world.Npc(HecklerHash, 1002, aggDef: 50);

            heckler.Brain!.AddThreatFrom(owner, 10f, fromDamage: true);
            Assert.AreEqual(20, heckler.Stats.GetOrZero(CharacterStat.AggDef));
            heckler.Brain.AddThreatFrom(pet, 10f, fromDamage: true);
            Assert.AreEqual(40, heckler.Stats.GetOrZero(CharacterStat.AggDef), "a player's pet is a target");
            heckler.Brain.AddThreatFrom(rival, 10f, fromDamage: true);
            Assert.AreEqual(60, heckler.Stats.GetOrZero(CharacterStat.AggDef), "another NPC is a target");
            heckler.Brain.AddThreatFrom(world.Player(102), 10f, fromDamage: true);
            Assert.AreEqual(80, heckler.Stats.GetOrZero(CharacterStat.AggDef));

            // The pet is gone (despawned, dismissed): off the count at the next hate act.
            world.Despawn(pet);
            heckler.Brain.AddThreatFrom(owner, 10f, fromDamage: true);
            Assert.AreEqual(60, heckler.Stats.GetOrZero(CharacterStat.AggDef), "a pet that left no longer counts");
        }

        [TestMethod]
        public void TheSliderIsHeldBetweenTheFloorAndTheCapWhateverTheLevels()
        {
            using var world = new World();
            NpcCharacter low = world.Npc(HecklerHash, 1001, aggDef: 50, level: 150);
            NpcCharacter boss = world.Npc(HecklerHash, 1002, aggDef: 50, level: 260);
            CharacterWeapon bossWeapon = boss.Weapons[WeaponSlot.MainHand]!;
            Player tank = world.Player(101, level: 220);
            low.Brain!.AddThreatFrom(tank, 100f, fromDamage: true);
            boss.Brain!.AddThreatFrom(tank, 100f, fromDamage: true);
            for (int i = 0; i < SettleThinks + 1; i++)
            {
                low.Brain.Tick(Think);
                boss.Brain.Tick(Think);
            }

            Assert.AreEqual(0, low.Stats.GetOrZero(CharacterStat.AggDef), "20 - 210 is held at 0");
            Assert.AreEqual(140, boss.Stats.GetOrZero(CharacterStat.AggDef), "20 + 120");

            boss.Brain.AddThreatFrom(world.Player(102), 10f, fromDamage: true);
            Assert.AreEqual(150, boss.Stats.GetOrZero(CharacterStat.AggDef), "40 + 120 is held at 150");
            Assert.AreEqual(WeaponBaseSeconds - (150 - 75) / 100.0, bossWeapon.AttackSpeed, 1e-9, "the slider drives the swing");
        }

        [TestMethod]
        public void APetFlickerOntoTheOwnerDropsTheLevelTermHoweverLongItHoldsThem()
        {
            using var world = new World();
            NpcCharacter heckler = world.Npc(HecklerHash, 1001, aggDef: 50, level: 200);
            Player owner = world.Player(101, level: 220);
            NpcCharacter pet = world.Pet(owner, 2001, level: 200);
            var roll = new FixedRoll(0.99);
            heckler.Brain!.AggroRandom = roll;
            heckler.Brain.AddThreatFrom(pet, 100f, fromDamage: true);
            heckler.Brain.AddThreatFrom(owner, 50f, fromDamage: true);

            // On the pet by threat, settled: 40 + 3 x (200 - 200).
            for (int i = 0; i < SettleThinks + 1; i++)
                heckler.Brain.Tick(Think);
            Assert.AreEqual(pet.Identity, heckler.Brain.CurrentTarget);
            Assert.AreEqual(40, heckler.Stats.GetOrZero(CharacterStat.AggDef));

            // The flicker turns it on the owner at the next aggro decision, and a stay roll keeps it there well past the
            // settle time: the owner is no clear top, so the term stays out (settled on a 220 it would read 40 - 60,
            // held at 0).
            roll.Value = 0.0;
            TickUntilOn(heckler.Brain, owner);
            for (int i = 0; i < SettleThinks * 2; i++)
            {
                heckler.Brain.Tick(Think);
                Assert.AreEqual(owner.Identity, heckler.Brain.CurrentTarget, "think " + i);
                Assert.AreEqual(40, heckler.Stats.GetOrZero(CharacterStat.AggDef), "flickered onto the owner, think " + i);
            }

            // The owner out-threats the pet: now on them by threat, the term counts once settled.
            heckler.Brain.AddThreatFrom(owner, 1000f, fromDamage: true);
            TickUntilOn(heckler.Brain, owner);
            for (int i = 0; i < SettleThinks; i++)
                heckler.Brain.Tick(Think);
            Assert.AreEqual(owner.Identity, heckler.Brain.CurrentTarget);
            Assert.AreEqual(0, heckler.Stats.GetOrZero(CharacterStat.AggDef), "the owner on top by threat: 40 - 60, held at 0");
        }

        [TestMethod]
        public void OnlyTargetsStillOnThePlayfieldCountAndTheTemplateSliderIsBackWhenTheyLeave()
        {
            using var world = new World();
            NpcCharacter heckler = world.Npc(HecklerHash, 1001, aggDef: 50);
            Player first = world.Player(101);
            Player second = world.Player(102);
            Player third = world.Player(103);

            heckler.Brain!.AddThreatFrom(first, 10f, fromDamage: true);
            heckler.Brain.AddThreatFrom(second, 10f, fromDamage: true);
            heckler.Brain.AddThreatFrom(third, 10f, fromDamage: true);
            Assert.AreEqual(60, heckler.Stats.GetOrZero(CharacterStat.AggDef));

            // The third player zones out: the next hate act recounts without them.
            world.Leave(third);
            heckler.Brain.AddThreatFrom(first, 10f, fromDamage: true);
            Assert.AreEqual(40, heckler.Stats.GetOrZero(CharacterStat.AggDef), "a player who left the playfield no longer counts");

            // The fight ends (reset, calm): the template's slider is back, so the next pull starts from the formula again.
            heckler.Brain.ClearHate();
            Assert.AreEqual(50, heckler.Stats.GetOrZero(CharacterStat.AggDef), "the resting slider after the fight");
            Assert.AreEqual(WeaponBaseSeconds - (50 - 75) / 100.0, heckler.Weapons[WeaponSlot.MainHand]!.AttackSpeed, 1e-9);

            heckler.Brain.AddThreatFrom(first, 10f, fromDamage: true);
            Assert.AreEqual(20, heckler.Stats.GetOrZero(CharacterStat.AggDef), "the next fight starts from the formula, not from 50");
        }

        [TestMethod]
        public void TheBrainsThinkPutsTheTemplateSliderBackOnceEveryoneIsGone()
        {
            using var world = new World();
            NpcCharacter heckler = world.Npc(HecklerHash, 1001, aggDef: 50);
            Player first = world.Player(101);
            Player second = world.Player(102);
            heckler.Brain!.AddThreatFrom(first, 10f, fromDamage: true);
            heckler.Brain.AddThreatFrom(second, 10f, fromDamage: true);
            Assert.AreEqual(40, heckler.Stats.GetOrZero(CharacterStat.AggDef));

            world.Leave(first);
            world.Leave(second);
            heckler.Brain.Tick(Think);

            Assert.AreEqual(50, heckler.Stats.GetOrZero(CharacterStat.AggDef), "nobody left to fight: the template's slider");
        }

        [TestMethod]
        public void TheRuleTurnedOffLeavesTheTemplateSliderAlone()
        {
            using var world = new World(new GameplaySettings { MonsterAggDef = new GameplayMonsterAggDef { PerTarget = 0, PerLevel = 0 } });
            NpcCharacter heckler = world.Npc(HecklerHash, 1001, aggDef: 50);
            heckler.Brain!.AddThreatFrom(world.Player(101), 10f, fromDamage: true);
            heckler.Brain.AddThreatFrom(world.Player(102), 10f, fromDamage: true);
            heckler.Brain.Tick(Think);

            Assert.AreEqual(50, heckler.Stats.GetOrZero(CharacterStat.AggDef));
            Assert.AreEqual(2, heckler.Brain.Hate.Count, "every player is still hated");
        }

        [TestMethod]
        public void TheShippedConfigCarriesTheMeasuredFormulaAndBadValuesAreRefused()
        {
            GameplayMonsterAggDef shipped = GameplaySettings.Load(ShippedGameplayConfig()).MonsterAggDef;
            Assert.AreEqual(20, shipped.PerTarget);
            Assert.AreEqual(3, shipped.PerLevel);
            Assert.AreEqual(0, shipped.Min);
            Assert.AreEqual(150, shipped.Max);
            Assert.AreEqual(2.0, shipped.TopTargetSettleSeconds);
            Assert.IsTrue(shipped.Enabled);

            Assert.AreEqual(5, shipped.For(1, -5), "one target, five levels under");
            Assert.AreEqual(0, shipped.For(1, -20), "held at the floor");
            Assert.AreEqual(120, shipped.For(6, null), "six targets, no clear top");
            Assert.AreEqual(150, shipped.For(3, 40), "held at the cap");

            Assert.IsTrue(new GameplayMonsterAggDef().IsValid, "the defaults are the shipped values");
            Assert.IsFalse(new GameplayMonsterAggDef { PerTarget = -1 }.IsValid);
            Assert.IsFalse(new GameplayMonsterAggDef { PerLevel = -1 }.IsValid);
            Assert.IsFalse(new GameplayMonsterAggDef { Min = -101 }.IsValid);
            Assert.IsFalse(new GameplayMonsterAggDef { Max = 1001 }.IsValid);
            Assert.IsFalse(new GameplayMonsterAggDef { Min = 100, Max = 50 }.IsValid);
            Assert.IsFalse(new GameplayMonsterAggDef { TopTargetSettleSeconds = -1 }.IsValid);
            Assert.IsFalse(new GameplayMonsterAggDef { PerTarget = 0, PerLevel = 0 }.Enabled);
        }

        /// <summary>Thinks until the brain's next aggro decision has it on <paramref name="target"/>; fails if it never gets there.</summary>
        static void TickUntilOn(NpcBrain brain, Character target)
        {
            for (int i = 0; i < 6; i++)
            {
                brain.Tick(Think);
                if (brain.CurrentTarget == target.Identity)
                    return;
            }

            Assert.Fail("the brain never turned on " + target.Identity + "; it is on " + brain.CurrentTarget);
        }

        static string ShippedGameplayConfig([CallerFilePath] string here = "")
            => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "Config", "Gameplay.json"));

        [TestMethod]
        public void TheSwingClockTakesTheFullAggDefPast100ButTheHitCurveStopsAt100()
        {
            Player player = TestWorld.CreatePlayer(7);
            var weapon = new CharacterWeapon();
            weapon.ConfigureBaseSpeeds(WeaponBaseSeconds, WeaponBaseSeconds);
            player.SetWeapon(WeaponSlot.MainHand, weapon);
            player.Stats.Set(CharacterStat.AggDef, 100, StatDetail.Base, dirty: true);
            Assert.AreEqual(WeaponBaseSeconds - 0.25, weapon.AttackSpeed, 1e-9, "full agg on the slider");

            // An item bonus takes the full stat to 150: another half second off the swing, no clamp.
            player.Stats.Set(CharacterStat.AggDef, 50, StatDetail.Bonus, dirty: true);
            Assert.AreEqual(150, player.Stats.GetOrZero(CharacterStat.AggDef));
            Assert.AreEqual(WeaponBaseSeconds - 0.75, weapon.AttackSpeed, 1e-9, "slider plus item bonus");
            Assert.AreEqual(WeaponBaseSeconds - 0.75, weapon.RechargeSpeed, 1e-9);

            // A defender at 150 is no easier to hit than one at 100: the hit curve takes min(AggDef, 100) (Reimagine),
            // while the swing clock above keeps going.
            double rating = (500.0 - 1000.0) / (1000.0 + 500.0);
            Assert.AreEqual(0.5 + rating + (100 + 100) / 500.0 + DamageCalculator.NanoLandFloor, DamageCalculator.NanoLandChance(500, 1000, 100), 1e-9);
            Assert.AreEqual(0.5 + rating + (100 + 100) / 500.0 + DamageCalculator.NanoLandFloor, DamageCalculator.NanoLandChance(500, 1000, 150), 1e-9);
            Assert.AreEqual(0.5 + rating + (60 + 100) / 500.0 + DamageCalculator.NanoLandFloor, DamageCalculator.NanoLandChance(500, 1000, 60), 1e-9,
                "below 100 the modified AggDef still counts");
        }

        [TestMethod]
        public void APlayersOwnSliderRequestIsStillHeldTo100()
        {
            Player player = TestWorld.CreatePlayer(8);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            player.Session = session;
            session.BindPlayer(player);
            var handler = new SetStatMessageHandler();

            handler.Handle(new SetStatMessage { Identity = player.Identity, Stat = (LostEden.Protocol.GameData.Stat)51, Value = 150 }, session);
            Assert.AreEqual(100, player.Stats.GetOrZero(CharacterStat.AggDef, StatDetail.Base), "full agg is the most a player may ask for");

            handler.Handle(new SetStatMessage { Identity = player.Identity, Stat = (LostEden.Protocol.GameData.Stat)51, Value = -150 }, session);
            Assert.AreEqual(-100, player.Stats.GetOrZero(CharacterStat.AggDef, StatDetail.Base), "full def is the least");

            handler.Handle(new SetStatMessage { Identity = player.Identity, Stat = (LostEden.Protocol.GameData.Stat)51, Value = 40 }, session);
            Assert.AreEqual(40, player.Stats.GetOrZero(CharacterStat.AggDef, StatDetail.Base));
        }

        /// <summary>One playfield with its brains' settings, and the registry a brain counts its targets from.</summary>
        sealed class World : IDisposable
        {
            const int PlayfieldId = 4001;

            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            internal World(GameplaySettings? settings = null)
            {
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IGameData>(new StubGameData(HashItemCatalog.Parse("{}")))
                    .AddSingleton(settings ?? new GameplaySettings())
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

            /// <summary>A hostile monster of <paramref name="hash"/> resting at <paramref name="aggDef"/>, with a 3 s weapon and its brain.</summary>
            internal NpcCharacter Npc(string hash, int instance, int aggDef, int level = 200)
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
                npc.Stats.Set(CharacterStat.AggDef, aggDef);
                var weapon = new CharacterWeapon();
                weapon.ConfigureBaseSpeeds(WeaponBaseSeconds, WeaponBaseSeconds);
                npc.SetWeapon(WeaponSlot.MainHand, weapon);
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
                NpcBrain.Create(npc, at);
                return npc;
            }

            /// <summary><paramref name="owner"/>'s attack pet, standing by them, with its own brain.</summary>
            internal NpcCharacter Pet(Player owner, int instance, int level = 200)
            {
                NpcCharacter pet = Npc("SPET", instance, aggDef: 0, level: level);
                pet.Position = new Vector3(1.5f, 0, 0);
                pet.BindPet(new PetController(owner, PetTypes.Attack, "synthetic-pet", level, expiresUtc: null));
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
                _registry.Register(player);
                _locality.RegisterDynel(player);
                return player;
            }

            /// <summary>The NPC despawns: gone from the playfield's registry.</summary>
            internal void Despawn(NpcCharacter npc)
            {
                _locality.UnregisterDynel(npc);
                _registry.Unregister(npc.Identity);
            }

            /// <summary>The player zones out: gone from the playfield's registry.</summary>
            internal void Leave(Player player)
            {
                _locality.UnregisterDynel(player);
                _registry.Unregister(player.Identity);
                player.Playfield = null;
            }

            public void Dispose() => _services.Dispose();
        }

        sealed class FixedRoll : Random
        {
            public FixedRoll(double value) => Value = value;

            public double Value { get; set; }

            public override double NextDouble() => Value;
        }
    }
}
