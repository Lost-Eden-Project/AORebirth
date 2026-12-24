namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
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
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

/// <summary>
/// Kill XP against the level difference, formula by Spinnerite:
/// XP = base(mob level) × (1 + 0.3 × (mob level − your level) ÷ grey range). The grey range below a player is mirrored
/// above them: a mob just before grey pays 70%, one a full grey range above pays 130%, and a higher one pays no more.
/// Each kill runs the real path: hash spawn, the player's hit, death, the kill's XP share.
/// </summary>
[TestClass]
public sealed class KillXpGreyRangeScaleTests
{
    const int MobLevel = 10;

    // Level 10 kill award 200 (fixture) plus the mob's own XP stat 500.
    const int FullAward = 700;

    [TestMethod]
    public void AMobAtYourLevelPaysTheFullAward()
        => Assert.AreEqual(FullAward, KillOnceAt(MobLevel));

    [TestMethod]
    public void AMobJustBeforeGreyPaysSeventyPercent()
    {
        // Grey range 5 below level 20: a level 15 player is 5 above the level 10 mob, the last level before grey.
        Assert.AreEqual(490, KillOnceAt(15));
        Assert.AreEqual(1, KillOnceAt(16), "One more level and the mob is grey: 1 XP.");
    }

    [TestMethod]
    public void TheBottomOfTheRangeIsSeventyPercentWhateverTheGreyRangeIs()
    {
        // Grey range 20 from level 20: a level 30 player is 20 above the mob, again the last level before grey. The old
        // flat 2.5% per level paid 50% here.
        Assert.AreEqual(490, KillOnceAt(30));
        Assert.AreEqual(1, KillOnceAt(31));
    }

    [TestMethod]
    public void BetweenTheEdgesTheBonusScalesWithTheGreyRange()
    {
        // 2 levels below, range 5: 1 - 0.3 × 2 / 5 = 0.88.
        Assert.AreEqual(616, KillOnceAt(12));
        // 3 levels above, range 5: 1 + 0.3 × 3 / 5 = 1.18.
        Assert.AreEqual(826, KillOnceAt(7));
    }

    [TestMethod]
    public void AMobAFullGreyRangeOrMoreAboveYouPaysNoMoreThanOneHundredThirtyPercent()
    {
        Assert.AreEqual(910, KillOnceAt(5), "A full grey range (5) above pays 130%.");
        // 9 levels above: the old flat 2.5% per level paid 122.5% and kept climbing; the range bonus stays at 130%.
        Assert.AreEqual(910, KillOnceAt(1));
    }

