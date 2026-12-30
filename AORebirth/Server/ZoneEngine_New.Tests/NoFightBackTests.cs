namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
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
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// MonsterCombatRules.json NoFightBack (the Punching Bag, PUBG): a player can attack it and it takes the damage, but
    /// it never fights back. Nobody goes on its hate list, so it never targets the player who hit it, calls its kind for
    /// help, answers another mob's call, aggroes on sight or falls for a taunt. Each test also runs the same act on an
    /// ordinary mob, which does fight, so the rig proves the act is one that starts a fight.
    /// </summary>
    [TestClass]
    public sealed class NoFightBackTests
    {
        [TestMethod]
        public void AHitPunchingBagTakesTheDamageAndNeverFightsBack()
        {
            using var world = new BagWorld();
            Player player = world.Player(10, new Vector3(2, 0, 0));
            NpcCharacter bag = world.Mob(1001, new Vector3(0, 0, 0), NpcFeature.NoFightBack);
            NpcCharacter mob = world.Mob(1002, new Vector3(0, 0, 40));

            bag.ApplyDamage(player, 100, HitType.Normal);
            mob.ApplyDamage(player, 100, HitType.Normal);

            Assert.AreEqual(900, bag.Stats.GetOrZero(CharacterStat.Health), "the bag took the hit");
            Assert.IsTrue(mob.Brain!.Hate.Contains(player.Identity), "an ordinary mob fights back");
            Assert.IsTrue(bag.Brain!.Hate.IsEmpty, "the bag put its attacker on its hate list");
            Assert.AreEqual(0, bag.FightingTarget.Instance, "the bag turned on its attacker");
        }

        [TestMethod]
        public void AHitPunchingBagCallsNoHelp()
        {
            using var world = new BagWorld();
            Player player = world.Player(10, new Vector3(20, 0, 0));
            NpcCharacter bag = world.Mob(1001, new Vector3(0, 0, 0), NpcFeature.NoFightBack);
            NpcCharacter mate = world.Mob(1002, new Vector3(-3, 0, 0));

            bag.ApplyDamage(player, 100, HitType.Normal);

            Assert.IsFalse(mate.Brain!.Hate.Contains(player.Identity), "hitting the bag brought a mob 3 m off");
        }

        [TestMethod]
        public void APunchingBagNeverAnswersACallForHelp()
        {
            using var world = new BagWorld();
            Player player = world.Player(10, new Vector3(20, 0, 0));
            NpcCharacter caller = world.Mob(1001, new Vector3(0, 0, 0));
            NpcCharacter bag = world.Mob(1002, new Vector3(-3, 0, 0), NpcFeature.NoFightBack);
            NpcCharacter mate = world.Mob(1003, new Vector3(3, 0, 0));

            caller.ApplyDamage(player, 100, HitType.Normal);

            Assert.IsTrue(mate.Brain!.Hate.Contains(player.Identity), "the caller's call reaches 3 m");
            Assert.IsTrue(bag.Brain!.Hate.IsEmpty, "the bag answered the call");
        }

        [TestMethod]
        public void APunchingBagNeverAggroesOnSightOrFallsForATaunt()
        {
            using var world = new BagWorld();
            Player player = world.Player(10, new Vector3(2, 0, 0));
            NpcCharacter bag = world.Mob(1001, new Vector3(0, 0, 0), NpcFeature.NoFightBack);
            NpcCharacter mob = world.Mob(1002, new Vector3(0, 0, 2));

            foreach (NpcCharacter npc in new[] { bag, mob })
            {
                npc.Brain!.TryProximityAggro(player);
                npc.Brain.ScanProximity();
                npc.Brain.AddThreatFrom(player, 25f, SocialCall.Taunt);
                npc.Brain.AddThreatFrom(player, NpcAiRules.ProximityHate);
            }

            Assert.IsTrue(mob.Brain!.Hate.Contains(player.Identity), "an ordinary mob aggroes");
            Assert.IsTrue(bag.Brain!.Hate.IsEmpty, "the bag aggroed, or a taunt or debuff put the player on its list");
        }

        [TestMethod]
        public void NoFightBackIsReadFromMonsterCombatRules()
        {
            string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NoFightBackTests_" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(root);
            try
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(root, "MonsterCombatRules.json"),
                    "{ \"PUBG\": { \"Features\": [ \"NoFightBack\" ] } }");

                Assert.IsTrue(MonsterCombatRulesCatalog.For(root).TryGet("PUBG", out MonsterCombatRules rules));
                CollectionAssert.Contains(rules.Features, NpcFeature.NoFightBack);
            }
            finally
            {
                System.IO.Directory.Delete(root, recursive: true);
            }
        }

        [TestMethod]
        public void TheConfiguredPunchingBagNeverFightsBack()
        {
            string? root = Environment.GetEnvironmentVariable("AO_REBIRTH_GAMEDATA_PATH");
            if (string.IsNullOrWhiteSpace(root) || !System.IO.File.Exists(System.IO.Path.Combine(root, "MonsterCombatRules.json")))
            {
                Assert.Inconclusive("AO_REBIRTH_GAMEDATA_PATH does not name a GameData root with MonsterCombatRules.json.");
                return;
            }

            Assert.IsTrue(MonsterCombatRulesCatalog.For(root).TryGet("PUBG", out MonsterCombatRules rules), "no PUBG rules");
            Assert.IsNotNull(rules.Features);
            CollectionAssert.Contains(rules.Features, NpcFeature.NoFightBack, "the Punching Bag fights back");
        }

        /// <summary>
        /// Bug #1316: Aune's towers cannot move and reach 2 m, so a tower shot from further off reset to full health within
        /// a think. The ordinary immobile mob beside it still resets, or it could be killed from safety.
        /// </summary>
        [TestMethod]
        [DataRow("SXAD")]
        [DataRow("SXAR")]
        public void AunesTowersKeepTheDamageDoneFromOutOfTheirReach(string hash)
        {
            string root = GameDataPaths.ResolveRuntimeRoot();
            if (!MonsterCombatRulesCatalog.For(root).TryGet(hash, out MonsterCombatRules rules))
            {
                Assert.Inconclusive("The GameData at " + root + " has no " + hash + " rules.");
                return;
            }

            using var world = new BagWorld();
            Player player = world.Player(10, new Vector3(17, 0, 0));
            NpcCharacter tower = world.Mob(1001, new Vector3(0, 0, 0), [.. rules.Features!, NpcFeature.NoMove]);
            NpcCharacter other = world.Mob(1002, new Vector3(0, 0, 3), NpcFeature.NoMove);
            tower.ApplyDamage(player, 400, HitType.Normal);
            other.ApplyDamage(player, 400, HitType.Normal);
            for (int i = 0; i < 6; i++)
            {
                tower.Brain!.Tick(1);
                other.Brain!.Tick(1);
            }

            Assert.AreEqual(1000, other.Stats.GetOrZero(CharacterStat.Health), "an ordinary immobile mob resets");
            Assert.AreEqual(600, tower.Stats.GetOrZero(CharacterStat.Health), hash + " healed itself");
        }

        sealed class BagWorld : IDisposable
        {
            const int PlayfieldId = 4583;

            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);

            public BagWorld()
            {
                Services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton(new GameplaySettings
                    {
                        SocialAggro = new GameplaySocialAggro
                        {
                            DefaultRadius = 20, MaxRadius = 30, ProximityRadiusPercent = 100, ThreatOnlyRadiusPercent = 100,
                            TauntRadiusPercent = 100
                        }
                    })
                    .BuildServiceProvider();
                Playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", Services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
            }

            ServiceProvider Services { get; }

            Playfield Playfield { get; }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Playfield, value);

            public Player Player(int id, Vector3 at)
            {
                var items = new Items();
                var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), items) { FirstName = "Boxer" + id };
                player.Inventory.Apply(new CharacterHydrationResult(), id, items);
                player.Playfield = Playfield;
                player.Position = at;
                player.Stats.Set(CharacterStat.Level, 60);
                player.Stats.Set(CharacterStat.MaxHealth, 1000);
                player.Stats.Set(CharacterStat.Health, 1000);
                _registry.Register(player);
                return player;
            }

            /// <summary>A hostile level 60 monster with its brain, of one kind and side so each answers the others' calls.</summary>
            public NpcCharacter Mob(int id, Vector3 at, params NpcFeature[] features)
            {
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Items())
                {
                    Playfield = Playfield,
                    Attackable = true,
                    Position = at,
                    MobTemplate = new MobTemplate { Features = [.. features] }
                };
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

            public void Dispose() => Services.Dispose();
        }

        sealed class Logger : IZoneLogger
        {
            public void Debug(string message) { }
            public void Info(string message) { }
            public void Warn(string message) { }
            public void Error(string message) => throw new AssertFailedException("ERROR " + message);
            public void Error(Exception exception, string message) => throw new AssertFailedException("ERROR " + message + " " + exception);
            public IZoneLogger CreateForPlayfield(int playfieldId) => this;
        }

        sealed class Items : IItemBuilder
        {
            int _next = 720000;

            public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
                Identity? identity = null, byte[]? statsBlob = null) => new()
                {
                    LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                    InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
                };

            public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            {
                Item item = Create(lowId, highId, quality, source, stackCount);
                item.AssignInstanceId(++_next);
                return item;
            }

            public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

            public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
        }
    }
}
