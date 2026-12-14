namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

/// <summary>
/// Gameplay.json xp.alienPlayfieldPercent (team request #141): an alien killed on a listed playfield, or in a team copy
/// of it, pays that percent of the solo alien XP before the damage share and the team split; the minimum applies after.
/// The kill runs the real path: the player's hit, the death, the kill rewards.
/// </summary>
[TestClass]
public sealed class AlienPlayfieldXpPercentTests
{
    const int Sector10 = 4374;
    const int Level = 10;
    /// <summary>SoloAlienXp(10, 10) = (1300 + 10) * (1 + 0) = 1310.</summary>
    const int SoloAxp = 1310;

    [TestMethod]
    public void AnAlienOnAListedPlayfieldPaysThePercentOfTheSoloAlienXp()
    {
        Assert.AreEqual(SoloAxp, Character.SoloAlienXp(Level, Level));
        using var content = new Content();
        using var world = new World(content.Root, Sector10, Sector10, new GameplayXp { AlienPlayfieldPercent = { [Sector10] = 120 } });
        Player player = world.Player(1);

        Assert.IsTrue(world.Kill(player, world.Alien(1001)));

        Assert.AreEqual(SoloAxp * 120 / 100, AlienXp(player), "120 percent of the solo alien XP, solo so no split.");
        Assert.AreEqual(1, player.Stats.GetOrZero(CharacterStat.InvadersKilled));
    }

    [TestMethod]
    public void ATeamCopyOfTheListedPlayfieldPaysItToo()
    {
        using var content = new Content();
        // A team instance: its own identity, Sector 10 as the resource it copies.
        using var world = new World(content.Root, 90001, Sector10, new GameplayXp { AlienPlayfieldPercent = { [Sector10] = 120 } });
        Player player = world.Player(1);

        Assert.IsTrue(world.Kill(player, world.Alien(1001)));

        Assert.AreEqual(SoloAxp * 120 / 100, AlienXp(player));
    }

    [TestMethod]
    public void AnUnlistedPlayfieldPaysTheFullSoloAlienXp()
    {
        using var content = new Content();
        using var world = new World(content.Root, 4373, 4373, new GameplayXp { AlienPlayfieldPercent = { [Sector10] = 120 } });
        Player player = world.Player(1);

        Assert.IsTrue(world.Kill(player, world.Alien(1001)));

        Assert.AreEqual(SoloAxp, AlienXp(player));
    }

    [TestMethod]
    public void TheMinimumStillAppliesAfterThePercent()
    {
        using var content = new Content();
        using var world = new World(content.Root, Sector10, Sector10, new GameplayXp { AlienPlayfieldPercent = { [Sector10] = 1 }, AlienMinimumXp = 150 });
        Player player = world.Player(1);

        Assert.IsTrue(world.Kill(player, world.Alien(1001)));

        Assert.AreEqual(150, AlienXp(player), "1 percent of 1310 is 13; the minimum lifts it to 150.");
    }

    [TestMethod]
    public void TheShippedGameplayJsonListsSector10At120AndValidationRejectsNonsense()
    {
        GameplaySettings shipped = GameplaySettings.Load(Path.Combine(RepoConfigDirectory(), "Gameplay.json"));
        Assert.AreEqual(120, shipped.Xp.AlienPercentFor(Sector10, Sector10));
        Assert.AreEqual(120, shipped.Xp.AlienPercentFor(90001, Sector10), "A team copy of Sector 10 reads Sector 10's entry.");
        Assert.AreEqual(100, shipped.Xp.AlienPercentFor(4373, 4373));

        AssertRejected("\"alienPlayfieldPercent\": { \"4374\": -5 }", "a negative percent");
        AssertRejected("\"alienPlayfieldPercent\": { \"0\": 120 }", "playfield id 0");
        AssertRejected("\"alienPlayfieldPercent\": { \"-4374\": 120 }", "a negative playfield id");
    }