    [TestMethod]
    public void TheRepositoryGameplayConfigUsesThirtyPercentAndOutOfRangeValuesFail()
    {
        string source = File.ReadAllText(Path.Combine(RepoConfigDirectory(), "Gameplay.json"));
        string path = Path.Combine(Path.GetTempPath(), "aorebirth-kill-xp-range-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, source);
            Assert.AreEqual(30, GameplaySettings.Load(path).Xp.KillPercentAtGreyRange);

            File.WriteAllText(path, source.Replace("\"killPercentAtGreyRange\": 30", "\"killPercentAtGreyRange\": 101"));
            Assert.ThrowsExactly<InvalidDataException>(() => GameplaySettings.Load(path));
            File.WriteAllText(path, source.Replace("\"killPercentAtGreyRange\": 30", "\"killPercentAtGreyRange\": -1"));
            Assert.ThrowsExactly<InvalidDataException>(() => GameplaySettings.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>The XP a solo player at <paramref name="playerLevel"/> gets for killing one level 10 mob.</summary>
    static int KillOnceAt(int playerLevel)
    {
        using var content = new Content();
        using var world = new World(content.Root, new GameplayXp { KillPercentAtGreyRange = 30 });
        NpcCharacter mob = world.Spawn(Content.MobHash);
        Player player = world.Player(1, playerLevel);
        int before = Xp(player);
        Assert.IsTrue(world.Kill(player, mob), "The player's hit must kill the mob.");
        return Xp(player) - before;
    }

    /// <summary>AORebirth/Config, two folders up from this source file (AORebirth/Server/ZoneEngine_New.Tests).</summary>
    static string RepoConfigDirectory([CallerFilePath] string sourceFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "..", "Config"));

    static int Xp(Player player) => player.Stats.GetOrZero(CharacterStat.XP);

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Field(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    sealed class Content : IDisposable
    {
        internal const int PlayfieldId = 668;
        internal const string MobHash = "RNGX";
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "aorebirth-kill-xp-range-test-" + Guid.NewGuid().ToString("N"));

        internal Content()
        {
            string spawns = Path.Combine(Root, "Playfields", PlayfieldId.ToString(), "Spawns.json");
            Directory.CreateDirectory(Path.GetDirectoryName(spawns)!);
            // A Clan (Side 1, NPCFamily 1) level 10 mob with 100 health and its own 500 XP stat.
            File.WriteAllText(Path.Combine(Root, "NpcTemplates.json"),
                "{\"" + MobHash + "\":{\"Templates\":[{\"Name\":\"Range fixture\",\"Level\":" + MobLevel + ",\"Stats\":{\"54\":"
                + MobLevel + ",\"33\":1,\"455\":1,\"52\":500,\"1\":100,\"27\":100}}]},"
                + "\"AAAA\":{\"Templates\":[{\"Name\":\"Diagnostic fixture\",\"Level\":1,\"Stats\":{\"54\":1}}]}}");
            File.WriteAllText(Path.Combine(Root, GameDataPaths.XpFileName), XpRows());
            File.WriteAllText(spawns, JsonSerializer.Serialize(new PlayfieldSpawnsData
            {
                SchemaVersion = 1,
                PlayfieldId = PlayfieldId,
                Spawns =
                [
                    new PlayfieldSpawnEntry
                    {
                        HashText = MobHash, Position = [5, 5, 6], Radius = 0, MinLevel = MobLevel, MaxLevel = MobLevel,
                        RespawnChance = 100, RespawnTime = 600
                    }
                ]
            }));
        }

        // Kill award 100 + 10 per level; grey range 5 below level 20 and 20 from it, so the 70% edge can be checked at two
        // different ranges.
        static string XpRows()
        {
            var json = new StringBuilder("{ \"NoKillXpFamilies\": [ { \"Family\": 0 } ]");
            for (int level = 1; level <= 40; level++)
                json.Append(", \"").Append(level).Append("\": { \"KillAward\": ").Append(100 + level * 10)
                    .Append(", \"NextLevelXp\": 1000000, \"XPKillRange\": ").Append(level < 20 ? 5 : 20).Append(" }");
            return json.Append(" }").ToString();
        }

        public void Dispose() => Directory.Delete(Root, true);
    }

    /// <summary>A playfield with only what hash spawning and a kill need, as <c>GuardNoKillXpTests</c> builds one.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly Items _items = new();

        internal World(string root, GameplayXp xp)
        {
            const int id = Content.PlayfieldId;
            var settings = new GameplaySettings
            {
                StuckLocation = new GameplayLocation { Playfield = 566, X = 1, Y = 2, Z = 3 }, Xp = xp
            };
            Field(Playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = id });
            Field(Playfield, "<ResourceId>k__BackingField", id);
            Field(Playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
            Field(Playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Field(Playfield, "_lifecycleSync", new Lock());
            Data = new GameDataStore(new Logger(), null, root);
            Locality = new PlayfieldLocality(id, Data.GetPlayfieldMetaData(id));
            var catalog = new Catalog();
            var minter = new HashItemMinter(Data, catalog, _items);
            var moves = new InventoryMoveService(new Logger(), Blank<InventoryFlushService>(), Blank<InventoryActionService>());
            var activation = new NpcContentActivationService(Playfield, Registry, Locality, _items, catalog, Data);
            _services = new ServiceCollection()
                .AddSingleton(Registry).AddSingleton(Locality).AddSingleton<IGameData>(Data)
                .AddSingleton(NullProxy<IInventoryRepository>.Create())
                .AddSingleton<IItemBuilder>(_items).AddSingleton<IItemTemplateCatalog>(catalog).AddSingleton(new WorldSimulationAccess())
                .AddSingleton(moves).AddSingleton(activation).AddSingleton(settings)
                .AddSingleton(new NoKillXpFamilyCatalog(root, [0]))
                .BuildServiceProvider();
            Field(Playfield, "_serviceProvider", _services);
            var spawns = new SpawnService(_services, Registry, new Logger(), Playfield, Blank<PlayfieldManager>(),
                Data, _items, minter, Blank<InventoryFlushService>(), Blank<TradeService>(), Blank<CharacterSnapshotService>());
            System = new HashSpawnSystem(Playfield, spawns, Data, new Logger(), settings);
            System.Initialize(Locality);
        }

        internal Playfield Playfield { get; } = Blank<Playfield>();
        internal DynelRegistry Registry { get; } = new();
        internal PlayfieldLocality Locality { get; }
        internal HashSpawnSystem System { get; }
        internal GameDataStore Data { get; }

        /// <summary>Wakes the hash's spawn point the way a player nearing it does and returns the NPC it spawned.</summary>
        internal NpcCharacter Spawn(string hash)
        {
            var points = (List<HashSpawnPoint>)typeof(HashSpawnSystem)
                .GetField("_allPoints", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(System)!;
            HashSpawnPoint point = points.Single(p => p.HashText == hash);
            for (int i = 0; i < points.Count && point.MemberCount == 0; i++)
                typeof(HashSpawnSystem).GetMethod("OnCellTick", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(System, [point.CellId]);
            return point.MembersSnapshot().OfType<NpcCharacter>().Single();
        }

        /// <summary>A Neutral player on this playfield, next to the spawn, at <paramref name="level"/>.</summary>
        internal Player Player(int instance, int level)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new Logger(), _items)
            {
                FirstName = "Killer" + instance, Playfield = Playfield, Position = new(5, 5, 7)
            };
            player.Stats.Set(CharacterStat.Side, 0, StatDetail.Base);
            player.Stats.Set(CharacterStat.Level, level, StatDetail.Base);
            player.Stats.Set(CharacterStat.MaxHealth, 1000, StatDetail.Base);
            player.Stats.Set(CharacterStat.Health, 1000, StatDetail.Base);
            Registry.Register(player);
            return player;
        }

        /// <summary>The player's one hit for all of the NPC's health: the kill credit and death the engine records.</summary>
        internal bool Kill(Player player, NpcCharacter npc)
            => npc.ApplyDamage(player, npc.Stats.GetOrZero(CharacterStat.Health), HitType.Normal);

        public void Dispose() => _services.Dispose();
    }

    /// <summary>Answers every call with the default value: for services the spawn path resolves but this NPC never uses.</summary>
    class NullProxy<T> : DispatchProxy where T : class
    {
        internal static T Create() => DispatchProxy.Create<T, NullProxy<T>>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Type? returnType = targetMethod?.ReturnType;
            return returnType == null || returnType == typeof(void) || !returnType.IsValueType ? null : Activator.CreateInstance(returnType);
        }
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

    sealed class Catalog : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = null!;
            return false;
        }

        public ItemTemplate Require(int aoid) => throw new KeyNotFoundException(aoid.ToString());
    }

    sealed class Items : IItemBuilder
    {
        int _next = 700000;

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
