namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Core.GameData;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Ai;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Bugs #1110, #1187 and #1188: the Dust Brigade Commandos and Snipers were Neutral in the runtime GameData, and a
    /// Neutral NPC never starts a fight, so players walked through their camps unharmed. Bug #975 is the same for the Hiisi
    /// of Penumbra Hollows.
    /// </summary>
    [TestClass]
    public sealed class DustBrigadeAggroTests
    {
        [TestMethod]
        [DataRow("DTBE", 190)]
        [DataRow("DTBE", 240)]
        [DataRow("DUBD", 230)]
        [DataRow("HIWA", 165)]
        [DataRow("HIMD", 165)]
        [DataRow("HIRA", 165)]
        [DataRow("HSSU", 165)]
        [DataRow("HSCA", 165)]
        [DataRow("HIAI", 195)]
        [DataRow("MNUX", 175)]
        [DataRow("OAIS", 175)]
        [DataRow("NYRC", 175)]
        [DataRow("WAOK", 175)]
        [DataRow("PAJA", 175)]
        [DataRow("CXQU", 175)]
        [DataRow("LMAT", 175)]
        [DataRow("NMMY", 175)]
        [DataRow("OWST", 182)]
        [DataRow("YKSZ", 182)]
        public void TheyAttackAPlayerOfTheirLevelOnSight(string hash, int level)
        {
            string root = GameDataPaths.ResolveRuntimeRoot();
            var data = new GameDataStore(new SilentLogger(), null, root);
            if (!data.TryResolveMobTemplate(hash, level, out MobTemplate template))
                Assert.Inconclusive(hash + " is not in the GameData at " + root);

            Assert.IsTrue(Attacks(template.Stats, level), hash + " let the player walk past");
        }

        /// <summary>The rule itself stays: a Neutral townsperson, however aggressive its record, starts nothing.</summary>
        [TestMethod]
        public void ANeutralNpcStillStartsNoFight()
            => Assert.IsFalse(Attacks(new Dictionary<int, int>
            {
                [(int)CharacterStat.BreedHostility] = 100, [(int)CharacterStat.Side] = 0
            }, 200));

        static bool Attacks(IEnumerable<KeyValuePair<int, int>> stats, int level)
        {
            var registry = new DynelRegistry();
            var locality = new PlayfieldLocality(620, null);
            using ServiceProvider services = new ServiceCollection().AddSingleton(registry).AddSingleton(locality)
                .AddSingleton(new WorldSimulationAccess()).AddSingleton(new GameplaySettings())
                .AddSingleton<IGameData>(new StubGameData(HashItemCatalog.Parse("{}")))
                .BuildServiceProvider();
            Playfield playfield = BarePlayfield.Create(620, services);
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 1001 }, new StubItemBuilder())
            {
                Playfield = playfield, Attackable = true, Position = new Vector3(0, 0, 0), MobTemplate = new MobTemplate()
            };
            foreach ((int stat, int value) in stats)
                npc.Stats.Set((CharacterStat)stat, value);
            npc.Stats.Set(CharacterStat.Level, level);
            npc.Stats.Set(CharacterStat.MaxHealth, 1000);
            npc.Stats.Set(CharacterStat.Health, 1000);
            registry.Register(npc);
            locality.RegisterDynel(npc);
            NpcBrain brain = NpcBrain.Create(npc, npc.Position);
            Player player = TestWorld.CreatePlayer(11);
            player.Playfield = playfield;
            player.Position = new Vector3(4, 0, 0);
            player.Stats.Set(CharacterStat.Level, level);
            player.Stats.Set(CharacterStat.MaxHealth, 1000);
            player.Stats.Set(CharacterStat.Health, 1000);
            registry.Register(player);

            brain.TryProximityAggro(player);
            return brain.Hate.Contains(player.Identity);
        }

        sealed class SilentLogger : ZoneEngine_New.Core.Logging.IZoneLogger
        {
            public void Debug(string message) { }
            public void Info(string message) { }
            public void Warn(string message) { }
            public void Error(string message) { }
            public void Error(Exception exception, string message) { }
            public ZoneEngine_New.Core.Logging.IZoneLogger CreateForPlayfield(int playfieldId) => this;
        }
    }
}
