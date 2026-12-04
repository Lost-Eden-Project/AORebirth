namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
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
/// An ordinary playfield left empty unloads after <see cref="PlayfieldManager.EmptyPlayfieldLifetime"/>. Loading it again
/// must not bring back an NPC that was killed before its respawn time is up, nor re-roll a point that was holding its NPC:
/// otherwise leaving a playfield empty for ten minutes skips every longer respawn timer.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class IdleUnloadSpawnMemoryTests
{
    static readonly float[] BossAt = [4, 5, 6];
    static readonly float[] TrashAt = [8, 5, 9];
    static readonly float[] FarAt = [12, 5, 3];

    [TestMethod]
    public void AKilledLongRespawnNpcStaysDeadWhenItsPlayfieldUnloadsAndLoadsAgain()
    {
        using var content = new Content();
        content.WriteSpawns(Entry("BOSS", BossAt, respawnTime: 3600), Entry("TRSH", TrashAt));
        var zone = new Zone();
        DateTime timer;
        using (var first = new World(content.Root, zone))
        {
            first.SpawnAll();
            first.Npc("BOSS").DespawnAsDeath();
            timer = first.Point("BOSS").NextSpawnTime;
            first.IdleUnload();
        }

        using var second = new World(content.Root, zone);
        second.SpawnAll();

        HashSpawnPoint boss = second.Point("BOSS");
        Assert.AreEqual(HashSpawnState.Dead, boss.State);
        Assert.AreEqual(0, boss.MemberCount, "Unloading and loading the playfield must not bring the boss back early.");
        Assert.AreEqual(timer, boss.NextSpawnTime, "The boss keeps its respawn timer.");
        second.Npc("TRSH");
        Assert.AreEqual(1, second.LivingNpcs());
        Assert.AreEqual(0, zone.Memory.Count, "What the unload kept is taken once.");

        // Its time comes: it spawns as any respawn does.
        boss.NextSpawnTime = DateTime.UtcNow.AddSeconds(-1);
        second.SpawnAll();
        second.Npc("BOSS");
    }

    [TestMethod]
    public void RepeatedUnloadsNeverResetTheTimer()
    {
        using var content = new Content();
        content.WriteSpawns(Entry("BOSS", BossAt, respawnTime: 3600));
        var zone = new Zone();
        DateTime timer;
        using (var first = new World(content.Root, zone))
        {
            first.SpawnAll();
            first.Npc("BOSS").DespawnAsDeath();
            timer = first.Point("BOSS").NextSpawnTime;
            first.IdleUnload();
        }

        for (int i = 0; i < 3; i++)
        {
            using var again = new World(content.Root, zone);
            again.SpawnAll();
            Assert.AreEqual(0, again.LivingNpcs(), "Load " + i + " brought the boss back.");
            Assert.AreEqual(timer, again.Point("BOSS").NextSpawnTime);
            again.IdleUnload();
        }
    }

    [TestMethod]
    public void AKilledDistrictNpcStaysDeadWhereverTheLoadShufflesItsPoint()
    {
        using var content = new Content();
        content.WriteSpawns();
        content.WriteDistricts(District(0, "DIST", 1, respawnMinutes: 60, BossAt, TrashAt, FarAt));
        var zone = new Zone();
        using (var first = new World(content.Root, zone))
        {
            first.SpawnAll();
            first.Npc("DIST").DespawnAsDeath();
            first.IdleUnload();
        }

        // Each load puts the district's point on a random one of its three locations; a position key would miss it.
        for (int i = 0; i < 12; i++)
        {
            using var again = new World(content.Root, zone);
            again.SpawnAll();
            Assert.AreEqual(HashSpawnState.Dead, again.Point("DIST").State);
            Assert.AreEqual(0, again.LivingNpcs(), "Load " + i + " brought the district NPC back.");
            again.IdleUnload();
        }
    }

    [TestMethod]
    public void APointHoldingItsNpcSpawnsTheSameRollAfterTheUnload()
    {
        using var content = new Content();
        content.WriteSpawns(Entry("TRSH", TrashAt));
        var zone = new Zone();
        MobTemplate held;
        using (var first = new World(content.Root, zone))
        {
            first.SpawnAll();
            held = first.Npc("TRSH").MobTemplate!;
            first.SleepAll();
            Assert.IsTrue(first.Point("TRSH").HoldsRoll);
            first.IdleUnload();
        }

        using var second = new World(content.Root, zone);
        HashSpawnPoint point = second.Point("TRSH");
        Assert.IsTrue(point.HoldsRoll, "The load holds the roll the unload kept instead of rolling again.");
        second.SpawnAll();
        Assert.AreSame(held, second.Npc("TRSH").MobTemplate);
        Assert.IsFalse(point.HoldsRoll);
    }

    [TestMethod]
    public void AShorterRespawnTimeWhileUnloadedCapsTheKeptTimer()
    {
        using var content = new Content();
        content.WriteSpawns(Entry("BOSS", BossAt, respawnTime: 3600));
        var zone = new Zone();
        using (var first = new World(content.Root, zone))
        {
            first.SpawnAll();
            first.Npc("BOSS").DespawnAsDeath();
            first.IdleUnload();
        }

        content.WriteSpawns(Entry("BOSS", BossAt, respawnTime: 300));
        using var second = new World(content.Root, zone);
        second.SpawnAll();

        HashSpawnPoint boss = second.Point("BOSS");
        Assert.AreEqual(HashSpawnState.Dead, boss.State);
        Assert.IsTrue(boss.NextSpawnTime <= DateTime.UtcNow.AddSeconds(300), boss.NextSpawnTime.ToString("o"));
        Assert.AreEqual(0, second.LivingNpcs());
    }

    [TestMethod]
    public void OnlyAnIdleUnloadKeepsSpawnState()
    {
        using var content = new Content();
        content.WriteSpawns(Entry("BOSS", BossAt, respawnTime: 3600));
        var zone = new Zone();
        using (var first = new World(content.Root, zone))
        {
            first.SpawnAll();
            first.Npc("BOSS").DespawnAsDeath();
            // A reload in place or a zone shutdown disposes without retiring: nothing is kept.
            first.Playfield.RememberSpawnsForIdleUnload();
            Assert.AreEqual(0, zone.Memory.Count);
            first.IdleUnload();
            Assert.AreEqual(1, zone.Memory.Count);
        }
    }

    [TestMethod]
    public void AnUntouchedPlayfieldKeepsNothingAndLoadsFresh()
    {
        using var content = new Content();
        content.WriteSpawns(Entry("BOSS", BossAt, respawnTime: 3600));
        var zone = new Zone();
        using (var first = new World(content.Root, zone))
        {
            first.SpawnAll();
            first.Npc("BOSS").DespawnAsDeath();
            first.Point("BOSS").NextSpawnTime = DateTime.UtcNow.AddSeconds(-1);
            first.IdleUnload();
            Assert.AreEqual(0, zone.Memory.Count, "A sure respawn whose timer ran out has nothing to keep.");
        }

        using var second = new World(content.Root, zone);
        second.SpawnAll();
        second.Npc("BOSS");
    }

    /// <summary>
    /// Lost Eden, 2026-12-04: each new team in Alappaa (18 hour respawns) got the last team's copy with every NPC dead.
    /// </summary>
    [TestMethod]
    public void ATeamCopyLoadsFreshAfterAnIdleUnload()
    {
        using var content = new Content();
        content.WriteSpawns(Entry("BOSS", BossAt, respawnTime: 65535), Entry("TRSH", TrashAt, respawnTime: 65535));
        var zone = new Zone();
        Assert.IsTrue(TeamPlayfieldCopies.TryCreate(Content.PlayfieldId, 1, out int copy));
        using (var first = new World(content.Root, zone, copy))
        {
            first.SpawnAll();
            first.Npc("BOSS").DespawnAsDeath();
            first.Npc("TRSH").DespawnAsDeath();
            first.IdleUnload();
        }

        using var second = new World(content.Root, zone, copy);
        second.SpawnAll();
        Assert.AreEqual(2, second.LivingNpcs(), "The next team's copy must not be missing what the last team killed.");
        Assert.AreEqual(0, zone.Memory.Count);
    }

    static PlayfieldSpawnEntry Entry(string hash, float[] position, int respawnTime = 600) => new()
    {
        HashText = hash, Position = position, Radius = 0, MinLevel = 1, MaxLevel = 1,
        RespawnChance = 100, RespawnTime = respawnTime
    };

    static PlayfieldDistrictEntry District(int index, string hash, int count, int respawnMinutes, params float[][] locations) => new()
    {
        DistrictIndex = index, NpcMinLevel = 1, NpcMaxLevel = 1, RespawnChance = 100, RespawnTime = respawnMinutes,
        SpawnInfos = [new PlayfieldDistrictSpawnInfo { HashText = hash, Count = count }],
        SpawnPoints = locations.Select(position => new PlayfieldDistrictSpawnPoint { Position = position }).ToArray()
    };

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Field(object target, string name, object value)
    {
        Type? type = target.GetType();
        FieldInfo? field = null;
        while (type != null && (field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)) == null)
            type = type.BaseType;
        field!.SetValue(target, value);
    }

    /// <summary>The zone's PlayfieldManager, which outlives each playfield instance.</summary>
    sealed class Zone
    {
        internal Zone() => Field(Manager, "<UnloadedSpawns>k__BackingField", Memory);

        internal PlayfieldManager Manager { get; } = Blank<PlayfieldManager>();

        internal UnloadedSpawnMemory Memory { get; } = new();
    }

    sealed class Content : IDisposable
    {
        internal const int PlayfieldId = 665;

        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "aorebirth-idle-unload-test-" + Guid.NewGuid().ToString("N"));

        internal Content()
        {
            Directory.CreateDirectory(Root);
            string templates = string.Join(",", new[] { "BOSS", "TRSH", "DIST" }.Select(hash =>
                "\"" + hash + "\":{\"Templates\":[{\"Name\":\"" + hash + " fixture\",\"Level\":1,\"Stats\":{\"54\":1,\"1\":100},\"Features\":[\"NoCombat\"]}]}"));
            File.WriteAllText(Path.Combine(Root, "NpcTemplates.json"), "{" + templates + "}");
            File.WriteAllText(Path.Combine(Root, MonsterCombatRulesCatalog.FileName), "{}");
        }

        internal void WriteSpawns(params PlayfieldSpawnEntry[] entries)
            => Write(GameDataPaths.PlayfieldSpawnsRelativePath(PlayfieldId), JsonSerializer.Serialize(new PlayfieldSpawnsData
            {
                SchemaVersion = 1, PlayfieldId = PlayfieldId, Spawns = entries
            }));

        internal void WriteDistricts(params PlayfieldDistrictEntry[] districts)
            => Write(GameDataPaths.PlayfieldDistrictsRelativePath(PlayfieldId),
                JsonSerializer.Serialize(new PlayfieldDistrictsData { SchemaVersion = 1, Districts = districts }));

        void Write(string relative, string json)
        {
            string path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json);
        }

        public void Dispose() => Directory.Delete(Root, true);
    }

    /// <summary>
    /// One instance of the playfield with only what hash spawning needs (as <c>PlayfieldSpawnReloadTests</c> builds it),
    /// bound to the zone's manager the way Playfield's own services are.
    /// </summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;

        internal World(string root, Zone zone, int instance = Content.PlayfieldId)
        {
            const int id = Content.PlayfieldId;
            var settings = new GameplaySettings { StuckLocation = new GameplayLocation { Playfield = 566, X = 1, Y = 2, Z = 3 } };
            Field(Playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = instance });
            Field(Playfield, "<ResourceId>k__BackingField", id);
            Field(Playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Field(Playfield, "_lifecycleSync", new Lock());
            Field(Playfield, "_tickSync", new Lock());
            Field(Playfield, "_playfieldManager", zone.Manager);
            Field(Playfield, "_logger", new Logger());
            Data = new GameDataStore(new Logger(), null, root);
            Locality = new PlayfieldLocality(id, Data.GetPlayfieldMetaData(id));
            var items = new Items();
            var catalog = new Catalog();
            var minter = new HashItemMinter(Data, catalog, items);
            var moves = new InventoryMoveService(new Logger(), Blank<InventoryFlushService>(), Blank<InventoryActionService>());
            var activation = new NpcContentActivationService(Playfield, Registry, Locality, items, catalog, Data);
            HashSpawnSystem? system = null;
            _services = new ServiceCollection()
                .AddSingleton(Registry).AddSingleton(Locality).AddSingleton<IGameData>(Data)
                .AddSingleton(NullProxy<IInventoryRepository>.Create())
                .AddSingleton<IItemBuilder>(items).AddSingleton<IItemTemplateCatalog>(catalog).AddSingleton(new WorldSimulationAccess())
                .AddSingleton(moves).AddSingleton(activation).AddSingleton(settings)
                .AddSingleton(zone.Manager)
                .AddSingleton(_ => system!)
                .BuildServiceProvider();
            Field(Playfield, "_serviceProvider", _services);
            var spawns = new SpawnService(_services, Registry, new Logger(), Playfield, zone.Manager,
                Data, items, minter, Blank<InventoryFlushService>(), Blank<TradeService>(), Blank<CharacterSnapshotService>());
            System = system = new HashSpawnSystem(Playfield, spawns, Data, new Logger(), settings);
            System.Initialize(Locality);
        }

        internal Playfield Playfield { get; } = Blank<Playfield>();
        internal DynelRegistry Registry { get; } = new();
        internal PlayfieldLocality Locality { get; }
        internal HashSpawnSystem System { get; }
        internal GameDataStore Data { get; }

        internal List<HashSpawnPoint> Points
            => (List<HashSpawnPoint>)typeof(HashSpawnSystem).GetField("_allPoints", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(System)!;

        internal HashSpawnPoint Point(string hash) => Points.Single(point => point.HashText == hash);

        internal NpcCharacter Npc(string hash) => Point(hash).MembersSnapshot().OfType<NpcCharacter>().Single();

        internal int LivingNpcs() => Registry.Dynels().OfType<NpcCharacter>().Count(npc => !npc.IsDead);

        /// <summary>Wakes every spawn cell a few times, as cell heat does with a player near.</summary>
        internal void SpawnAll()
        {
            MethodInfo tick = typeof(HashSpawnSystem).GetMethod("OnCellTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (int i = 0; i < 4; i++)
            {
                foreach (int cell in Points.Select(point => point.CellId).Distinct().ToArray())
                    tick.Invoke(System, [cell]);
            }
        }

        /// <summary>Every spawn cell goes to sleep, as cell heat does once no player is near.</summary>
        internal void SleepAll()
        {
            MethodInfo sleep = typeof(HashSpawnSystem).GetMethod("OnCellSleep", BindingFlags.Instance | BindingFlags.NonPublic)!;
            foreach (int cell in Points.Select(point => point.CellId).Distinct().ToArray())
                sleep.Invoke(System, [cell]);
        }

        /// <summary>
        /// What the empty-playfield sweep does: <see cref="Playfield.TryBeginIdleRetirement"/> marks it retiring, then
        /// <see cref="Playfield.Dispose"/> keeps its spawn state under the tick lock before anything is cleared.
        /// </summary>
        internal void IdleUnload()
        {
            Field(Playfield, "_retiring", true);
            Playfield.RememberSpawnsForIdleUnload();
        }

        public void Dispose() => _services.Dispose();
    }

    /// <summary>Answers every call with the default value: for services the spawn path resolves but these NPCs never use.</summary>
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
