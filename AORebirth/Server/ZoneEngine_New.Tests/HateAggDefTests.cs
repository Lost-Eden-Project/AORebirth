namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.IO;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using AORebirth.Core.GameData;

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
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// A Shadowlands mob moves its agg/def slider to the right for every player on its hate list beyond the first
    /// (Gameplay.json monsterAggDef: +20 a player up to 150, Reimagine's live measurements), swinging faster and being
    /// easier to hit, and back as they leave; Rubi-Ka mobs keep their slider; MonsterCombatRules.json "HateAggDef"
    /// changes the step for one mob. The full AggDef is no longer held to 100 anywhere, while a player's own slider
    /// request still is.
    /// </summary>
    [TestClass]
    public sealed class HateAggDefTests
    {
        const string HecklerHash = "HKLR";
        const string AdonisHecklerHash = "ADHK";
        const string StillHash = "STIL";
        const string LowCapHash = "LCAP";

        const double WeaponBaseSeconds = 3.0;

        [TestMethod]
        public void AShadowlandsMobClimbsTwentyPerPlayerFromItsTemplateUpToTheCapAndSwingsFaster()
        {
            using var world = new World(shadowlands: true);
            NpcCharacter heckler = world.Npc(HecklerHash, 1001, aggDef: 50);
            CharacterWeapon weapon = heckler.Weapons[WeaponSlot.MainHand]!;
            Assert.AreEqual(WeaponBaseSeconds - (50 - 75) / 100.0, weapon.AttackSpeed, 1e-9, "resting swing");

            int[] expected = { 50, 70, 90, 110, 130, 150, 150 };
            for (int n = 1; n <= expected.Length; n++)
            {
                heckler.Brain!.AddThreatFrom(world.Player(100 + n), 10f, fromDamage: true);
                Assert.AreEqual(expected[n - 1], heckler.Stats.GetOrZero(CharacterStat.AggDef), n + " players on the hate list");
            }

            // 150 is 1.0 s off the swing against one player: the 63% more swings Reimagine measured on a Chaotic Heckler.
            Assert.AreEqual(WeaponBaseSeconds - (150 - 75) / 100.0, weapon.AttackSpeed, 1e-9, "swing at six players");
            Assert.AreEqual(150, heckler.Stats.GetOrZero(CharacterStat.AggDef, StatDetail.Base), "the climb is written to the base slider");
        }

        [TestMethod]
        public void ARubiKaMobKeepsItsSliderWhateverTheCrowd()
        {
            using var world = new World(shadowlands: false);
            NpcCharacter aune = world.Npc(HecklerHash, 1001, aggDef: 50);
            for (int n = 1; n <= 6; n++)
                aune.Brain!.AddThreatFrom(world.Player(100 + n), 10f, fromDamage: true);

            Assert.AreEqual(50, aune.Stats.GetOrZero(CharacterStat.AggDef));
            Assert.AreEqual(6, aune.Brain!.Hate.Count, "every player is still hated");
        }

        [TestMethod]
        public void TheMobsOwnRuleSetsTheStepAndTheCapAndAStepOfZeroTurnsTheClimbOff()
        {
            using var world = new World(shadowlands: true);
            NpcCharacter adonis = world.Npc(AdonisHecklerHash, 1001, aggDef: 0);
            NpcCharacter still = world.Npc(StillHash, 1002, aggDef: 40);
            NpcCharacter lowCap = world.Npc(LowCapHash, 1003, aggDef: 50);
            for (int n = 1; n <= 4; n++)
            {
                Player player = world.Player(100 + n);
                adonis.Brain!.AddThreatFrom(player, 10f, fromDamage: true);
                still.Brain!.AddThreatFrom(player, 10f, fromDamage: true);
                lowCap.Brain!.AddThreatFrom(player, 10f, fromDamage: true);
            }

            Assert.AreEqual(30, adonis.Stats.GetOrZero(CharacterStat.AggDef), "Adonis Hecklers step 10 a player");
            Assert.AreEqual(40, still.Stats.GetOrZero(CharacterStat.AggDef), "a step of 0 leaves the slider alone");
            Assert.AreEqual(90, lowCap.Stats.GetOrZero(CharacterStat.AggDef), "the mob's own cap holds the climb");
        }

        [TestMethod]
        public void ATemplateAlreadyAboveTheCapStaysWhereItIs()
        {
            using var world = new World(shadowlands: true);
            NpcCharacter boss = world.Npc(HecklerHash, 1001, aggDef: 160);
            for (int n = 1; n <= 3; n++)
                boss.Brain!.AddThreatFrom(world.Player(100 + n), 10f, fromDamage: true);

            Assert.AreEqual(160, boss.Stats.GetOrZero(CharacterStat.AggDef));
        }

        [TestMethod]
        public void OnlyPlayersStillOnThePlayfieldCountAndTheSliderComesBackDownWhenTheyLeave()
        {
            using var world = new World(shadowlands: true);
            NpcCharacter heckler = world.Npc(HecklerHash, 1001, aggDef: 50);
            Player first = world.Player(101);
            Player second = world.Player(102);
            Player third = world.Player(103);
            NpcCharacter rival = world.Npc(HecklerHash, 1002, aggDef: 50);

            heckler.Brain!.AddThreatFrom(first, 10f, fromDamage: true);
            heckler.Brain.AddThreatFrom(second, 10f, fromDamage: true);
            heckler.Brain.AddThreatFrom(rival, 10f, fromDamage: true);
            Assert.AreEqual(70, heckler.Stats.GetOrZero(CharacterStat.AggDef), "an NPC (a pet, a rival) on the list is not a player");

            heckler.Brain.AddThreatFrom(third, 10f, fromDamage: true);
            Assert.AreEqual(90, heckler.Stats.GetOrZero(CharacterStat.AggDef));

            // The third player zones out: the next hate act recounts without them.
            world.Leave(third);
            heckler.Brain.AddThreatFrom(first, 10f, fromDamage: true);
            Assert.AreEqual(70, heckler.Stats.GetOrZero(CharacterStat.AggDef), "a player who left the playfield no longer counts");

            // The fight ends (reset, calm): the template's slider is back, so the next pull starts from it.
            heckler.Brain.ClearHate();
            Assert.AreEqual(50, heckler.Stats.GetOrZero(CharacterStat.AggDef), "the resting slider after the fight");
            Assert.AreEqual(WeaponBaseSeconds - (50 - 75) / 100.0, heckler.Weapons[WeaponSlot.MainHand]!.AttackSpeed, 1e-9);

            heckler.Brain.AddThreatFrom(first, 10f, fromDamage: true);
            heckler.Brain.AddThreatFrom(second, 10f, fromDamage: true);
            Assert.AreEqual(70, heckler.Stats.GetOrZero(CharacterStat.AggDef), "the next fight climbs from the resting slider again");
        }

        [TestMethod]
        public void TheBrainsThinkTakesTheSliderBackDownOnceEveryoneIsGone()
        {
            using var world = new World(shadowlands: true);
            NpcCharacter heckler = world.Npc(HecklerHash, 1001, aggDef: 50);
            Player first = world.Player(101);
            Player second = world.Player(102);
            heckler.Brain!.AddThreatFrom(first, 10f, fromDamage: true);
            heckler.Brain.AddThreatFrom(second, 10f, fromDamage: true);
            Assert.AreEqual(70, heckler.Stats.GetOrZero(CharacterStat.AggDef));

            world.Leave(first);
            world.Leave(second);
            heckler.Brain.Tick(NpcAiRules.BrainThinkSeconds);

            Assert.AreEqual(50, heckler.Stats.GetOrZero(CharacterStat.AggDef), "nobody left to fight: the slider rests");
        }

        [TestMethod]
        public void TheSwingClockAndTheHitCurveTakeTheFullAggDefPast100()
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

            // A defender at 150 is easier to hit than one at 100 by the same curve: the (AggDef + 100) / 500 term goes on.
            double rating = (500.0 - 1000.0) / (1000.0 + 500.0);
            Assert.AreEqual(0.5 + rating + (100 + 100) / 500.0 + DamageCalculator.NanoLandFloor, DamageCalculator.NanoLandChance(500, 1000, 100), 1e-9);
            Assert.AreEqual(0.5 + rating + (150 + 100) / 500.0 + DamageCalculator.NanoLandFloor, DamageCalculator.NanoLandChance(500, 1000, 150), 1e-9);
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

        [TestMethod]
        public void GameplaySettingsRefuseANegativeStepOrACapOutOfRange()
        {
            Assert.IsTrue(new GameplayMonsterAggDef().IsValid, "the defaults (0 / 20 / 150) are valid");
            Assert.IsFalse(new GameplayMonsterAggDef { ShadowlandsPerPlayer = -1 }.IsValid);
            Assert.IsFalse(new GameplayMonsterAggDef { PerPlayer = -5 }.IsValid);
            Assert.IsFalse(new GameplayMonsterAggDef { Max = -101 }.IsValid);
            Assert.IsFalse(new GameplayMonsterAggDef { Max = 1001 }.IsValid);
            Assert.AreEqual(20, new GameplayMonsterAggDef().StepFor(shadowlands: true));
            Assert.AreEqual(0, new GameplayMonsterAggDef().StepFor(shadowlands: false));
        }

        /// <summary>One playfield, Shadowlands or Rubi-Ka by its metadata, with a MonsterCombatRules.json of its own.</summary>
        sealed class World : IDisposable
        {
            const int PlayfieldId = 4001;

            readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-hateaggdef-test-" + Guid.NewGuid().ToString("N"));
            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            internal World(bool shadowlands)
            {
                Directory.CreateDirectory(_root);
                File.WriteAllText(Path.Combine(_root, MonsterCombatRulesCatalog.FileName),
                    "{\"" + AdonisHecklerHash + "\":{\"HateAggDef\":{\"PerPlayer\":10}},"
                    + "\"" + StillHash + "\":{\"HateAggDef\":{\"PerPlayer\":0}},"
                    + "\"" + LowCapHash + "\":{\"HateAggDef\":{\"PerPlayer\":20,\"Max\":90}}}");
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IGameData>(new StubGameData(HashItemCatalog.Parse("{}"), rootPath: _root))
                    .AddSingleton(new GameplaySettings())
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
                // ExpansionPlayfield 1 is read from this metadata bit (PlayfieldEntryFlags.ShadowlandsMetaDataBit).
                Set("<MetaData>k__BackingField", new PlayfieldMetaData { UnknownV9A = shadowlands ? PlayfieldEntryFlags.ShadowlandsMetaDataBit : 0 });
            }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            /// <summary>A hostile monster of <paramref name="hash"/> resting at <paramref name="aggDef"/>, with a 3 s weapon and its brain.</summary>
            internal NpcCharacter Npc(string hash, int instance, int aggDef)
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
                npc.Stats.Set(CharacterStat.Level, 200);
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

            internal Player Player(int instance)
            {
                Player player = TestWorld.CreatePlayer(instance, "Fighter" + instance);
                player.Playfield = _playfield;
                player.Position = new Vector3(2, 0, 0);
                player.Stats.Set(CharacterStat.Level, 220);
                player.Stats.Set(CharacterStat.MaxHealth, 20000);
                player.Stats.Set(CharacterStat.Health, 20000);
                _registry.Register(player);
                _locality.RegisterDynel(player);
                return player;
            }

            /// <summary>The player zones out: gone from the playfield's registry.</summary>
            internal void Leave(Player player)
            {
                _locality.UnregisterDynel(player);
                _registry.Unregister(player.Identity);
                player.Playfield = null;
            }

            public void Dispose()
            {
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
    }
}
