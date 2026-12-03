namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Factions;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Shadowlands faction standings on the client's -50,000 to 50,000 scale (Gamecode.dll's faction titles, RDB type
    /// 1000037: "Dreaded and hated by" at the bottom to "Like Family to" at the top). Killing a faction's monsters takes the
    /// standing with that faction below 0, and from "Disliked by" (-1001) down its monsters attack on sight unless gray.
    /// </summary>
    [TestClass]
    public sealed class FactionStandingTests
    {
        const CharacterStat Unredeemed = CharacterStat.OTUnredeemed;
        const CharacterStat Redeemed = CharacterStat.ClanRedeemed;

        [TestMethod]
        public void KillingAnUnredeemedMonsterTakesAnUnsetUnredeemedStandingBelowZero()
        {
            using var world = new World();
            NpcCharacter monster = world.Npc(1001, Unredeemed, 2_000);
            Player clan = world.Player(11);
            var session = new ShadowKnowledgeTests.Session();
            clan.EnterOnline(session);
            Assert.IsTrue(StatCollection.IsUnset(clan.Stats.Get(Unredeemed, StatDetail.Base))
                || clan.Stats.GetOrZero(Unredeemed, StatDetail.Base) == 0, "the player must start with no Unredeemed standing");

            Kill(world, monster, clan);

            int gain = clan.Stats.GetOrZero(Redeemed, StatDetail.Base);
            Assert.IsTrue(gain > 0, "the kill raised no Redeemed standing");
            Assert.AreEqual(-gain, clan.Stats.GetOrZero(Unredeemed, StatDetail.Base),
                "the Unredeemed standing stayed at 0 instead of losing what the kill gave Redeemed");
            Assert.IsTrue(session.Sent.OfType<StatMessage>().SelectMany(m => m.Stats)
                    .Any(s => (int)s.Value1 == (int)Unredeemed && unchecked((int)s.Value2) == -gain),
                "the client was not sent the negative Unredeemed standing");
        }

        [TestMethod]
        public void KillsStopAtTheBottomOfTheClientsScale()
        {
            using var world = new World();
            NpcCharacter monster = world.Npc(1001, Unredeemed, 50_000);
            Player clan = world.Player(12);
            clan.Stats.Set(Unredeemed, -49_990, StatDetail.Base);

            for (int i = 0; i < 5; i++)
                Kill(world, monster, clan);

            Assert.AreEqual(world.Factions.MinStanding, clan.Stats.GetOrZero(Unredeemed, StatDetail.Base));
            Assert.AreEqual(-50_000, world.Factions.MinStanding, "Gameplay.json factions.minStanding is not the client's bottom");
        }

        [TestMethod]
        public void AFactionMonsterAttacksOnSightFromDislikedByDown()
        {
            using var world = new World();
            NpcCharacter monster = world.Npc(1001, Unredeemed, 2_000);
            Player none = world.Player(21);
            Player indifferent = world.Player(22, standing: -1_000);
            Player disliked = world.Player(23, standing: -1_001);
            Player hated = world.Player(24, standing: -30_000);

            monster.Brain!.ScanProximity();

            Assert.IsFalse(monster.Brain.Hate.Contains(none.Identity), "a player of no standing was attacked");
            Assert.IsFalse(monster.Brain.Hate.Contains(indifferent.Identity), "an Indifferent player was attacked");
            Assert.IsTrue(monster.Brain.Hate.Contains(disliked.Identity), "a Disliked player was let pass");
            Assert.IsTrue(monster.Brain.Hate.Contains(hated.Identity), "a Hated player was let pass");
        }

        [TestMethod]
        public void AGrayFactionMonsterLeavesADislikedPlayerAlone()
        {
            using var world = new World();
            NpcCharacter monster = world.Npc(1001, Unredeemed, 2_000);
            Player high = world.Player(31, standing: -40_000, level: 220);
            Assert.IsTrue(ZoneEngine_New.Core.Teams.TeamLevelEligibility.Current.IsTooLowForMember(220, 60),
                "a level 60 monster is not gray to a level 220 player, so this test proves nothing");

            monster.Brain!.ScanProximity();

            Assert.IsFalse(monster.Brain.Hate.Contains(high.Identity), "a gray faction monster started a fight");
        }

        [TestMethod]
        public void AMonsterOfTheOtherFactionIgnoresThatDislike()
        {
            using var world = new World();
            NpcCharacter redeemed = world.Npc(1001, Redeemed, 2_000);
            NpcCharacter unsided = world.Npc(1002, 0, 0);
            Player player = world.Player(41, standing: -20_000);

            redeemed.Brain!.ScanProximity();
            unsided.Brain!.ScanProximity();

            Assert.IsFalse(redeemed.Brain.Hate.Contains(player.Identity), "a Redeemed monster attacked for Unredeemed dislike");
            Assert.IsFalse(unsided.Brain.Hate.Contains(player.Identity), "a non-hostile monster of no faction attacked");
        }

        /// <summary>The kill's faction award, as Character.AwardFaction applies it for each credited player.</summary>
        static void Kill(World world, NpcCharacter monster, Player player)
        {
            Assert.IsTrue(KillFaction.TryGetRule(world.Factions, monster, out GameplayFactionKillRule rule, out int value));
            KillFaction.Apply(player, world.Factions, rule, value);
        }

        sealed class World : IDisposable
        {
            const int PlayfieldId = 4001;

            readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-faction-test-" + Guid.NewGuid().ToString("N"));
            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            internal World()
            {
                Directory.CreateDirectory(_root);
                GameplaySettings shipped = GameplaySettings.Load(Path.Combine(FindRepositoryRoot(), "AORebirth", "Config", "Gameplay.json"));
                Factions = shipped.Factions;
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IGameData>(new StubGameData(HashItemCatalog.Parse("{}"), rootPath: _root))
                    .AddSingleton(shipped)
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
            }

            /// <summary>The shipped Gameplay.json factions section.</summary>
            internal GameplayFactions Factions { get; }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            /// <summary>
            /// A level 60, non-hostile (BreedHostility 0), Neutral-side monster carrying <paramref name="faction"/> at
            /// <paramref name="value"/> (none when 0): only its faction can make it start a fight.
            /// </summary>
            internal NpcCharacter Npc(int instance, CharacterStat faction, int value)
            {
                var at = new Vector3(0, 0, 0);
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new StubItemBuilder())
                {
                    Playfield = _playfield,
                    Attackable = true,
                    Position = at,
                    SpawnHash = "FACT",
                    MobTemplate = new MobTemplate { Hash = "FACT" }
                };
                npc.Stats.Set(CharacterStat.Level, 60);
                npc.Stats.Set(CharacterStat.MaxHealth, 1000);
                npc.Stats.Set(CharacterStat.Health, 1000);
                npc.Stats.Set(CharacterStat.BreedHostility, 0);
                npc.Stats.Set(CharacterStat.Side, 0);
                if (value > 0)
                    npc.Stats.Set(faction, value);
                npc.SetWeapon(WeaponSlot.MainHand, new CharacterWeapon());
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
                NpcBrain.Create(npc, at);
                return npc;
            }

            /// <summary>A Clan player beside the monsters, with <paramref name="standing"/> Unredeemed faction (unset when null).</summary>
            internal Player Player(int instance, int? standing = null, int level = 60)
            {
                Player player = TestWorld.CreatePlayer(instance);
                player.Playfield = _playfield;
                player.Position = new Vector3(4, 0, 0);
                player.Stats.Set(CharacterStat.Level, level);
                player.Stats.Set(CharacterStat.MaxHealth, 1000);
                player.Stats.Set(CharacterStat.Health, 1000);
                player.Stats.Set(CharacterStat.Side, 1);
                if (standing.HasValue)
                    player.Stats.Set(Unredeemed, standing.Value, StatDetail.Base);
                _registry.Register(player);
                _locality.RegisterDynel(player);
                return player;
            }

            public void Dispose()
            {
                _services.Dispose();
                Directory.Delete(_root, true);
            }

            static string FindRepositoryRoot()
            {
                for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
                {
                    if (File.Exists(Path.Combine(directory.FullName, "AORebirth", "Config", "Gameplay.json")))
                        return directory.FullName;
                }

                string fixedRoot = Path.Combine(Path.GetPathRoot(Environment.CurrentDirectory) ?? "C:\\", "Dev", "AORebirth");
                if (File.Exists(Path.Combine(fixedRoot, "AORebirth", "Config", "Gameplay.json")))
                    return fixedRoot;
                Assert.Inconclusive("The repository's AORebirth/Config/Gameplay.json was not found.");
                return string.Empty;
            }
        }
    }
}
