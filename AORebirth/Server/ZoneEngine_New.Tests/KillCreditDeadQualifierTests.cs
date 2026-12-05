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
using ZoneEngine_New.Core.Modules;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

/// <summary>
/// Lost Eden 2026-12-05 (team request #92, Muddy Dryad): the players who dealt 20% of the damage died or reclaimed
/// before the kill, and the living player who finished it got no XP and no kill-quest credit, because the kill credit was
/// chosen first among all damagers and only then thinned to the players still there. It is now chosen among the players
/// alive and on the playfield at the kill. The credited list checked here is the list kill quests advance for
/// (<c>AdvanceKillQuests</c>) and the one the NpcKilled module event carries. Runs the real path: hash spawn, each
/// player's hits, the qualifier's death by the NPC's hit, the NPC's death.
/// </summary>
[TestClass]
public sealed class KillCreditDeadQualifierTests
{
    const string MobHash = "DRYX";
    const int MobLevel = 10;
    const int Qualifier = 1;
    const int Finisher = 2;
    const int Bystander = 3;

    [TestMethod]
    public void AQualifierWhoDiedBeforeTheKillLeavesTheCreditToTheLivingFighter()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        NpcCharacter mob = world.Spawn(MobHash);
        Player qualifier = world.Player(Qualifier);
        Player finisher = world.Player(Finisher);

        Assert.IsFalse(world.Hit(qualifier, mob, 90), "The qualifier's hits leave the NPC alive.");
        Assert.IsTrue(qualifier.ApplyDamage(mob, qualifier.Stats.GetOrZero(CharacterStat.Health), HitType.Normal),
            "The NPC kills the qualifier.");
        Assert.IsTrue(qualifier.IsDead);

        int before = Xp(finisher);
        Assert.IsTrue(world.Hit(finisher, mob, 10), "The finisher's 10% kills the NPC.");

