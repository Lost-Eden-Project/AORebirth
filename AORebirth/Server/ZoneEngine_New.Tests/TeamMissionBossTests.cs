namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Core.GameData;
using AORebirth.World.Collision;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.NpcScripts;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests.Dungeons;
using ZoneEngine_New.Core.WorldSimulation;

using Playfield = ZoneEngine_New.Core.Playfield.Playfield;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Rubi-Ka team missions: a Kill or Find Person team mission's objective NPC stands in the boss room on the boss floor,
/// but a team mission to find, return or repair an item had nobody there. Every team mission now has a boss on its boss
/// floor: an item mission is accepted with a boss beside its objective, which fights with the population and stays dead
/// once killed, however often the dungeon is rebuilt. Runs the accept-time binding and the dungeon's own placement and
/// spawn against the runtime GameData (AO_REBIRTH_GAMEDATA_PATH: Missions.json rkTeam, the dungeon styles, NpcTemplates).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class TeamMissionBossTests
{
    const int PlayfieldId = 0x0FF00321;
    const int OwnerId = 4343;
    const string QuestId = "D90000077";
    const int Quality = 40;
    const string DevBossHash = "BGMG";

    static readonly Lazy<GameDataStore?> Runtime = new(() =>
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(Path.Combine(root, "Dungeons")))
            return null;
        return new GameDataStore(new StubLogger(), null, root);
    });

    /// <summary>A Rubi-Ka mission's boss is 5% above the mission's level (it was 20%), and is accepted at that level.</summary>
    [TestMethod]
    [DataRow("rkSolo", 40, 42)]
    [DataRow("rkSolo", 100, 105)]
    [DataRow("rkSolo", 200, 210)]
    [DataRow("rkTeam", 40, 42)]
    [DataRow("rkTeam", 100, 105)]
    [DataRow("rkTeam", 200, 210)]
    public void ARubiKaMissionsBossIsFivePercentAboveTheMission(string name, int quality, int bossLevel)
    {
        GameDataStore data = Data();
        var generator = new DungeonLayoutGenerator(data, new StubLogger());
        MissionDefinition mission = generator.Mission(name) ?? throw new AssertFailedException("Missions.json has no " + name + " mission.");
        ResolvedDungeon resolved = generator.Resolve(mission.Dungeon, quality, out string? problem) ?? throw new AssertFailedException(problem);

        Assert.AreEqual(bossLevel, resolved.Objective.LevelFor(quality));
        Assert.AreEqual(bossLevel, Bind(generator, data, resolved.Objective.LevelFor(quality)).Quality);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void ATeamItemMissionsBossStandsBesideTheObjectiveInTheBossRoom(int seed)
    {
        Mission mission = TeamItemMission(seed);
        using var rig = new Rig(mission, kills: null);
        rig.Build();

        MissionNpcObjectiveBinding binding = mission.Parameters.TeamBoss!;
        NpcCharacter boss = rig.Npcs().Single();
        Assert.AreEqual(binding.Identity, boss.Identity, "The boss spawns as the accepted identity.");
        Assert.AreEqual(binding.NpcHash, boss.SpawnHash);
        Assert.IsTrue(boss.Attackable, "The boss can be fought.");

        Assert.IsTrue(DungeonObjectivePlacement.TrySelect(mission.Dungeon, Data().RootPath, mission.Layout, new StubLogger(),
            out int objectiveRoom, out Vector3 objective));
        (int Room, System.Numerics.Vector3 At) placed = rig.BossPlace!.Value;
        Assert.AreEqual(objectiveRoom, placed.Room, "The boss stands in the objective's room.");
        if (mission.Layout.BossRoomIndex is int bossRoom)
            Assert.AreEqual(bossRoom, placed.Room, "The objective's room is the boss room on the boss floor.");
        float apart = System.Numerics.Vector3.Distance(placed.At, new System.Numerics.Vector3(objective.xf, objective.yf, objective.zf));
        Assert.IsTrue(apart > 0f, "The boss does not stand on the objective.");
        Assert.IsTrue(System.Numerics.Vector3.Distance(placed.At, new System.Numerics.Vector3(boss.Position.xf, boss.Position.yf, boss.Position.zf)) < 3f,
            "The boss spawns at its place (snapped to the floor).");

        // The population does not stand on the boss's point, and counts it in its room.
        Assert.IsFalse(rig.DistrictPoints().Any(point => System.Numerics.Vector3.Distance(point, placed.At) < 0.01f),
            "No district monster takes the boss's point.");
    }

    static readonly Lazy<ItemTemplateCatalog> RuntimeItems = new(() => new ItemTemplateCatalog(Data(), new StubLogger()));

    /// <summary>
    /// A mission boss came out up to twice the size its mission gave it: its Boss Modifier Items (164283: "Increase size by
    /// 100") cast growth buffs as it spawns, on top of the population's Scales entry, and it stood through the roof. Every
    /// terminal boss, at levels whose items grow it by different amounts, is sent at its Scales entry and stays there.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(60)]
    [DataRow(130)]
    [DataRow(220)]
    [DataRow(300)]
    public void AMissionBossHasExactlyTheSizeItsMissionGivesIt(int level)
    {
        string[] pool = BossPool();
        Mission mission = TeamItemMission(1);
        Dictionary<string, int> scales = mission.Layout.Population.Scales ?? throw new AssertFailedException("rkTeam's population has no Scales.");
        var wrong = new List<string>();
        foreach (string hash in pool)
        {
            MissionNpcObjectiveBinding boss = mission.Layout.TeamBoss!;
            boss.NpcHash = hash;
            boss.Quality = level;
            boss.ScalePercent = null;
            using var rig = new Rig(mission, kills: null, realItems: true);
            rig.Build();
            NpcCharacter npc = rig.Npcs().Single();
            if (!scales.TryGetValue(hash, out int expected))
            {
                wrong.Add(hash + " has no Scales entry");
                continue;
            }
            int spawned = npc.Stats.GetOrZero(CharacterStat.Scale);
            npc.RebaseStats();
            int rebased = npc.Stats.GetOrZero(CharacterStat.Scale);
            if (spawned != expected || rebased != expected)
                wrong.Add(hash + " is " + spawned + ", then " + rebased + ", not " + expected);
            // Only the growth goes: the health the same items give the boss stays.
            if (npc.Stats.GetOrZero(CharacterStat.Health) != npc.Stats.GetOrZero(CharacterStat.MaxHealth))
                wrong.Add(hash + " does not start at full health");
        }

        Assert.AreEqual(0, wrong.Count, wrong.Count + " of " + pool.Length + ": " + string.Join("; ", wrong.Take(8)));
    }

    /// <summary>The Boss Monster family the terminal's Kill Person and Find Person missions draw from.</summary>
    static string[] BossPool()
    {
        using System.Text.Json.JsonDocument templates = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(GameDataPaths.ResolveFile(Data().RootPath, "NpcTemplates.json")));
        if (!templates.RootElement.TryGetProperty("ARONKF", out System.Text.Json.JsonElement family))
            Assert.Inconclusive("This GameData has no ARONKF boss family.");
        string[] pool = [.. family.GetProperty("Children").EnumerateArray().Select(child => child.GetString()!)];
        Assert.IsTrue(pool.Length > 30, pool.Length + " bosses");
        return pool;
    }

    [TestMethod]
    public void TheBossIsEnlargedAsAKillTarget()
    {
        Mission mission = TeamItemMission(1);
        int percent = mission.Parameters.TeamBoss!.ScalePercent
            ?? throw new AssertFailedException("The policy sizes the boss (TeamBossScalePercent, else KillPersonScalePercent).");
        using var rig = new Rig(mission, kills: null);
        rig.Build();

        // The same boss at its catalog size, for its base scale.
        Mission plain = TeamItemMission(1);
        plain.Parameters.TeamBoss!.ScalePercent = null;
        Assert.IsTrue(new DungeonLayoutGenerator(Data(), new StubLogger()).TryGenerate(plain.Parameters, out DungeonLayout plainLayout));
        using var plainRig = new Rig(plain with { Layout = plainLayout }, kills: null);
        plainRig.Build();

        int raw = plainRig.Npcs().Single().Stats.GetOrZero(CharacterStat.Scale);
        int baseScale = raw > 0 && !StatCollection.IsUnset(raw) ? raw : 100;
        Assert.AreEqual(baseScale * percent / 100, rig.Npcs().Single().Stats.GetOrZero(CharacterStat.Scale));
    }

    /// <summary>
    /// Exploit (replay): the boss carries loot. Killed, the dungeon unloaded and rebuilt from its seed, it must not stand
    /// again to be killed for its loot a second time, and the population keeps its kill-ledger ordinals.
    /// </summary>
    [TestMethod]
    public void AKilledBossStaysDeadWhenTheDungeonIsRebuilt()
    {
        Mission mission = TeamItemMission(2);
        long assigned = DateTime.UtcNow.Ticks;
        var kills = new DungeonKills(OwnerId, QuestId, assigned, null, hasObjective: false, objectiveCounts: false, checkpoint: null);
        string checkpoint;
        int total;
        using (var first = new Rig(mission, kills))
        {
            first.Build();
            NpcCharacter boss = first.Npcs().Single();
            total = kills.Total;
            Assert.IsTrue(total > 1, "The boss and the population each hold a kill slot.");
            Assert.IsTrue(kills.TryRecordKill(boss, [OwnerId]), "The boss's kill is recorded on the dungeon's ledger.");
            Assert.AreEqual((1, total), kills.Chance(), "The boss counts as one enemy of the population.");
            checkpoint = kills.Checkpoint();
        }

        var reloaded = new DungeonKills(OwnerId, QuestId, assigned, null, hasObjective: false, objectiveCounts: false, checkpoint);
        using var rebuilt = new Rig(TeamItemMission(2), reloaded);
        rebuilt.Build();
        Assert.AreEqual(0, rebuilt.Npcs().Length, "The killed boss does not spawn again.");
        Assert.AreEqual(total, reloaded.Total, "The rebuild registers the same slots, the boss's first.");
        Assert.AreEqual((1, total), reloaded.Chance(), "The ledger still has exactly the boss dead.");
        Assert.IsTrue(rebuilt.BossPlace.HasValue, "The dead boss's place is still kept, so the population rolls as before.");
    }

    /// <summary>A team item mission accepted before team bosses has none and builds its population as it did.</summary>
    [TestMethod]
    public void AMissionAcceptedWithoutABossBuildsNoBoss()
    {
        Mission mission = TeamItemMission(3, withBoss: false);
        Mission withBoss = TeamItemMission(3);
        using var rig = new Rig(mission, kills: null);
        rig.Build();
        Assert.AreEqual(0, rig.Npcs().Length);
        Assert.IsNull(rig.BossPlace);
        using var bossRig = new Rig(withBoss, kills: null);
        bossRig.Build();
        Assert.AreEqual(1, bossRig.Npcs().Length);
    }

    [TestMethod]
    public void TheBossIsBoundAtAcceptanceFromTheTeamBossPool()
    {
        GameDataStore data = Data();
        var generator = new DungeonLayoutGenerator(data, new StubLogger());
        MissionNpcObjectiveBinding boss = Bind(generator, data, 44);
        DungeonNpcObjectivePolicy policy = generator.NpcObjectivePolicy!;
        string[] pool = policy.TeamBossNpcHashes is { Length: > 0 } own ? own : policy.NpcHashes;

        Assert.IsTrue(boss.IsValid);
        CollectionAssert.Contains(pool, boss.NpcHash);
        Assert.AreEqual(0, boss.MissionType, "The boss is hostile, as a Kill Person target.");
        Assert.AreEqual(44, boss.Quality);
        Assert.AreEqual(policy.TeamBossScalePercent ?? policy.KillPersonScalePercent, boss.ScalePercent);
        Assert.AreEqual(OwnerId, boss.OwnerId);
        Assert.AreEqual(QuestId, boss.QuestId);
    }

    /// <summary>The stored mission keeps a boss only where it belongs: a team mission whose objective is not an NPC.</summary>
    [TestMethod]
    public void StoredParametersKeepABossOnlyOnATeamMissionWithoutAnObjectiveNpc()
    {
        Mission mission = TeamItemMission(1);
        Assert.IsTrue(QuestDungeonParameters.TryParse(mission.Parameters.ToJson(), out QuestDungeonParameters parsed));
        Assert.IsTrue(mission.Parameters.TeamBoss!.SameAs(parsed.TeamBoss), "The boss round-trips with the mission.");

        QuestDungeonParameters Mutate(Action<QuestDungeonParameters> change)
        {
            Assert.IsTrue(QuestDungeonParameters.TryParse(mission.Parameters.ToJson(), out QuestDungeonParameters copy));
            change(copy);
            return copy;
        }

        QuestDungeonParameters friendly = Mutate(copy => copy.TeamBoss!.MissionType = 1);
        Assert.IsFalse(QuestDungeonParameters.TryParse(friendly.ToJson(), out _), "A boss is hostile.");
        QuestDungeonParameters twice = Mutate(copy =>
        {
            copy.MissionType = 0;
            copy.ObjectiveItem = null;
            copy.ObjectiveNpc = new MissionNpcObjectiveBinding
            {
                QuestId = QuestId, OwnerId = OwnerId, Instance = 90000002, NpcHash = copy.TeamBoss!.NpcHash, Quality = 44, MissionType = 0
            };
        });
        Assert.IsFalse(QuestDungeonParameters.TryParse(twice.ToJson(), out _), "A Kill mission's objective NPC is its boss.");
        QuestDungeonParameters invalid = Mutate(copy => copy.TeamBoss!.Instance = 0);
        Assert.IsFalse(QuestDungeonParameters.TryParse(invalid.ToJson(), out _));
    }

    /// <summary>
    /// Captured in every Inferno familiar team mission: a Halen van Dummy in the boss room, a different one each time.
    /// Exploit (replay): it carries loot, so killed, it must not stand again when the dungeon is rebuilt from its seed.
    /// </summary>
    [TestMethod]
    [DataRow("familiarMordethTeam", 3)]
    [DataRow("familiarGalahadTeam", 2)]
    public void AFamiliarTeamMissionHasOneHostileDummyThatStaysDead(string name, int versions)
    {
        for (int seed = 1; seed <= 4; seed++)
        {
            Mission mission = PopulationMission(name, seed);
            long assigned = DateTime.UtcNow.Ticks;
            var kills = new DungeonKills(OwnerId, QuestId, assigned, null, hasObjective: false, objectiveCounts: false, checkpoint: null);
            using var first = new Rig(mission, kills);
            first.Build();
            NpcCharacter dummy = first.Npcs().Single();
            Assert.AreEqual("Halen van Dummy", dummy.Name);
            Assert.AreEqual(mission.Layout.Population.Clan, dummy.Stats.GetOrZero(CharacterStat.Clan), "It fights beside the population.");
            Assert.AreEqual(mission.Layout.Population.Aggressiveness, dummy.Stats.GetOrZero(CharacterStat.BreedHostility), "It attacks players.");
            Assert.IsFalse(dummy.ServerOnly);
            Assert.IsTrue(dummy.Stats.GetOrZero(CharacterStat.MaxHealth) > 100000);

            int total = kills.Total;
            Assert.IsTrue(kills.TryRecordKill(dummy, [OwnerId]), "Its kill is on the dungeon's ledger.");
            Assert.AreEqual(total + "|01|c", kills.Checkpoint(), "Its slot comes before the population's, whose size a content edit can change.");
            var reloaded = new DungeonKills(OwnerId, QuestId, assigned, null, hasObjective: false, objectiveCounts: false, kills.Checkpoint());
            using var rebuilt = new Rig(mission, reloaded);
            rebuilt.Build();
            Assert.AreEqual(0, rebuilt.Npcs().Length, "The killed Dummy does not spawn again.");
            Assert.AreEqual(total, reloaded.Total, "The rebuild registers the same slots.");
        }

        string parent = PopulationMission(name, 1).Layout.Population.RoomNpcs![0].Hash!;
        var bodies = new HashSet<int>();
        for (int roll = 0; roll < 200; roll++)
        {
            Assert.IsTrue(Data().TryResolveMobTemplate(parent, FamiliarQuality, out MobTemplate version));
            bodies.Add(version.Stats[(int)CharacterStat.MonsterData]);
        }
        Assert.AreEqual(versions, bodies.Count, "Each version can come up.");
    }

    /// <summary>A boss room's invisible director (city raid ships) is no enemy: no kill slot, no clan or temper of the population.</summary>
    [TestMethod]
    public void AServerOnlyRoomNpcIsNotPartOfThePopulation()
    {
        Mission mission = PopulationMission("familiarMordethTeam", 1);
        foreach (DungeonRoomNpc entry in mission.Layout.Population.RoomNpcs!)
            entry.ServerOnly = true;
        var kills = new DungeonKills(OwnerId, QuestId, DateTime.UtcNow.Ticks, null, hasObjective: false, objectiveCounts: false, checkpoint: null);
        using var rig = new Rig(mission, kills);
        rig.Build();
        NpcCharacter director = rig.Npcs().Single();
        Assert.IsTrue(director.ServerOnly);
        Assert.AreNotEqual(mission.Layout.Population.Clan, director.Stats.GetOrZero(CharacterStat.Clan));
        Assert.IsFalse(kills.TryRecordKill(director, [OwnerId]), "It holds no kill slot.");
    }

    [TestMethod]
    [DataRow("familiarMordethSolo")]
    [DataRow("familiarGalahadSolo")]
    public void AFamiliarSoloMissionHasNoDummy(string name)
    {
        using var rig = new Rig(PopulationMission(name, 1), kills: null);
        rig.Build();
        Assert.AreEqual(0, rig.Npcs().Length);
    }

    /// <summary>Whatever boss room the layout draws, the Dummy stands on one of that room's own spawn points.</summary>
    [TestMethod]
    [DataRow("familiarMordethTeam")]
    [DataRow("familiarGalahadTeam")]
    public void TheDummyStandsOnASpawnPointOfEveryBossRoom(string name)
    {
        GameDataStore data = Data();
        List<DungeonRoomNpc> entries = PopulationMission(name, 1).Layout.Population.RoomNpcs!;
        PlayfieldDistrictEntry[] rooms = QuestDungeonPlayfield.LoadStyleDistricts(data.RootPath, 362, new StubLogger())!.Districts!
            .Where(district => district.Name?.StartsWith("SL_TM_bossroom", StringComparison.Ordinal) == true).ToArray();
        CollectionAssert.AreEquivalent(rooms.Select(room => room.Name).ToArray(), entries.Select(entry => entry.Room).ToArray());
        foreach (DungeonRoomNpc entry in entries)
        {
            var at = new System.Numerics.Vector3(entry.Position![0], entry.Position[1], entry.Position[2]);
            float nearest = rooms.Single(room => room.Name == entry.Room).SpawnPoints!
                .Min(point => System.Numerics.Vector3.Distance(at, new System.Numerics.Vector3(point.Position![0], point.Position[1], point.Position[2])));
            Assert.IsTrue(nearest < 0.5f, entry.Room + " is " + nearest + " m from a spawn point");
        }
    }

    // ---- fixture ----

    /// <summary>A mission by its Missions.json name with only its population: no objective and no team boss of its own.</summary>
    static Mission PopulationMission(string name, int seed)
    {
        GameDataStore data = Data();
        var generator = new DungeonLayoutGenerator(data, new StubLogger());
        if (generator.Mission(name) is not { } definition)
        {
            Assert.Inconclusive("This GameData has no " + name + " mission.");
            throw new InvalidOperationException();
        }
        ResolvedDungeon resolved = generator.Resolve(definition.Dungeon, FamiliarQuality, out string? problem) ?? throw new AssertFailedException(problem);
        var parameters = new QuestDungeonParameters
        {
            Seed = seed, Quality = FamiliarQuality, EntranceInstance = unchecked((int)3221230077), DungeonPlayfield = QuestDungeonIds.FirstPlayfield + 100
        };
        Assert.IsTrue(generator.ConfigureNewDungeon(parameters, resolved, tokenReward: false, playerSide: 0, out problem), problem);
        Assert.IsTrue(generator.TryGenerate(parameters, out DungeonLayout layout));
        return new Mission(parameters, layout, DungeonCollisionBuilder.BuildLayout(data.RootPath, layout.Generator));
    }

    const int FamiliarQuality = 220;

    sealed record Mission(QuestDungeonParameters Parameters, DungeonLayout Layout, DungeonWorldLayout Dungeon);

    /// <summary>An accepted rkTeam Find Item mission (as QuestDungeonService accepts it), its layout and collision.</summary>
    static Mission TeamItemMission(int seed, bool withBoss = true)
    {
        GameDataStore data = Data();
        var generator = new DungeonLayoutGenerator(data, new StubLogger());
        Assert.IsTrue(generator.IsAvailable, "The dungeon generator is unavailable.");
        MissionDefinition team = generator.Mission("rkTeam") ?? throw new AssertFailedException("Missions.json has no rkTeam mission.");
        ResolvedDungeon resolved = generator.Resolve(team.Dungeon, Quality, out string? problem)
            ?? throw new AssertFailedException("rkTeam does not resolve at QL " + Quality + ": " + problem);
        var parameters = new QuestDungeonParameters
        {
            Seed = seed, Quality = Quality, MissionType = 2, EntranceInstance = unchecked((int)0xC00010F4),
            DungeonPlayfield = QuestDungeonIds.FirstPlayfield + 100
        };
        Assert.IsTrue(generator.ConfigureNewDungeon(parameters, resolved, tokenReward: false, playerSide: 0, out problem), problem);
        Assert.IsTrue(parameters.IsTeam, "rkTeam is a team mission with a boss floor.");
        parameters.TokenReward = null;
        parameters.ObjectiveItem = new MissionItemObjectiveBinding
        {
            QuestId = QuestId, OwnerId = OwnerId, IdentityType = (int)IdentityType.Terminal, Instance = 1234567,
            LowId = 100341, HighId = 100341, Quality = 1, QuestInstanceStat = 1, MissionType = 2
        };
        if (withBoss)
            parameters.TeamBoss = Bind(generator, data, resolved.Objective.LevelFor(Quality));
        Assert.IsTrue(QuestDungeonParameters.TryParse(parameters.ToJson(), out _), "The fixture's mission parameters must parse.");
        Assert.IsTrue(generator.TryGenerate(parameters, out DungeonLayout layout));
        return new Mission(parameters, layout, DungeonCollisionBuilder.BuildLayout(data.RootPath, layout.Generator));
    }

    /// <summary>The accept path's own binding (QuestDungeonService.TryPrepareTeamBoss).</summary>
    static MissionNpcObjectiveBinding Bind(DungeonLayoutGenerator generator, GameDataStore data, int quality)
    {
        // A dev dataset without the Kill Person pool's NPC (MFPB is live content) names its own team boss pool, as
        // DungeonGeneration.json may.
        DungeonNpcObjectivePolicy policy = generator.NpcObjectivePolicy ?? throw new AssertFailedException("DungeonGeneration.json has no NpcObjectives.");
        if (policy.TeamBossNpcHashes is not { Length: > 0 } && !policy.NpcHashes.All(data.HasMobTemplate))
            policy.TeamBossNpcHashes = [DevBossHash];
        var service = Blank<QuestDungeonService>();
        Set(typeof(QuestDungeonService), service, "_layouts", generator);
        Set(typeof(QuestDungeonService), service, "_gameData", data);
        Set(typeof(QuestDungeonService), service, "_ids", new StubInstanceIdAllocator());
        var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = OwnerId }, new StubLogger(), new StubItemBuilder());
        object?[] arguments = [player, QuestId, quality, null];
        bool bound = (bool)typeof(QuestDungeonService).GetMethod("TryPrepareTeamBoss", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, arguments)!;
        Assert.IsTrue(bound, "The team boss pool resolves at QL " + quality + ".");
        return (MissionNpcObjectiveBinding)arguments[3]!;
    }

    /// <summary>A quest dungeon holding what its boss placement, boss spawn and population spawn read.</summary>
    sealed class Rig : IDisposable
    {
        readonly Mission _mission;
        readonly QuestDungeonPlayfield _playfield = Blank<QuestDungeonPlayfield>();
        readonly DynelRegistry _registry = new();
        readonly HashSpawnSystem _spawns;
        readonly ServiceProvider _services;

        internal Rig(Mission mission, DungeonKills? kills, bool realItems = false)
        {
            _mission = mission;
            GameDataStore data = Data();
            var logger = new StubLogger();
            var locality = new PlayfieldLocality(PlayfieldId, null);
            locality.ApplyDungeonRooms(mission.Dungeon);
            IItemTemplateCatalog templates = realItems ? RuntimeItems.Value : new StubCatalog();
            IItemBuilder items = realItems ? new ItemBuilder(templates, new StubInstanceIdAllocator(), logger) : new StubItemBuilder();
            var moves = Blank<InventoryMoveService>();
            Set(typeof(InventoryMoveService), moves, "_gate", new object());
            Set(typeof(InventoryMoveService), moves, "_pending",
                Activator.CreateInstance(typeof(InventoryMoveService).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!.FieldType)!);
            _spawns = new HashSpawnSystem(_playfield, Blank<SpawnService>(), data, logger);
            Set(typeof(HashSpawnSystem), _spawns, "_grid", locality.Grid);
            _services = new ServiceCollection()
                .AddSingleton(_registry).AddSingleton(locality).AddSingleton<IGameData>(data).AddSingleton(_spawns)
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton(items).AddSingleton(templates).AddSingleton(new WorldSimulationAccess())
                .AddSingleton(moves).AddSingleton(new GameplaySettings())
                .AddSingleton(new NpcContentActivationService(_playfield, _registry, locality, items, templates, data))
                .AddSingleton(new NpcScriptCatalog(data, logger))
                .AddSingleton(services => new SpawnService(services, _registry, logger, _playfield, Blank<PlayfieldManager>(), data, items,
                    new HashItemMinter(data, templates, items), Blank<InventoryFlushService>(),
                    Blank<ZoneEngine_New.Core.Trade.TradeService>(), Blank<CharacterSnapshotService>()))
                .BuildServiceProvider();

            Set(typeof(Playfield), _playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
            Set(typeof(Playfield), _playfield, "<ResourceId>k__BackingField", PlayfieldId);
            Set(typeof(Playfield), _playfield, "_serviceProvider", _services);
            Set(typeof(Playfield), _playfield, "_gameData", data);
            Set(typeof(Playfield), _playfield, "_logger", logger);
            Set(typeof(Playfield), _playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(typeof(Playfield), _playfield, "_lifecycleSync", new System.Threading.Lock());
            Set(typeof(Playfield), _playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
            Set(typeof(AcgDungeonPlayfield), _playfield, "<Layout>k__BackingField", mission.Layout);
            Set(typeof(AcgDungeonPlayfield), _playfield, "<Quality>k__BackingField", mission.Parameters.Quality);
            Set(typeof(QuestDungeonPlayfield), _playfield, "<QuestId>k__BackingField", QuestId);
            Set(typeof(QuestDungeonPlayfield), _playfield, "_usedPoints", new HashSet<(int Room, int Point)>());
            if (kills != null)
                Set(typeof(QuestDungeonPlayfield), _playfield, "<Kills>k__BackingField", kills);
        }

        /// <summary>The build's NPC steps in its own order: boss placement, boss spawn, the population, then the room NPCs.</summary>
        internal void Build()
        {
            Invoke("PlaceTeamBoss", _mission.Dungeon);
            Invoke("SpawnTeamBoss");
            Invoke("RegisterRoomNpcSlots", _mission.Dungeon);
            Invoke("AddDistrictSpawns", _mission.Dungeon);
            Invoke("SpawnRoomNpcs", _mission.Dungeon);
        }

        internal (int Room, System.Numerics.Vector3 At)? BossPlace
            => ((int Room, System.Numerics.Vector3 At)?)typeof(QuestDungeonPlayfield)
                .GetField("_teamBossAt", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_playfield);

        internal NpcCharacter[] Npcs() => _registry.Dynels().OfType<NpcCharacter>().ToArray();

        internal IEnumerable<System.Numerics.Vector3> DistrictPoints()
            => ((List<HashSpawnPoint>)typeof(HashSpawnSystem).GetField("_allPoints", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_spawns)!)
                .Select(point => new System.Numerics.Vector3(point.Sites[0].Centre.xf, point.Sites[0].Centre.yf, point.Sites[0].Centre.zf));

        void Invoke(string method, params object[] arguments)
        {
            try
            {
                typeof(QuestDungeonPlayfield).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_playfield, arguments);
            }
            catch (TargetInvocationException failure) when (failure.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure.InnerException).Throw();
            }
        }

        public void Dispose() => _services.Dispose();
    }

    static GameDataStore Data()
    {
        if (Runtime.Value is not { } data)
        {
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (Missions.json, Dungeons).");
            throw new InvalidOperationException();
        }
        return data;
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Set(Type type, object target, string field, object value)
        => (type.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(type.Name, field)).SetValue(target, value);
}