    static void AssertRejected(string entry, string what)
    {
        string path = Path.Combine(Path.GetTempPath(), "aorebirth-alien-pf-xp-" + Guid.NewGuid().ToString("N") + ".json");
        string source = File.ReadAllText(Path.Combine(RepoConfigDirectory(), "Gameplay.json"));
        const string shipped = "\"alienPlayfieldPercent\": { \"4374\": 120 }";
        Assert.IsTrue(source.Contains(shipped, StringComparison.Ordinal), "Gameplay.json lists Sector 10 at 120.");
        File.WriteAllText(path, source.Replace(shipped, entry));
        try
        {
            Assert.ThrowsExactly<InvalidDataException>(() => GameplaySettings.Load(path), what + " must fail validation");
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>AORebirth/Config, two folders up from this source file (AORebirth/Server/ZoneEngine_New.Tests).</summary>
    static string RepoConfigDirectory([CallerFilePath] string sourceFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "..", "Config"));

    static int AlienXp(Player player) => player.Stats.GetOrZero(CharacterStat.AlienXP);

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Field(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    /// <summary>A GameData root with the XP tables a kill reads: Xp.json rows and an AlienXp.json too tall to level through.</summary>
    sealed class Content : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "aorebirth-alien-pf-xp-test-" + Guid.NewGuid().ToString("N"));

        internal Content()
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, "NpcTemplates.json"),
                "{\"AAAA\":{\"Templates\":[{\"Name\":\"Diagnostic fixture\",\"Level\":1,\"Stats\":{\"54\":1}}]}}");
            File.WriteAllText(Path.Combine(Root, MonsterCombatRulesCatalog.FileName), "{}");
            var xp = new StringBuilder("{ \"NoKillXpFamilies\": [ { \"Family\": 0 } ]");
            for (int level = 1; level <= 40; level++)
                xp.Append(", \"").Append(level).Append("\": { \"KillAward\": ").Append(100 + level * 10)
                    .Append(", \"NextLevelXp\": 1000000, \"XPKillRange\": 5 }");
            File.WriteAllText(Path.Combine(Root, GameDataPaths.XpFileName), xp.Append(" }").ToString());
            File.WriteAllText(Path.Combine(Root, GameDataPaths.AlienXpFileName),
                "{ \"1\": { \"NextLevelXp\": 1000000, \"MinLevel\": 1 }, \"2\": { \"NextLevelXp\": 2000000, \"MinLevel\": 1 } }");
        }

        public void Dispose() => Directory.Delete(Root, true);
    }

    /// <summary>A playfield of <paramref name="playfieldId"/> copying <paramref name="resourceId"/>, with what a kill's rewards need.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly Playfield _playfield = Blank<Playfield>();
        readonly DynelRegistry _registry = new();

        internal World(string root, int playfieldId, int resourceId, GameplayXp xp)
        {
            var settings = new GameplaySettings
            {
                StuckLocation = new GameplayLocation { Playfield = 566, X = 1, Y = 2, Z = 3 }, Xp = xp
            };
            Field(_playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = playfieldId });
            Field(_playfield, "<ResourceId>k__BackingField", resourceId);
            Field(_playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
            Field(_playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Field(_playfield, "_lifecycleSync", new Lock());
            var data = new GameDataStore(new Logger(), null, root);
            // The death interrupts timed actions through the move service; these NPCs have none.
            var moves = new InventoryMoveService(new Logger(), Blank<InventoryFlushService>(), Blank<InventoryActionService>());
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(new PlayfieldLocality(playfieldId, null))
                .AddSingleton<IGameData>(data)
                .AddSingleton<IItemBuilder>(_items)
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton(moves)
                .AddSingleton(settings)
                .BuildServiceProvider();
            Field(_playfield, "_serviceProvider", _services);
        }

        /// <summary>A level 10 Omni alien (NPCFamily 220) with 100 health.</summary>
        internal NpcCharacter Alien(int instance)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, _items)
            {
                Playfield = _playfield, Attackable = true, Position = new(4, 5, 6), Name = "Kyr'Ozch Fixture"
            };
            npc.Stats.Set(CharacterStat.Level, Level, StatDetail.Base);
            npc.Stats.Set(CharacterStat.Side, 2, StatDetail.Base);
            npc.Stats.Set(CharacterStat.NPCFamily, 220, StatDetail.Base);
            npc.Stats.Set(CharacterStat.MaxHealth, 100, StatDetail.Base);
            npc.Stats.Set(CharacterStat.Health, 100, StatDetail.Base);
            _registry.Register(npc);
            return npc;
        }

        /// <summary>A Neutral level 10 player next to the alien, with no alien XP yet and no XP modifier.</summary>
        internal Player Player(int instance)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new Logger(), _items)
            {
                FirstName = "Killer" + instance, Playfield = _playfield, Position = new(4, 5, 7)
            };
            player.Stats.Set(CharacterStat.Side, 0, StatDetail.Base);
            player.Stats.Set(CharacterStat.Level, Level, StatDetail.Base);
            player.Stats.Set(CharacterStat.MaxHealth, 1000, StatDetail.Base);
            player.Stats.Set(CharacterStat.Health, 1000, StatDetail.Base);
            player.Stats.Set(CharacterStat.AlienLevel, 0, StatDetail.Base);
            player.Stats.Set(CharacterStat.AlienXP, 0, StatDetail.Base);
            player.Stats.Set(CharacterStat.XPModifier, 0, StatDetail.Base);
            _registry.Register(player);
            return player;
        }

        /// <summary>The player's one hit for all of the NPC's health: the kill credit and death the engine records.</summary>
        internal bool Kill(Player player, NpcCharacter npc)
            => npc.ApplyDamage(player, npc.Stats.GetOrZero(CharacterStat.Health), HitType.Normal);

        public void Dispose() => _services.Dispose();
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) { }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Items : IItemBuilder
    {
        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null)
            => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };
        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => throw new NotSupportedException();
        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };
        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