        CollectionAssert.AreEqual(new[] { Finisher }, world.Credited(mob), "The living fighter gets the kill credit.");
        Assert.IsTrue(Xp(finisher) > before, "The living fighter gets the kill XP.");
    }

    [TestMethod]
    public void AQualifierWhoLeftThePlayfieldBeforeTheKillLeavesTheCreditToTheLivingFighter()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        NpcCharacter mob = world.Spawn(MobHash);
        Player qualifier = world.Player(Qualifier);
        Player finisher = world.Player(Finisher);

        Assert.IsFalse(world.Hit(qualifier, mob, 90));
        // Reclaimed to another playfield: no longer in this one's registry.
        world.Registry.Unregister(qualifier.Identity);

        int before = Xp(finisher);
        Assert.IsTrue(world.Hit(finisher, mob, 10));

        CollectionAssert.AreEqual(new[] { Finisher }, world.Credited(mob));
        Assert.IsTrue(Xp(finisher) > before);
    }

    /// <summary>A living qualifier keeps the credit to themselves: a player under the bar earns nothing extra.</summary>
    [TestMethod]
    public void ALivingQualifierStillHoldsTheCreditAlone()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        NpcCharacter mob = world.Spawn(MobHash);
        Player qualifier = world.Player(Qualifier);
        Player finisher = world.Player(Finisher);

        Assert.IsFalse(world.Hit(qualifier, mob, 90));
        int qualifierBefore = Xp(qualifier);
        int finisherBefore = Xp(finisher);
        Assert.IsTrue(world.Hit(finisher, mob, 10));

        CollectionAssert.AreEqual(new[] { Qualifier }, world.Credited(mob));
        Assert.IsTrue(Xp(qualifier) > qualifierBefore);
        Assert.AreEqual(finisherBefore, Xp(finisher), "Under the bar with the qualifier still there: no XP.");
    }

    /// <summary>
    /// With the qualifier gone and two living players under the bar, the credit goes to the one who did more, as when
    /// nobody reached the bar: the absent qualifier's damage is never handed to everyone present.
    /// </summary>
    [TestMethod]
    public void WithTheQualifierDeadOnlyThePresentPlayerWithTheMostDamageGetsTheCredit()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        NpcCharacter mob = world.Spawn(MobHash);
        Player qualifier = world.Player(Qualifier);
        Player finisher = world.Player(Finisher);
        Player bystander = world.Player(Bystander);

        Assert.IsFalse(world.Hit(qualifier, mob, 80));
        Assert.IsFalse(world.Hit(bystander, mob, 5));
        Assert.IsTrue(qualifier.ApplyDamage(mob, qualifier.Stats.GetOrZero(CharacterStat.Health), HitType.Normal));

        int bystanderBefore = Xp(bystander);
        Assert.IsTrue(world.Hit(finisher, mob, 15));

        CollectionAssert.AreEqual(new[] { Finisher }, world.Credited(mob));
        Assert.AreEqual(bystanderBefore, Xp(bystander), "The smaller damager gets nothing.");
    }

    /// <summary>Every damager dead or gone at the kill: nobody is credited, and nothing throws.</summary>
    [TestMethod]
    public void NobodyPresentAtTheKillCreditsNobody()
    {
        using var content = new Content();
        using var world = new World(content.Root);
        NpcCharacter mob = world.Spawn(MobHash);
        Player qualifier = world.Player(Qualifier);

        Assert.IsFalse(world.Hit(qualifier, mob, 90));
        world.Registry.Unregister(qualifier.Identity);
        Assert.IsTrue(mob.ApplyDamage(mob, mob.Stats.GetOrZero(CharacterStat.Health), HitType.Normal), "The NPC dies to its own effect.");

        Assert.AreEqual(0, world.Credited(mob).Length);
    }

    static int Xp(Player player) => player.Stats.GetOrZero(CharacterStat.XP);

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Field(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    sealed class Content : IDisposable
    {
        internal const int PlayfieldId = 668;
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "aorebirth-kill-credit-test-" + Guid.NewGuid().ToString("N"));

        internal Content()
        {
            string spawns = Path.Combine(Root, "Playfields", PlayfieldId.ToString(), "Spawns.json");
            Directory.CreateDirectory(Path.GetDirectoryName(spawns)!);
            // A level 10 Clan mob with 100 health, so each hit's damage is its share in percent.
            File.WriteAllText(Path.Combine(Root, "NpcTemplates.json"),
                "{\"" + MobHash + "\":{\"Templates\":[{\"Name\":\"Dryad fixture\",\"Level\":" + MobLevel + ",\"Stats\":{\"54\":"
                + MobLevel + ",\"33\":1,\"455\":1,\"52\":500,\"1\":100,\"27\":100}}]},"
                + "\"AAAA\":{\"Templates\":[{\"Name\":\"Diagnostic fixture\",\"Level\":1,\"Stats\":{\"54\":1}}]}}");
            File.WriteAllText(Path.Combine(Root, MonsterCombatRulesCatalog.FileName), "{}");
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

        static string XpRows()
        {
            var json = new StringBuilder("{ \"NoKillXpFamilies\": [ { \"Family\": 0 } ]");
            for (int level = 1; level <= 40; level++)
                json.Append(", \"").Append(level).Append("\": { \"KillAward\": ").Append(100 + level * 10)
                    .Append(", \"NextLevelXp\": 1000000, \"XPKillRange\": 5 }");
            return json.Append(" }").ToString();
        }

        public void Dispose() => Directory.Delete(Root, true);
    }

    /// <summary>A playfield with only what hash spawning and a kill need, as <c>GuardNoKillXpTests</c> builds one.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly Dictionary<int, int[]> _credited = new();

        internal World(string root)
        {
            const int id = Content.PlayfieldId;
            var settings = new GameplaySettings { StuckLocation = new GameplayLocation { Playfield = 566, X = 1, Y = 2, Z = 3 } };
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
            var events = new ZoneModuleEvents(new Logger());
            events.NpcKilled.Add("kill-credit-test", killed => _credited[killed.NpcInstance] = killed.CreditedPlayers.ToArray());
            _services = new ServiceCollection()
                .AddSingleton(Registry).AddSingleton(Locality).AddSingleton<IGameData>(Data)
                .AddSingleton(NullProxy<IInventoryRepository>.Create())
                .AddSingleton<IItemBuilder>(_items).AddSingleton<IItemTemplateCatalog>(catalog).AddSingleton(new WorldSimulationAccess())
                .AddSingleton(moves).AddSingleton(activation).AddSingleton(settings).AddSingleton(events)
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
            for (int i = 0; i < 4 && point.MemberCount == 0; i++)
                typeof(HashSpawnSystem).GetMethod("OnCellTick", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(System, [point.CellId]);
            return point.MembersSnapshot().OfType<NpcCharacter>().Single();
        }

        /// <summary>A Neutral level 10 player on this playfield, next to the spawn.</summary>
        internal Player Player(int instance)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new Logger(), _items)
            {
                FirstName = "Fighter" + instance, Playfield = Playfield, Position = new(4, 5, 7)
            };
            player.Stats.Set(CharacterStat.Side, 0, StatDetail.Base);
            player.Stats.Set(CharacterStat.Level, MobLevel, StatDetail.Base);
            player.Stats.Set(CharacterStat.MaxHealth, 1000, StatDetail.Base);
            player.Stats.Set(CharacterStat.Health, 1000, StatDetail.Base);
            Registry.Register(player);
            return player;
        }

        /// <summary>The player's hit for <paramref name="damage"/>: true when it killed the NPC.</summary>
        internal bool Hit(Player player, NpcCharacter npc, int damage) => npc.ApplyDamage(player, damage, HitType.Normal);

        /// <summary>The players the NPC's death credited, in the NpcKilled event (empty when it raised none).</summary>
        internal int[] Credited(NpcCharacter npc) => _credited.GetValueOrDefault(npc.Identity.Instance) ?? [];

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
