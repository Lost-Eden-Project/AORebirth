namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.IO;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Team request 30: Foreman's monsters let a player wearing the clearance card for their area pass
    /// (MonsterCombatRules.json "IgnoresWearers"). They never start the fight, but still fight back and still answer a
    /// call for help.
    /// </summary>
    [TestClass]
    public sealed class ClearanceCardAggroTests
    {
        const string LowerAreaHash = "CLRA";
        const string UpperAreaHash = "CLRG";
        const int Alpha = 258739;
        const int Beta = 258784;
        const int Gamma = 258785;
        const string AggressiveHash = "CLRX";
        const string MedusaHash = "CLRM";

        [TestMethod]
        public void MonsterLetsAPlayerWearingItsCardPassAndStillPullsOneWithout()
        {
            using var world = new World();
            NpcCharacter npc = world.Npc(LowerAreaHash, 1001);
            Player wearer = world.Player(11);
            Player bare = world.Player(12);
            Assert.IsTrue(wearer.Inventory.Equipment.Add(1, Card(Alpha)), "the card goes on HUD 1");

            npc.Brain!.TryProximityAggro(wearer);
            npc.Brain.TryProximityAggro(bare);

            Assert.IsFalse(npc.Brain.Hate.Contains(wearer.Identity), "the clearance card wearer was attacked on sight");
            Assert.IsTrue(npc.Brain.Hate.Contains(bare.Identity), "a player without a card was let pass");
        }

        [TestMethod]
        public void AHigherCardCoversTheLowerAreasAndALowerCardDoesNotCoverAHigherOne()
        {
            using var world = new World();
            NpcCharacter lower = world.Npc(LowerAreaHash, 1001);
            NpcCharacter upper = world.Npc(UpperAreaHash, 1002);
            Player gamma = world.Player(21);
            Player alpha = world.Player(22);
            Assert.IsTrue(gamma.Inventory.Equipment.Add(1, Card(Gamma)));
            Assert.IsTrue(alpha.Inventory.Equipment.Add(1, Card(Alpha)));

            lower.Brain!.TryProximityAggro(gamma);
            upper.Brain!.TryProximityAggro(gamma);
            upper.Brain.TryProximityAggro(alpha);

            Assert.IsFalse(lower.Brain.Hate.Contains(gamma.Identity), "Gamma must cover the Alpha area");
            Assert.IsFalse(upper.Brain.Hate.Contains(gamma.Identity), "Gamma must cover its own area");
            Assert.IsTrue(upper.Brain.Hate.Contains(alpha.Identity), "an Alpha card got a player through the Gamma area");
        }

        [TestMethod]
        public void ACardInTheBagDoesNotCount()
        {
            using var world = new World();
            NpcCharacter npc = world.Npc(LowerAreaHash, 1001);
            Player carrier = world.Player(31);
            Assert.IsTrue(carrier.Inventory.Inventory.Add(carrier.Inventory.Inventory.Offset, Card(Gamma)));

            npc.Brain!.TryProximityAggro(carrier);

            Assert.IsTrue(npc.Brain.Hate.Contains(carrier.Identity), "a card carried in the bag let the player pass");
        }

        [TestMethod]
        public void MonsterFightsBackAgainstACardWearerAndAnswersCallsForHelp()
        {
            using var world = new World();
            NpcCharacter hit = world.Npc(LowerAreaHash, 1001);
            NpcCharacter mate = world.Npc(LowerAreaHash, 1002, new Vector3(2, 0, 0));
            Player wearer = world.Player(41);
            Assert.IsTrue(wearer.Inventory.Equipment.Add(1, Card(Beta)));

            hit.Brain!.AddThreatFrom(wearer, 50f, fromDamage: true);

            Assert.IsTrue(hit.Brain.Hate.Contains(wearer.Identity), "the card wearer hit it and it did not fight back");
            Assert.IsTrue(mate.Brain!.Hate.Contains(wearer.Identity), "its mate did not answer the call for help");

            // Taking the card off: the next monster pulls on sight again.
            NpcCharacter next = world.Npc(LowerAreaHash, 1003, new Vector3(6, 0, 0));
            Assert.IsNotNull(wearer.Inventory.Equipment.Remove(1));
            next.Brain!.TryProximityAggro(wearer);
            Assert.IsTrue(next.Brain.Hate.Contains(wearer.Identity), "a player who took the card off still passed");
        }

        /// <summary>
        /// Team request 69: a Foreman's monster gray to a higher-level player still pulls them when its rules list
        /// "Aggressive"; only the clearance card lets them pass. Without the feature a gray monster leaves them alone.
        /// </summary>
        [TestMethod]
        public void AnAggressiveGrayMonsterPullsAHigherLevelPlayerUnlessTheyWearItsCard()
        {
            using var world = new World();
            NpcCharacter plain = world.Npc(LowerAreaHash, 1001);
            NpcCharacter aggressive = world.Npc(LowerAreaHash, 1002, aggressive: true);
            Player bare = world.Player(51, level: 220);
            Player wearer = world.Player(52, level: 220);
            Assert.IsTrue(wearer.Inventory.Equipment.Add(1, Card(Alpha)));
            Assert.IsTrue(ZoneEngine_New.Core.Teams.TeamLevelEligibility.Current.IsTooLowForMember(220, 60),
                "a level 60 monster is not gray to a level 220 player, so this test proves nothing");

            plain.Brain!.TryProximityAggro(bare);
            Assert.IsFalse(plain.Brain.Hate.Contains(bare.Identity), "a gray monster without Aggressive started a fight");

            aggressive.Brain!.TryProximityAggro(bare);
            aggressive.Brain.TryProximityAggro(wearer);

            Assert.IsTrue(aggressive.Brain.Hate.Contains(bare.Identity), "an Aggressive gray monster let a player without a card pass");
            Assert.IsFalse(aggressive.Brain.Hate.Contains(wearer.Identity), "an Aggressive monster attacked a clearance card wearer");
        }

        /// <summary>
        /// Team request 187: gray is the client's rule, the player's level less their Xp.json XPKillRange, not the wider
        /// team level range: a level 60 monster pulls a level 76 player (range 16) and leaves a level 77 one alone.
        /// </summary>
        [TestMethod]
        public void AMonsterStopsAttackingOnSightAtTheLevelTheClientShowsItGray()
        {
            using var world = new World();
            NpcCharacter monster = world.Npc(LowerAreaHash, 1001);
            Player last = world.Player(61, level: 76);
            Player gray = world.Player(62, level: 77);
            Assert.IsFalse(ZoneEngine_New.Core.Teams.TeamLevelEligibility.Current.IsTooLowForMember(77, 60),
                "the team range already excludes it, so this test proves nothing");

            monster.Brain!.TryProximityAggro(gray);
            Assert.IsFalse(monster.Brain.Hate.Contains(gray.Identity), "a gray monster started a fight");
            monster.Brain.TryProximityAggro(last);
            Assert.IsTrue(monster.Brain.Hate.Contains(last.Identity), "a monster that is not gray let the player pass");

            monster.Brain.AddThreatFrom(gray, 50f, fromDamage: true);
            Assert.IsTrue(monster.Brain.Hate.Contains(gray.Identity), "it still fights back when attacked");
        }

        [TestMethod]
        public void AggressiveLoadsFromMonsterCombatRulesFeatures()
        {
            using var world = new World();
            Assert.IsTrue(MonsterCombatRulesCatalog.For(world.Root).TryGet(AggressiveHash, out MonsterCombatRules rules));
            CollectionAssert.Contains(rules.Features!, NpcFeature.Aggressive);
        }

        /// <summary>
        /// Bug 55: medusas attacked female characters on sight. "IgnoresSexes" lets them pass; male and Atrox (neither
        /// male nor female) characters are still attacked, and a disguise does not change who is let pass.
        /// </summary>
        [TestMethod]
        public void AMedusaLetsFemaleCharactersPassAndPullsTheOthers()
        {
            using var world = new World();
            NpcCharacter medusa = world.Npc(MedusaHash, 1001);
            NpcCharacter other = world.Npc(LowerAreaHash, 1002);
            Player female = world.Player(71, sex: Gender.Female);
            Player male = world.Player(72, sex: Gender.Male);
            Player atrox = world.Player(73, sex: (Gender)1);
            Player disguised = world.Player(74, sex: Gender.Male);
            disguised.Stats.Set(CharacterStat.VisualSex, (int)Gender.Female);

            foreach (Player player in new[] { female, male, atrox, disguised })
                medusa.Brain!.TryProximityAggro(player);

            Assert.IsFalse(medusa.Brain!.Hate.Contains(female.Identity), "a medusa attacked a female character on sight");
            Assert.IsTrue(medusa.Brain.Hate.Contains(male.Identity), "a medusa let a male character pass");
            Assert.IsTrue(medusa.Brain.Hate.Contains(atrox.Identity), "a medusa let an Atrox pass");
            Assert.IsTrue(medusa.Brain.Hate.Contains(disguised.Identity), "a disguise let a male character pass");
            // Last: its call for help would bring the medusa, which answers one as usual.
            other.Brain!.TryProximityAggro(female);
            Assert.IsTrue(other.Brain!.Hate.Contains(female.Identity), "a monster without the rule let a female character pass");
        }

        [TestMethod]
        public void AMedusaFightsBackAgainstAFemaleCharacterAndItsMatesHelp()
        {
            using var world = new World();
            NpcCharacter hit = world.Npc(MedusaHash, 1001);
            NpcCharacter mate = world.Npc(MedusaHash, 1002, new Vector3(2, 0, 0));
            Player female = world.Player(81, sex: Gender.Female);

            hit.Brain!.AddThreatFrom(female, 50f, fromDamage: true);

            Assert.IsTrue(hit.Brain.Hate.Contains(female.Identity), "she hit it and it did not fight back");
            Assert.IsTrue(mate.Brain!.Hate.Contains(female.Identity), "its mate did not answer the call for help");
        }

        /// <summary>A medusa that comes from a spawn group: the spawn's hash is the group's, the rule is the monster's.</summary>
        [TestMethod]
        public void TheRuleIsAlsoFoundByTheMonstersOwnHash()
        {
            using var world = new World();
            NpcCharacter medusa = world.Npc(MedusaHash, 1001);
            medusa.SpawnHash = "CLGR";
            Player female = world.Player(91, sex: Gender.Female);

            medusa.Brain!.TryProximityAggro(female);

            Assert.IsFalse(medusa.Brain.Hate.Contains(female.Identity), "a medusa from a group attacked a female character");
        }

        static Item Card(int id) => TestWorld.CreateItem(lowId: id, highId: id, name: "Security Clearance ID Card");

        sealed class World : IDisposable
        {
            const int PlayfieldId = 1941;

            readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-clearance-test-" + Guid.NewGuid().ToString("N"));
            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            internal World()
            {
                Directory.CreateDirectory(_root);
                File.WriteAllText(Path.Combine(_root, MonsterCombatRulesCatalog.FileName),
                    "{\"" + LowerAreaHash + "\":{\"IgnoresWearers\":[" + Alpha + "," + Beta + "," + Gamma + "]},"
                    + "\"" + UpperAreaHash + "\":{\"IgnoresWearers\":[" + Gamma + "]},"
                    + "\"" + MedusaHash + "\":{\"IgnoresSexes\":[\"Female\"]},"
                    + "\"" + AggressiveHash + "\":{\"Features\":[\"Aggressive\"]}}");
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IGameData>(new StubGameData(HashItemCatalog.Parse("{}"), rootPath: _root,
                        xp: new()
                        {
                            [76] = new XpLevelEntry { Level = 76, XpKillRange = 16 },
                            [77] = new XpLevelEntry { Level = 77, XpKillRange = 16 },
                            [220] = new XpLevelEntry { Level = 220, XpKillRange = 25 }
                        }))
                    .AddSingleton(new GameplaySettings
                    {
                        SocialAggro = new GameplaySocialAggro
                        {
                            DefaultRadius = 20, MaxRadius = 30, ProximityRadiusPercent = 25, ThreatOnlyRadiusPercent = 60,
                            TauntRadiusPercent = 100
                        }
                    })
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
            }

            internal string Root => _root;

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            /// <summary>A hostile level 60 Foreman's monster of <paramref name="hash"/>, with its brain.</summary>
            internal NpcCharacter Npc(string hash, int instance, Vector3? position = null, bool aggressive = false)
            {
                Vector3 at = position ?? new Vector3(0, 0, 0);
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new StubItemBuilder())
                {
                    Playfield = _playfield,
                    Attackable = true,
                    Position = at,
                    SpawnHash = hash,
                    MobTemplate = new MobTemplate { Hash = hash }
                };
                if (aggressive)
                    npc.MobTemplate.Features.Add(NpcFeature.Aggressive);
                npc.Stats.Set(CharacterStat.Level, 60);
                npc.Stats.Set(CharacterStat.MaxHealth, 1000);
                npc.Stats.Set(CharacterStat.Health, 1000);
                npc.Stats.Set(CharacterStat.BreedHostility, 100);
                npc.Stats.Set(CharacterStat.Side, 3);
                npc.SetWeapon(WeaponSlot.MainHand, new CharacterWeapon());
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
                NpcBrain.Create(npc, at);
                return npc;
            }

            internal Player Player(int instance, int level = 60, Gender? sex = null)
            {
                Player player = TestWorld.CreatePlayer(instance);
                player.Playfield = _playfield;
                player.Position = new Vector3(4, 0, 0);
                player.Stats.Set(CharacterStat.Level, level);
                if (sex is { } own)
                    player.Stats.Set(CharacterStat.Sex, (int)own);
                player.Stats.Set(CharacterStat.MaxHealth, 1000);
                player.Stats.Set(CharacterStat.Health, 1000);
                _registry.Register(player);
                return player;
            }

            public void Dispose()
            {
                _services.Dispose();
                Directory.Delete(_root, true);
            }
        }
    }
}
