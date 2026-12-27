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
    /// 1000037: "Dreaded and hated by" at the bottom to "Like Family to" at the top), moved by kills as retail's sided-mob
    /// info packets (0x70) and recorded solo kills show it (team request 198): a monster carries a negative value on each
    /// faction it belongs to and the same amount, positive, on each opposing faction; a kill raises every positive one
    /// toward that value and lowers every negative one. From "Disliked by" (-1001) down a faction's monsters attack on
    /// sight unless gray.
    /// </summary>
    [TestClass]
    public sealed class FactionStandingTests
    {
        const CharacterStat Gos = CharacterStat.GOS;
        const CharacterStat Followers = CharacterStat.OTFollowers;
        const CharacterStat Operators = CharacterStat.OTOperator;
        const CharacterStat Unredeemed = CharacterStat.OTUnredeemed;
        const CharacterStat Devoted = CharacterStat.ClanDevoted;
        const CharacterStat Conservers = CharacterStat.ClanConserver;
        const CharacterStat Redeemed = CharacterStat.ClanRedeemed;

        /// <summary>Retail's recorded solo kills: (monster's value, standing before, gain) for a standing the kill raises.</summary>
        static readonly (int Value, int Before, int Gain)[] RecordedGains =
        [
            (352, 316, 3), (352, 319, 3), (352, 322, 3),
            (352, 325, 2), (352, 327, 2), (352, 329, 2), (352, 331, 2),
            (352, 333, 1), (352, 334, 1), (352, 335, 1),
            (352, 326, 2), (352, 328, 2), (352, 330, 2), (352, 332, 2),
            (352, 334, 1), (352, 335, 1), (352, 336, 1), (352, 337, 1), (352, 338, 1), (352, 339, 1),
            (27_600, 336, 50), (27_600, 5, 5),
            (3_150, 386, 57), (3_150, 443, 66), (3_500, 509, 76),
        ];

        /// <summary>Retail's recorded solo kills: (standing before, loss) for a faction the monster belongs to.</summary>
        static readonly (int Before, int Loss)[] RecordedLosses =
        [
            (-290, 14), (-5, 5), (-304, 15), (-319, 15), (-334, 16),
        ];

        [TestMethod]
        public void EveryRecordedRetailKillMovesTheStandingByTheRecordedAmount()
        {
            GameplayFactions rules = World.Shipped().Factions;
            foreach ((int value, int before, int gain) in RecordedGains)
                Assert.AreEqual(gain, KillFaction.Gain(rules, value, before), $"gain toward {value} from {before}");
            foreach ((int before, int loss) in RecordedLosses)
                Assert.AreEqual(loss, KillFaction.Loss(rules, before), $"loss from {before}");
        }

        [TestMethod]
        public void ADeepDislikeIsWorkedOffByKillsOfTheOtherSide()
        {
            using var world = new World();
            // Bug 1275: every kill gave 5 points below 0, so -30,000 took 6,000 kills to work off.
            NpcCharacter monster = world.Npc(1001, (Unredeemed, 44_550), (Redeemed, -44_550));
            Player player = world.Player(16, standing: -30_000);

            Kill(world, monster, player);
            Assert.AreEqual(-25_500, player.Stats.GetOrZero(Unredeemed, StatDetail.Base), "a kill did not give 15% of the dislike");

            int kills = 1;
            int before = player.Stats.GetOrZero(Unredeemed, StatDetail.Base);
            while (before < 0 && kills < 100)
            {
                Kill(world, monster, player);
                kills++;
                int after = player.Stats.GetOrZero(Unredeemed, StatDetail.Base);
                Assert.IsTrue(after > before, $"kill {kills} raised nothing from {before}");
                Assert.IsTrue(after < world.Factions.MinGain, $"kill {kills} jumped from {before} to {after}");
                before = after;
            }
            Assert.IsTrue(before >= 0, $"still at {before} after {kills} kills");
        }

        [TestMethod]
        public void AGainFromADislikeIsStillHeldToATenthOfTheDistance()
        {
            GameplayFactions rules = World.Shipped().Factions;
            Assert.AreEqual((352 + 30_000) / 10, KillFaction.Gain(rules, 352, -30_000), "a weak monster gave more than a tenth of the distance");
            Assert.AreEqual(5, KillFaction.Gain(rules, 44_550, -39), "a small dislike gave other than the smallest gain");
            Assert.AreEqual(5, KillFaction.Gain(rules, 44_550, 0));
        }

        [TestMethod]
        public void RepeatedKillsOfHaiTempterusClimbAsRecordedAndStopNineShortOfItsValue()
        {
            using var world = new World();
            // Hai-Tempterus L8: belongs to Devoted and Conservers, its kill raises Followers and Operators to 352.
            NpcCharacter monster = world.Npc(1001, (Followers, 352), (Operators, 352), (Devoted, -352), (Conservers, -352));
            Player player = world.Player(11);
            player.Stats.Set(Followers, 316, StatDetail.Base);
            int[] recorded = [316, 319, 322, 325, 327, 329, 331, 333, 334, 335, 336];

            for (int i = 1; i < recorded.Length; i++)
            {
                Kill(world, monster, player);
                Assert.AreEqual(recorded[i], player.Stats.GetOrZero(Followers, StatDetail.Base), $"kill {i}");
            }
            for (int i = 0; i < 20; i++)
                Kill(world, monster, player);

            Assert.AreEqual(352 - 9, player.Stats.GetOrZero(Followers, StatDetail.Base), "repeated kills did not stop at value - 9");
        }

        [TestMethod]
        public void ATwoFactionKillRaisesBothOpposingStandingsAndLowersBothOwnAndTellsTheClient()
        {
            using var world = new World();
            // The recorded L252 kill: belongs to Devoted and The Redeemed, raises Followers 27,600 and The Unredeemed.
            NpcCharacter monster = world.Npc(1001, (Followers, 27_600), (Unredeemed, 18_000), (Devoted, -27_600), (Redeemed, -18_000));
            Player player = world.Player(12);
            var session = new ShadowKnowledgeTests.Session();
            player.EnterOnline(session);
            player.Stats.Set(Followers, 336, StatDetail.Base);
            player.Stats.Set(Unredeemed, 5, StatDetail.Base);
            player.Stats.Set(Devoted, -290, StatDetail.Base);
            player.Stats.Set(Redeemed, -5, StatDetail.Base);

            Kill(world, monster, player);

            Assert.AreEqual(386, player.Stats.GetOrZero(Followers, StatDetail.Base));
            Assert.AreEqual(10, player.Stats.GetOrZero(Unredeemed, StatDetail.Base));
            Assert.AreEqual(-304, player.Stats.GetOrZero(Devoted, StatDetail.Base));
            Assert.AreEqual(-10, player.Stats.GetOrZero(Redeemed, StatDetail.Base));
            Assert.AreEqual(0, player.Stats.GetOrZero(Operators, StatDetail.Base), "a faction the monster does not carry moved");
            var sent = session.Sent.OfType<StatMessage>().SelectMany(m => m.Stats)
                .Select(s => ((int)s.Value1, unchecked((int)s.Value2))).ToList();
            foreach ((CharacterStat stat, int value) in new[] { (Followers, 386), (Unredeemed, 10), (Devoted, -304), (Redeemed, -10) })
                Assert.IsTrue(sent.Contains(((int)stat, value)), $"the client was not sent {stat} {value}");
        }

        [TestMethod]
        public void AnUnsetStandingFallsBelowZeroOnTheFirstKill()
        {
            using var world = new World();
            NpcCharacter monster = world.Npc(1001, (Redeemed, 2_000), (Unredeemed, -2_000));
            Player player = world.Player(13);
            Assert.IsTrue(StatCollection.IsUnset(player.Stats.Get(Unredeemed, StatDetail.Base))
                || player.Stats.GetOrZero(Unredeemed, StatDetail.Base) == 0, "the player must start with no Unredeemed standing");

            Kill(world, monster, player);

            Assert.AreEqual(5, player.Stats.GetOrZero(Redeemed, StatDetail.Base));
            Assert.AreEqual(-5, player.Stats.GetOrZero(Unredeemed, StatDetail.Base));
        }

        [TestMethod]
        public void KillsStopAtTheBottomOfTheClientsScale()
        {
            using var world = new World();
            NpcCharacter monster = world.Npc(1001, (Redeemed, 50_000), (Unredeemed, -50_000));
            Player player = world.Player(14, standing: -49_990);

            for (int i = 0; i < 5; i++)
                Kill(world, monster, player);

            Assert.AreEqual(world.Factions.MinStanding, player.Stats.GetOrZero(Unredeemed, StatDetail.Base));
            Assert.AreEqual(-50_000, world.Factions.MinStanding, "Gameplay.json factions.minStanding is not the client's bottom");
        }

        [TestMethod]
        public void AGuardianOfShadowKillOnlyRaisesGuardianOfShadow()
        {
            using var world = new World();
            NpcCharacter monster = world.Npc(1001, (Gos, 5_000));
            Player player = world.Player(15, standing: -2_000);

            Kill(world, monster, player);

            Assert.AreEqual(5, player.Stats.GetOrZero(Gos, StatDetail.Base));
            Assert.AreEqual(-2_000, player.Stats.GetOrZero(Unredeemed, StatDetail.Base), "a Guardian of Shadow kill lowered a standing");
            monster.Brain!.ScanProximity();
            Assert.IsFalse(monster.Brain.Hate.Contains(player.Identity), "a monster of no faction attacked for faction");
        }

        [TestMethod]
        public void AFactionMonsterAttacksOnSightFromDislikedByDown()
        {
            using var world = new World();
            NpcCharacter monster = world.Npc(1001, (Redeemed, 2_000), (Unredeemed, -2_000));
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
            NpcCharacter monster = world.Npc(1001, (Redeemed, 2_000), (Unredeemed, -2_000));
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
            // Belongs to The Redeemed: its kill raises The Unredeemed, so an Unredeemed dislike is nothing to it.
            NpcCharacter redeemed = world.Npc(1001, (Unredeemed, 2_000), (Redeemed, -2_000));
            NpcCharacter unsided = world.Npc(1002);
            Player player = world.Player(41, standing: -20_000);

            redeemed.Brain!.ScanProximity();
            unsided.Brain!.ScanProximity();

            Assert.IsFalse(redeemed.Brain.Hate.Contains(player.Identity), "a Redeemed monster attacked for Unredeemed dislike");
            Assert.IsFalse(unsided.Brain.Hate.Contains(player.Identity), "a non-hostile monster of no faction attacked");
        }

        [TestMethod]
        public void ASidedMonstersInfoIsRetailsSidedMobPacket()
        {
            using var world = new World();
            NpcCharacter sided = world.Npc(1001, (Followers, 3_150), (Devoted, -3_150));
            NpcCharacter unsided = world.Npc(1002);
            Player player = world.Player(51);

            InfoPacket info = sided.BuildInfoPacketFor(player).Info;

            Assert.AreEqual(0x70, info.Flags, "a sided monster's info is not the 0x70 packet");
            Assert.AreEqual(1, info.Unknown1);
            Assert.AreEqual(1, info.ProfessionLevel, "retail sends level 1 in the sided-mob packet");
            Assert.AreEqual(1, info.TitleLevel);
            Assert.AreEqual(1000, info.MaxHealth);
            int[] expected = new int[12];
            expected[Followers - CharacterStat.ClanSentinels] = 3_150;
            expected[Devoted - CharacterStat.ClanSentinels] = -3_150;
            CollectionAssert.AreEqual(expected, info.Factions);
            var writer = new LostEden.Protocol.PacketWriter();
            info.Write(writer);
            Assert.AreEqual(1 + 91, writer.Length, "the sided-mob packet is not retail's 91 bytes after its type byte");
            byte[] bytes = writer.ToArray();
            Assert.AreEqual(3_150, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(1 + 51 + 4)),
                "Followers is not at retail's offset +55");

            InfoPacket plain = unsided.BuildInfoPacketFor(player).Info;
            Assert.AreEqual((byte)InfoPacketType.Monster, plain.Flags, "an unsided monster's info carries factions");
            Assert.AreEqual(60, plain.ProfessionLevel);
        }

        /// <summary>The kill's faction award, as Character.AwardFaction applies it for each credited player.</summary>
        static void Kill(World world, NpcCharacter monster, Player player)
        {
            Assert.IsTrue(KillFaction.IsSided(world.Factions, monster));
            KillFaction.Apply(player, world.Factions, monster);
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
                GameplaySettings shipped = Shipped();
                Factions = shipped.Factions;
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IGameData>(new StubGameData(HashItemCatalog.Parse("{}"), rootPath: _root,
                        xp: new() { [220] = new XpLevelEntry { Level = 220, XpKillRange = 25 } }))
                    .AddSingleton(shipped)
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
            }

            internal static GameplaySettings Shipped()
                => GameplaySettings.Load(Path.Combine(FindRepositoryRoot(), "AORebirth", "Config", "Gameplay.json"));

            /// <summary>The shipped Gameplay.json factions section.</summary>
            internal GameplayFactions Factions { get; }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            /// <summary>
            /// A level 60, non-hostile (BreedHostility 0), Neutral-side monster carrying <paramref name="factions"/> with
            /// retail's signs: only its faction can make it start a fight.
            /// </summary>
            internal NpcCharacter Npc(int instance, params (CharacterStat Stat, int Value)[] factions)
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
                foreach ((CharacterStat stat, int value) in factions)
                    npc.Stats.Set(stat, value);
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
