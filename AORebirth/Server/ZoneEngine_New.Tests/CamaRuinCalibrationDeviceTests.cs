namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Database.Domain.Dungeons;
using AORebirth.Database.Domain.Quests;
using AORebirth.Enums;
using AORebirth.Interfaces.Persistence.Missions;
using AORebirth.Interfaces.Persistence.Shops;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Utility.GameData.Missions;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Metrics;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.Quests.Dungeons;
using ZoneEngine_New.Core.Quests.Dungeons.Static;
using ZoneEngine_New.Core.Teams;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Cama Sanctuary key, Phase 3 (team request 46). Seven ruins off Penumbra each hold a "Source Extraction Calibration
/// Device" (SREO); each step (KHAD .. GMZO) closes when the Calibration Tuner (CATU) is used on its own ruin's device.
/// Live entered KHAD's and GMZO's ruins through the same door, An Icy Door, which also leads to its own dungeon: the
/// step held picks the ruin. Players could not enter any ruin and no device existed, so the chain stopped at KHAD.
/// Runs against the runtime GameData (AO_REBIRTH_GAMEDATA_PATH): An Icy Door's dungeon and the Phase 3 steps; the two
/// ruins behind the door are written to a GameData override folder from that dungeon, as the content upload has them.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class CamaRuinCalibrationDeviceTests
{
    const uint IcyDoor = 3221491937;
    const int Penumbra = 4321;
    const uint KhadRuin = 14781372;
    const uint GmzoRuin = 14772307;
    const int KhadDevice = 1500382306;
    const int XeekDevice = 1501792740;
    const int GmzoDevice = 1501765927;
    const int DeviceLowId = 236677;
    const int DeviceHighId = 236676;
    const int TunerLowId = 236678;
    const int TunerHighId = 236679;

    static string? _overrideRoot;
    static string? _previousOverride;
    static Lazy<DungeonRig>? _dungeons;

    static DungeonRig D => _dungeons!.Value;

    static MissionPlacementIdentity RuinKey(uint generator) => new((uint)DungeonLayoutGenerator.BuildingIdentityType, generator);

    [ClassInitialize]
    public static void WriteTheRuins(TestContext context)
    {
        // The two ruins behind An Icy Door, as the converted files carry them: the door's own building data stands in
        // for each ruin's rooms, with the ruin's Generator, its Phase 3 step and its device in room 7.
        string root = GameDataPaths.ResolveRuntimeRoot();
        string door = Path.Combine(root, "Dungeons", "Static", IcyDoor + ".json");
        if (!File.Exists(door))
            Assert.Inconclusive("The runtime GameData at " + root + " has no dungeon behind An Icy Door.");
        _overrideRoot = Path.Combine(Path.GetTempPath(), "aorebirth-cama-ruins-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_overrideRoot, "Dungeons", "Static"));
        WriteRuin(door, KhadRuin, "KHAD", KhadDevice);
        WriteRuin(door, GmzoRuin, "GMZO", GmzoDevice);
        // The dev GameData's Missions.json names two NPC hashes its NpcTemplates lacks (nascenceHive CPDN, nascenceTrial
        // HOTL), which keeps every dungeon preset, and with them every static dungeon, from loading. Neither mission is
        // used here: the override copy leaves them out.
        string missions = Path.Combine(root, "Missions", "Missions.json");
        if (File.Exists(missions))
        {
            JsonObject definitions = JsonNode.Parse(File.ReadAllText(missions), documentOptions: new System.Text.Json.JsonDocumentOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true
            })!.AsObject();
            definitions.Remove("nascenceHive");
            definitions.Remove("nascenceTrial");
            Directory.CreateDirectory(Path.Combine(_overrideRoot, "Missions"));
            File.WriteAllText(Path.Combine(_overrideRoot, "Missions", "Missions.json"), definitions.ToJsonString());
        }
        _previousOverride = Environment.GetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName);
        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, _overrideRoot);
        _dungeons = new Lazy<DungeonRig>(() => new DungeonRig(), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    [ClassCleanup]
    public static void RemoveTheRuins()
    {
        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, _previousOverride);
        if (_overrideRoot != null && Directory.Exists(_overrideRoot))
            Directory.Delete(_overrideRoot, recursive: true);
    }

    static void WriteRuin(string door, uint generator, string step, int device, string? name = null, Action<JsonObject>? edit = null)
    {
        JsonObject file = JsonNode.Parse(File.ReadAllText(door))!.AsObject();
        file["Name"] = "Cama ruin " + step;
        file["Generator"] = generator;
        file["Quests"] = new JsonArray(step);
        JsonArray arrival = file["Arrival"]!["Position"]!.AsArray();
        file["Terminals"] = new JsonArray(new JsonObject
        {
            ["Hash"] = "SREO", ["Room"] = 7, ["Heading"] = new JsonArray(0, 0, 0, 1), ["Instance"] = device,
            ["Position"] = new JsonArray((float)arrival[0]! + 1f, (float)arrival[1]!, (float)arrival[2]! + 1f)
        });
        edit?.Invoke(file);
        File.WriteAllText(Path.Combine(_overrideRoot!, "Dungeons", "Static", (name ?? generator.ToString()) + ".json"), file.ToJsonString());
    }

    [TestMethod]
    public void TheIcyDoorOpensTheRuinOfTheStepHeldAndItsOwnDungeonOtherwise()
    {
        DungeonRig rig = D;
        Assert.IsTrue(rig.Catalog.TryGet((uint)IdentityType.ACGEntrance, IcyDoor, out StaticDungeonBlueprint own), string.Join("\n", rig.Catalog.Problems));
        Assert.IsTrue(rig.Catalog.TryGetByKey(RuinKey(KhadRuin), out StaticDungeonBlueprint khad), string.Join("\n", rig.Catalog.Problems));
        Assert.IsTrue(rig.Catalog.TryGetByKey(RuinKey(GmzoRuin), out StaticDungeonBlueprint gmzo), string.Join("\n", rig.Catalog.Problems));
        Assert.AreEqual(own.Entrance.Identity, khad.Entrance.Identity, "both ruins are behind An Icy Door");
        Assert.AreEqual((int)KhadRuin, khad.Layout.Entrance.Instance, "the ruin's building is live's generator");

        Player walker = rig.AddPlayer(4610001);
        Player khadHolder = rig.AddPlayer(4610002, "KHAD");
        Player gmzoHolder = rig.AddPlayer(4610003, "GMZO");
        var target = new Identity { Type = IdentityType.ACGEntrance, Instance = unchecked((int)IcyDoor) };
        var built = new List<int>();
        try
        {
            Assert.IsTrue(rig.Service.TryEnter(walker, target));
            Assert.IsTrue(rig.Service.TryEnter(khadHolder, target));
            Assert.IsTrue(rig.Service.TryEnter(gmzoHolder, target));
            int ownInstance = rig.Service.InstanceOf(own.Key);
            int khadInstance = rig.Service.InstanceOf(khad.Key);
            int gmzoInstance = rig.Service.InstanceOf(gmzo.Key);
            built.AddRange(new[] { ownInstance, khadInstance, gmzoInstance }.Where(id => id != 0));
            Assert.AreNotEqual(0, ownInstance, "without a Phase 3 step the door opens its own dungeon");
            Assert.AreNotEqual(0, khadInstance, "holding KHAD, the door opens KHAD's ruin");
            Assert.AreNotEqual(0, gmzoInstance, "holding GMZO, the door opens GMZO's ruin");
            Assert.AreEqual(3, built.Distinct().Count(), "three separate instances");
            StaticDungeonInstanceRow row = rig.Store.Load(khadInstance)!;
            Assert.AreEqual((uint)DungeonLayoutGenerator.BuildingIdentityType, row.EntranceType, "the ruin is recorded under its building, apart from the door's dungeon");
            Assert.AreEqual(KhadRuin, row.EntranceInstance);

            // The ruin is built with its device, under live's instance, and nothing takes it away.
            Assert.IsTrue(rig.Service.WaitForBuild(khadInstance, TimeSpan.FromMinutes(2)), "the ruin builds");
            Assert.IsTrue(rig.Manager.TryGetStaticDungeon(khadInstance, out StaticDungeonPlayfield ruin));
            Assert.AreSame(khad, ruin.Blueprint);
            Assert.IsTrue(ruin.GetRequiredService<DynelRegistry>().TryGet(new Identity { Type = IdentityType.Terminal, Instance = KhadDevice }, out Dynel? device),
                "the Source Extraction Calibration Device stands in the ruin under live's Terminal instance");
            Assert.IsInstanceOfType<WorldItem>(device);
            Assert.IsTrue(((WorldItem)device!).LowId is DeviceLowId or DeviceHighId, "the device is SREO's item");
            Assert.IsFalse(ruin.GetRequiredService<DynelRegistry>().TryGet(new Identity { Type = IdentityType.Terminal, Instance = GmzoDevice }, out _),
                "GMZO's device stands only in GMZO's ruin");

            // Once the ruin is live the KHAD holder is handed into it, at its arrival point.
            Thread.Sleep(800); // past the use cooldown
            Assert.IsTrue(rig.Service.TryEnter(khadHolder, target));
            Assert.AreSame(ruin, rig.Session(khadHolder).Transfers.Last().World);
            Assert.AreEqual(khad.Layout.Spawn, rig.Session(khadHolder).Transfers.Last().Position);

            // A login in the ruin after it reset comes back into GMZO's ruin (team request 181), not out at An Icy Door.
            Assert.IsTrue(rig.Service.WaitForBuild(gmzoInstance, TimeSpan.FromMinutes(2)));
            Assert.IsTrue(rig.Service.TryReset(gmzoInstance));
            Assert.IsTrue(rig.Service.TryGetOrCreateInstance(gmzo, out int afterReset));
            Assert.AreEqual(gmzoInstance, afterReset, "the ruin keeps its instance id across the reset");
            (Playfield login, Vector3? position, PlayfieldAdmission? admission) = rig.Service.ResolveLogin(afterReset);
            Assert.IsInstanceOfType<StaticDungeonPlayfield>(login);
            Assert.AreSame(gmzo, ((StaticDungeonPlayfield)login).Blueprint, "back in GMZO's ruin");
            Assert.AreEqual(gmzoInstance, login.Identity.Instance);
            Assert.IsNull(position, "the stored position stands");
            Assert.IsNull(admission);
        }
        finally
        {
            foreach (int id in built.Distinct())
            {
                rig.Service.WaitForBuild(id, TimeSpan.FromMinutes(2));
                rig.Service.TryReset(id);
                rig.Store.Delete(id);
                var released = Blank<StaticDungeonPlayfield>();
                Set(released, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = id });
                rig.Service.OnReleased(released);
            }
        }
    }

    [TestMethod]
    public void TheJournalNamesTheTunerTheDeviceAndTheRuinAndPointsAtItsDoor()
    {
        // Live's KHAD journal (QuestFullUpdate 16:25:58, team request 46): action 8, Identity04 MobHash CATU, Identity0C
        // Terminal 1500382306, Identity64 type 54014, WorldPos Playfield2:4321 with 100000/100000 and An Icy Door's exact
        // catalog position; IdentityB4 the ruin (ACGBuildingGeneratorData 14781372); the device in PairsC8 with 4, 2, 1.
        DungeonRig rig = D;
        foreach ((string step, uint generator, int device) in new[] { ("KHAD", KhadRuin, KhadDevice), ("GMZO", GmzoRuin, GmzoDevice) })
        {
            Player holder = rig.AddPlayer(4610100 + device % 97, step);
            Quest entry = rig.Session(holder).Sent.OfType<QuestFullUpdateMessage>()
                .SelectMany(update => update.Quests).Last(quest => quest.Identity.Instance == QuestJournal.JournalInstance(step));
            Assert.AreEqual(1, entry.Actions.Count, step + ": one action");
            QuestActionInfo action = entry.Actions[0];
            Assert.AreEqual(8, action.Type, step);
            Assert.AreEqual(IdentityType.MobHash, action.Identity04.Type, step + ": the tuner's hash");
            Assert.AreEqual(QuestJournal.FourCc("CATU"), action.Identity04.Instance, step);
            Assert.AreEqual(1128354901, action.Identity04.Instance, "CATU as live sent it");
            Assert.AreEqual(IdentityType.Terminal, action.Identity0C.Type, step + ": the device");
            Assert.AreEqual(device, action.Identity0C.Instance, step + ": the step's own device");
            Assert.AreEqual(0, action.Identity14.Instance);
            Assert.AreEqual(0, action.Identity1C.Instance);
            Assert.AreEqual(0xD2FE, (int)action.Identity64.Type, step);
            Assert.AreEqual(IdentityType.Playfield2, action.WorldPos.Playfield.Type, step + ": the waypoint is outdoors");
            Assert.AreEqual(Penumbra, action.WorldPos.Playfield.Instance, step);
            Assert.AreEqual(100000, action.WorldPos.X);
            Assert.AreEqual(100000, action.WorldPos.Z);
            Assert.AreEqual(rig.Door.LocalXBits, BitConverter.SingleToUInt32Bits(action.WorldPos.Offset.X), step + ": An Icy Door's exact x");
            Assert.AreEqual(rig.Door.LocalZBits, BitConverter.SingleToUInt32Bits(action.WorldPos.Offset.Z), step + ": An Icy Door's exact z");
            Assert.AreEqual(0x450FAB12u, BitConverter.SingleToUInt32Bits(action.WorldPos.Offset.X), "the x bits live sent");
            Assert.AreEqual(0x44564FCAu, BitConverter.SingleToUInt32Bits(action.WorldPos.Offset.Z), "the z bits live sent");
            Assert.AreEqual(0xC79F, (int)entry.IdentityB4.Type, step + ": the ruin");
            Assert.AreEqual((int)generator, entry.IdentityB4.Instance, step + ": the step's own ruin");
            CollectionAssert.AreEqual(new[] { 4, 2, 1 }, entry.PairsC8.Where(pair => pair.Key.Type == IdentityType.Terminal && pair.Key.Instance == device)
                .Select(pair => pair.Value).ToArray(), step + ": the device in PairsC8");
        }

        // A bound step with no ruin file loaded still names the tuner and its device, and sends no waypoint or ruin.
        Player xeek = rig.AddPlayer(4610200, "XEEK");
        Quest xeekEntry = rig.Session(xeek).Sent.OfType<QuestFullUpdateMessage>().SelectMany(update => update.Quests)
            .Last(quest => quest.Identity.Instance == QuestJournal.JournalInstance("XEEK"));
        Assert.AreEqual(XeekDevice, xeekEntry.Actions.Single().Identity0C.Instance);
        Assert.AreEqual(0, xeekEntry.Actions.Single().WorldPos.Playfield.Instance);
        Assert.AreEqual(0, xeekEntry.IdentityB4.Instance);
    }

    [TestMethod]
    public void AQuestRuinFileIsCheckedAndOneStepOpensOneRuin()
    {
        DungeonRig rig = D;
        string root = GameDataPaths.ResolveRuntimeRoot();
        string door = Path.Combine(root, "Dungeons", "Static", IcyDoor + ".json");
        string folder = Path.Combine(_overrideRoot!, "Dungeons", "Static");
        string[] bad = ["bad-generator", "bad-step", "bad-instance", "bad-shared"];
        try
        {
            WriteRuin(door, 1, "QQQA", 0x30000001, "bad-generator", file => file.Remove("Generator"));
            WriteRuin(door, 99000001, "KHAD", 0x30000002, "bad-step");
            WriteRuin(door, 99000002, "QQQB", 12345, "bad-instance");
            WriteRuin(door, 99000003, "QQQC", KhadDevice, "bad-shared");
            var result = rig.Catalog.Reload();
            string problems = string.Join("\n", result.Problems);
            Assert.IsTrue(result.Problems.Any(p => p.Contains("bad-generator", StringComparison.Ordinal) && p.Contains("needs its Generator", StringComparison.Ordinal)), problems);
            Assert.IsTrue(result.Problems.Any(p => p.Contains("bad-step", StringComparison.Ordinal) && p.Contains("already opens", StringComparison.Ordinal)), problems);
            Assert.IsTrue(result.Problems.Any(p => p.Contains("bad-instance", StringComparison.Ordinal) && p.Contains("Instance must be", StringComparison.Ordinal)), problems);
            Assert.IsTrue(result.Problems.Any(p => p.Contains("bad-shared", StringComparison.Ordinal) && p.Contains("already placed by", StringComparison.Ordinal)), problems);
            Assert.IsFalse(rig.Catalog.TryGetByKey(RuinKey(99000001), out _));
            Assert.IsFalse(rig.Catalog.TryGetByKey(RuinKey(99000003), out _));

            // KHAD still opens exactly its own ruin; nobody else's step does.
            var target = new Identity { Type = IdentityType.ACGEntrance, Instance = unchecked((int)IcyDoor) };
            Assert.IsTrue(rig.Catalog.TrySelect(target, step => step == "KHAD", out StaticDungeonBlueprint khad));
            Assert.AreEqual(RuinKey(KhadRuin), khad.Key);
            Assert.IsTrue(rig.Catalog.TrySelect(target, step => step == "XEEK", out StaticDungeonBlueprint other));
            Assert.AreEqual(new MissionPlacementIdentity((uint)IdentityType.ACGEntrance, IcyDoor), other.Key, "another step opens the door's own dungeon");
        }
        finally
        {
            foreach (string name in bad)
                File.Delete(Path.Combine(folder, name + ".json"));
            rig.Catalog.Reload();
        }
    }

    [TestMethod]
    public void TheTunerClosesEachStepOnlyOnItsOwnRuinsDeviceAndTheDeviceStays()
    {
        using var rig = new UseRig();
        WorldItem khadDevice = rig.PlaceDevice(KhadDevice);
        WorldItem xeekDevice = rig.PlaceDevice(XeekDevice);
        Identity tuner = rig.GiveTuner(rig.Player);
        rig.Give(rig.Player, "KHAD");

        rig.Use(rig.Player, tuner, xeekDevice);
        rig.Settle();
        Assert.IsTrue(rig.Quest(rig.Player, "KHAD").IsActive, "XEEK's device does not close KHAD");
        Assert.AreEqual(0, rig.Completions);
        Assert.IsTrue(rig.Log.Problems.Contains("no accepted item-on-target interaction", StringComparison.Ordinal), "the use is refused");
        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
        rig.Log.Reset();

        rig.Use(rig.Player, tuner, khadDevice);
        rig.Settle();
        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        Assert.AreEqual(QuestState.Completed, rig.Quest(rig.Player, "KHAD").State, "KHAD's device closes KHAD");
        Assert.IsTrue(rig.Quest(rig.Player, "XEEK").IsActive, "the journal moves on to XEEK");
        Assert.AreEqual(1, rig.Completions);
        Assert.IsTrue(rig.IsInWorld(khadDevice), "the device stays for every other holder");
        Assert.IsTrue(rig.Player.Inventory.TryGetUseItem(tuner, out _), "the tuner is not used up");

        rig.Use(rig.Player, tuner, khadDevice);
        rig.Settle();
        Assert.AreEqual(1, rig.Completions, "KHAD's device closes nothing more, and not XEEK");
        Assert.IsTrue(rig.Quest(rig.Player, "XEEK").IsActive);
        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
        rig.Log.Reset();

        rig.Use(rig.Player, tuner, xeekDevice);
        rig.Settle();
        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.AreEqual(QuestState.Completed, rig.Quest(rig.Player, "XEEK").State, "XEEK's own device closes XEEK");
        Assert.AreEqual(2, rig.Completions);
        Assert.IsTrue(rig.IsInWorld(khadDevice) && rig.IsInWorld(xeekDevice));
    }

    [TestMethod]
    public void TwoUsesOnOneTickCloseTheStepOnce()
    {
        using var rig = new UseRig();
        WorldItem khadDevice = rig.PlaceDevice(KhadDevice);
        Identity tuner = rig.GiveTuner(rig.Player);
        rig.Give(rig.Player, "KHAD");

        rig.OnTick(() =>
        {
            rig.Send(rig.Player, tuner, khadDevice);
            rig.Send(rig.Player, tuner, khadDevice);
        });
        rig.Settle();

        // The second use, once the step is closing, is refused; nothing fails.
        Assert.IsFalse(rig.Log.Problems.Contains("ERROR", StringComparison.Ordinal), rig.Log.Problems);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
        Assert.AreEqual(1, rig.Completions);
        Assert.AreEqual(1, rig.Journal(rig.Player).Count(quest => quest.QuestId == "XEEK"), "XEEK is given once");
    }

    [TestMethod]
    public void AnotherPlayersStepIsNotClosedByTheirUse()
    {
        using var rig = new UseRig();
        WorldItem khadDevice = rig.PlaceDevice(KhadDevice);
        Player other = rig.AddPlayer(4620002);
        Identity tuner = rig.GiveTuner(rig.Player);
        Identity otherTuner = rig.GiveTuner(other);
        rig.Give(rig.Player, "KHAD");
        rig.Give(other, "KHAD");

        rig.Use(rig.Player, tuner, khadDevice);
        rig.Settle();
        Assert.AreEqual(QuestState.Completed, rig.Quest(rig.Player, "KHAD").State);
        Assert.IsTrue(rig.Quest(other, "KHAD").IsActive, "one player's use closes nothing for another holder");

        rig.Use(other, otherTuner, khadDevice);
        rig.Settle();
        Assert.AreEqual(string.Empty, rig.Log.Problems);
        Assert.AreEqual(QuestState.Completed, rig.Quest(other, "KHAD").State, "the same device closes the second holder's step");
        Assert.AreEqual(2, rig.Completions);
        Assert.IsTrue(rig.IsInWorld(khadDevice));
    }

    // ---- Entering: the real catalog, service and manager over the runtime GameData, as StaticDungeonTests drive them.

    sealed class DungeonRig
    {
        internal readonly StaticDungeonCatalog Catalog;
        internal readonly PlayfieldManager Manager;
        internal readonly StaticDungeonService Service;
        internal readonly MemoryStore Store = new();
        readonly QuestService _quests;
        readonly Playfield _exterior = Blank<Playfield>();
        readonly Dictionary<Player, Session> _sessions = new();
        readonly MissionEntrancePlacement _door;

        internal DungeonRig()
        {
            var logger = new Logger();
            string root = GameDataPaths.ResolveRuntimeRoot();
            var data = new GameDataStore(logger);
            var templates = new ItemTemplateCatalog(data, logger);
            var builder = new Items();
            var ids = new Ids();
            // Static dungeons need the door styles and population presets, not the mission generator.
            var layouts = new DungeonLayoutGenerator(data, logger);
            MissionDestinationCatalog entrances = MissionDestinationCatalog.Load(root);
            Catalog = new StaticDungeonCatalog(data, entrances, layouts, templates, logger);
            if (!Catalog.TryGet((uint)IdentityType.ACGEntrance, IcyDoor, out _))
                Assert.Inconclusive("The runtime GameData at " + root + " loads no dungeon behind An Icy Door: " + string.Join("; ", Catalog.Problems));
            var questCatalog = new QuestCatalog(data, logger);
            if (!questCatalog.TryGet("KHAD", out QuestTemplate khad) || khad.Objective.WorldItemInstance != (uint)KhadDevice)
                Assert.Inconclusive("The runtime Quests.json has no KHAD bound to its device.");

            PlayfieldManager? manager = null;
            var lazy = new Lazy<PlayfieldManager>(() => manager ?? throw new InvalidOperationException("The manager is not built yet."));
            var persistence = new Persistence();
            var flush = new InventoryFlushService(lazy, persistence, logger);
            var actions = new InventoryActionService(persistence, flush, ids, logger);
            var minter = new HashItemMinter(data, templates, builder);
            _quests = new QuestService(questCatalog, new QuestStore(), builder, flush, logger);
            var service = new StaticDungeonService(Catalog, entrances, Store, ids, lazy, data, logger);
            manager = new PlayfieldManager(logger, new MessageRouter([], logger), new PlayerHydrator(builder, data), data, builder, minter,
                new StubInventoryRepository(), ids, new InventoryMoveService(logger, flush, actions), flush,
                new TradeService(logger, data, templates, minter, ids, flush, persistence), Blank<CharacterSnapshotService>(),
                new PlayfieldMetricsRegistry(), new TeamService(), templates, new Shops(), quests: _quests, staticDungeons: service);
            Manager = manager;
            Service = service;

            Assert.IsTrue(entrances.TryGetByIdentity((uint)IdentityType.ACGEntrance, IcyDoor, out _door));
            Set(_exterior, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = Penumbra });
            Set(_exterior, "_serviceProvider", new ServiceCollection().AddSingleton(_quests).AddSingleton<IGameData>(data).AddSingleton(Catalog)
                .BuildServiceProvider());
        }

        /// <summary>A player at An Icy Door, holding <paramref name="step"/> when given.</summary>
        internal Player AddPlayer(int id, string? step = null)
        {
            var session = new Session();
            var items = new Items();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), items) { FirstName = "Ruin" + id };
            player.Inventory.Apply(new CharacterHydrationResult(), id, items);
            player.Stats.Set(CharacterStat.Level, 180);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.QuestLog = new QuestLog();
            player.Session = session;
            session.BindPlayer(player);
            player.Playfield = _exterior;
            player.Position = new Vector3(_door.LocalX + 0.5f, _door.LocalY, _door.LocalZ + 0.5f);
            _sessions[player] = session;
            if (step != null)
            {
                Assert.IsTrue(_quests.TryAssignTemplate(player, step, out string given), given);
                Assert.IsTrue(_quests.GetLog(player).Quests.Values.Any(quest => quest.IsActive && quest.Template.Hash == step), "fixture: " + step + " is held");
            }
            return player;
        }

        internal Session Session(Player player) => _sessions[player];

        internal MissionEntrancePlacement Door => _door;
    }

    /// <summary>The instance table in memory, with the real table's unique keys.</summary>
    sealed class MemoryStore : IStaticDungeonInstanceStore
    {
        readonly Dictionary<int, StaticDungeonInstanceRow> _rows = new();

        public StaticDungeonInstanceRow? Find(uint entranceType, uint entranceInstance, int ownerKind, int ownerId)
        {
            lock (_rows)
                return _rows.Values.FirstOrDefault(row => row.EntranceType == entranceType && row.EntranceInstance == entranceInstance
                    && row.OwnerKind == ownerKind && row.OwnerId == ownerId);
        }

        public StaticDungeonInstanceRow? Load(int playfieldId)
        {
            lock (_rows)
                return _rows.TryGetValue(playfieldId, out StaticDungeonInstanceRow? row) ? row : null;
        }

        public bool TryInsert(StaticDungeonInstanceRow row)
        {
            lock (_rows)
            {
                if (_rows.ContainsKey(row.PlayfieldId) || Find(row.EntranceType, row.EntranceInstance, row.OwnerKind, row.OwnerId) != null)
                    return false;
                _rows[row.PlayfieldId] = row;
                return true;
            }
        }

        public void Delete(int playfieldId)
        {
            lock (_rows)
                _rows.Remove(playfieldId);
        }
    }

    sealed class Shops : IShopDao
    {
        public IList<ShopVendorData> ListForPlayfield(int playfieldId) => [];
    }

    /// <summary>Every call throws: entering and building a ruin reaches no item rows.</summary>
    sealed class StubInventoryRepository : IInventoryRepository
    {
        public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => throw new NotSupportedException();
        public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => throw new NotSupportedException();
        public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => throw new NotSupportedException();
        public int LeaseInstanceIdBlock(int count) => throw new NotSupportedException();
        public ItemInstanceRecord Insert(ItemInstanceRecord item) => throw new NotSupportedException();
        public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement) => throw new NotSupportedException();
        public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) => throw new NotSupportedException();
        public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates) => throw new NotSupportedException();
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 600000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }

    // ---- Using the tuner: the GenericCmd UseItemOnItem the client sends, through the real handler and quest service.

    sealed class UseRig : IDisposable
    {
        internal readonly Player Player;
        internal readonly Logger Log = new();
        internal readonly QuestService Quests;
        internal int Completions;
        readonly Playfield _world = Blank<Playfield>();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly DynelRegistry _registry = new();
        readonly PlayfieldLocality _locality;
        readonly Dictionary<int, Player> _players = new();
        readonly Dictionary<Player, Session> _sessions = new();
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly GenericCmdMessageHandler _handler;
        int _nextSlot = 64;
        const int PlayfieldId = 4622;
        static readonly Vector3 Here = new(157.5f, 52.01f, 261.6f);

        internal UseRig()
        {
            string root = GameDataPaths.ResolveRuntimeRoot();
            var data = new GameDataStore(Log, null, root);
            var catalog = new QuestCatalog(data, Log);
            if (!catalog.TryGet("KHAD", out QuestTemplate khad) || khad.Objective.WorldItemInstance != (uint)KhadDevice
                || !catalog.TryGet("XEEK", out QuestTemplate xeek) || xeek.Objective.WorldItemInstance != (uint)XeekDevice)
            {
                Assert.Inconclusive("The runtime Quests.json at " + root + " has no KHAD/XEEK bound to their devices.");
                return;
            }

            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", _players);
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [PlayfieldId] = _world });
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = PlayfieldId });
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_inbound", new PlayfieldInboundQueue());
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", Log);
            Set(_world, "_playfieldManager", _manager);
            _locality = new PlayfieldLocality(PlayfieldId, null);

            _flush = new InventoryFlushService(id => _players.GetValueOrDefault(id), () => _players.Values.ToArray(), new Persistence(), Log);
            Quests = new QuestService(catalog, new QuestStore(), _items, _flush, Log, () => DateTime.UtcNow, MissionDao(),
                // A step's credit reward saves the stats with the online checkpoint: stored.
                new CharacterSnapshotService(Fake<ICharacterRepository>((method, _) => method.Name == nameof(ICharacterRepository.SaveOnlineCheckpoint)
                    ? true : throw new AssertFailedException("Unexpected character call " + method.Name)), Fake<IStatRepository>(), Log));
            _services = new ServiceCollection().AddSingleton(_registry).AddSingleton(_locality).AddSingleton<IGameData>(data)
                .AddSingleton(Quests).AddSingleton(new WorldSimulationAccess()).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);
            _handler = new GenericCmdMessageHandler(new StubInventoryRepository(), _items);

            Player = AddPlayer(4620001);
            Log.Reset();
        }

        internal Player AddPlayer(int id)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Log, _items) { FirstName = "Tuner" + id };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.Level, 180);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.QuestLog = new QuestLog();
            player.EnterOnline(session);
            session.BindPlayer(player);
            player.Playfield = _world;
            player.Position = new Vector3(Here.x + 1f, Here.y, Here.z);
            _registry.Register(player);
            _players[id] = player;
            _sessions[player] = session;
            OnTick(() =>
            {
                _locality.RegisterDynel(player);
                _locality.ActivatePlayerVisibility(player);
            });
            return player;
        }

        /// <summary>A Source Extraction Calibration Device under <paramref name="instance"/>, as a ruin places it.</summary>
        internal WorldItem PlaceDevice(int instance)
        {
            var device = new WorldItem(new Identity { Type = IdentityType.Terminal, Instance = instance },
                _items.CreateTemplate(DeviceLowId, DeviceHighId, 1), DeviceLowId, DeviceHighId, 1)
            {
                Playfield = _world, Position = Here, SpawnSource = SpawnSource.ContentPlacement
            };
            OnTick(() =>
            {
                Assert.IsTrue(_registry.TryRegister(device));
                _locality.RegisterDynel(device);
            });
            return device;
        }

        /// <summary>A Calibration Tuner in the player's main inventory; returns its slot.</summary>
        internal Identity GiveTuner(Player player)
        {
            int slot = _nextSlot++;
            Item tuner = _items.CreateWithNewInstance(TunerLowId, TunerHighId, 1, ItemSource.Loot);
            OnTick(() => Assert.IsTrue(player.Inventory.Inventory.Add(slot, tuner)));
            return new Identity { Type = IdentityType.Inventory, Instance = slot };
        }

        internal void Give(Player player, string hash)
            => OnTick(() => Assert.IsTrue(Quests.TryAssignTemplate(player, hash, out string given), given));

        /// <summary>The client's GenericCmd UseItemOnItem with the tuner on the device, on the playfield's tick.</summary>
        internal void Use(Player player, Identity tuner, WorldItem device) => OnTick(() => Send(player, tuner, device));

        internal void Send(Player player, Identity tuner, WorldItem device)
            => _handler.Handle(new GenericCmdMessage
            {
                Identity = player.Identity, Action = GenericCmdAction.UseItemOnItem, Count = 1, User = player.Identity,
                Source = tuner, Target = device.Identity
            }, _sessions[player]);

        internal PlayerQuest Quest(Player player, string hash)
            => Quests.GetLog(player).Quests.Values.Single(quest => quest.QuestId == hash);

        internal IEnumerable<PlayerQuest> Journal(Player player) => Quests.GetLog(player).Quests.Values;

        internal bool IsInWorld(WorldItem item) => _registry.TryGet(item.Identity, out Dynel? registered) && ReferenceEquals(registered, item);

        /// <summary>Lets every queued quest transaction run, then its result apply on the playfield's tick.</summary>
        internal void Settle()
        {
            foreach (Player player in _players.Values)
                _flush.HardFlush(player);
            OnTick(() => ((PlayfieldInboundQueue)Get(_world, "_inbound")).Drain(null!, null!, _world));
        }

        internal void OnTick(Action work)
        {
            lock ((Lock)Get(_world, "_tickSync"))
                work();
        }

        /// <summary>Runs every transaction against a store that holds each player's quests as the tick shows them.</summary>
        IMissionDao MissionDao()
        {
            CharacterQuestCompletionSnapshotData Stored(int characterId, string questId)
            {
                PlayerQuest quest = Quests.GetLog(_players[characterId]).Quests.Values.Single(held => held.QuestId == questId);
                return new CharacterQuestCompletionSnapshotData
                {
                    CharacterId = characterId, QuestId = questId, Source = (int)quest.Source,
                    AssignedAtUtcTicks = quest.AssignedAtUtc.Ticks, AcgBuildingGeneratorJson = quest.AcgBuildingGeneratorJson!
                };
            }

            ICompletionTransaction Transaction(int characterId) => Fake<ICompletionTransaction>((method, args) => method.Name switch
            {
                "get_CharacterId" => characterId,
                nameof(ICharacterQuestCompletionTransaction.ReadCharacterQuest) => Stored(characterId, (string)args![0]!),
                nameof(ICharacterQuestCompletionTransaction.TryEarnCharacterQuest) => new CharacterQuestCompletionResult
                {
                    Status = CharacterQuestCompletionStatus.Earned, Quest = Stored(characterId, ((CharacterQuestEarnRequest)args![0]!).QuestId)
                },
                nameof(ICharacterQuestCompletionTransaction.TryCompleteCharacterQuest) => Complete(),
                _ => throw new AssertFailedException("Unexpected mission transaction call " + method.Name)
            });
            CharacterQuestCompletionResult Complete()
            {
                Interlocked.Increment(ref Completions);
                return new CharacterQuestCompletionResult { Status = CharacterQuestCompletionStatus.Applied };
            }
            return Fake<IMissionDao>((method, args) =>
            {
                if (method.Name != nameof(IMissionDao.Execute))
                    throw new AssertFailedException("Unexpected mission DAO call " + method.Name);
                try
                {
                    return ((Delegate)args![^1]!).DynamicInvoke(Transaction((int)args[0]!));
                }
                catch (TargetInvocationException failure) when (failure.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure.InnerException).Throw();
                    throw;
                }
            });
        }

        public void Dispose()
        {
            _flush.Dispose();
            _services.Dispose();
        }
    }

    sealed class QuestStore : ICharacterQuestStore
    {
        public bool TryAssignDungeonQuest(int ownerId, GeneratedQuestRow quest, CharacterQuestRow characterRow,
            QuestDungeonKeyItemRow key, QuestDungeonKeyItemRow? sourceItem) => throw new AssertFailedException("No dungeon mission here.");
        public IList<CharacterQuestRow> Load(int characterId) => [];
        public IList<GeneratedQuestRow> LoadGeneratedFor(int characterId) => [];
        public GeneratedQuestRow? LoadGenerated(string questId) => null;
        public void Save(CharacterQuestRow row) { }
        public void SaveGenerated(GeneratedQuestRow row) { }
        public bool TryAcceptOfferQuest(int ownerId, int offerType, int offerInstance, GeneratedQuestRow quest,
            CharacterQuestRow characterRow, QuestDungeonKeyItemRow key, long nowUtcTicks) => throw new AssertFailedException("No terminal offer here.");
        public string? TryAddDuplicateKey(int sourceKeyInstanceId, QuestDungeonKeyItemRow copy, int maxKeys, long nowUtcTicks) => null;
        public IDictionary<int, string> LoadKeyQuests(IReadOnlyCollection<int> keyInstanceIds) => new Dictionary<int, string>();
        public IList<RetiredDungeonKey> EndQuestKeys(string questId) => [];
        public IList<int> RetireUnlinkedKeys(IReadOnlyCollection<int> keyInstanceIds, int keyLowId) => [];
        public int RetireDeadKeysForCharacter(int characterId, int keyLowId, IReadOnlyCollection<int> ownedContainerTypes, int bagContainerType) => 0;
        public IList<string> LoadExpiredQuestsWithKeys(long nowUtcTicks, int limit) => [];
        public int PurgeEndedGeneratedQuests(long cutoffUtcTicks, int limit) => 0;
        public void CloseCharacterQuests(string questId, int state, long nowUtcTicks) { }
    }

    sealed class Logger : IZoneLogger
    {
        readonly object _sync = new();
        string _problems = string.Empty;

        internal string Problems { get { lock (_sync) return _problems; } }

        internal void Reset()
        {
            lock (_sync)
                _problems = string.Empty;
        }

        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { lock (_sync) _problems += "WARN " + message + Environment.NewLine; }
        public void Error(string message) { lock (_sync) _problems += "ERROR " + message + Environment.NewLine; }
        public void Error(Exception exception, string message) { lock (_sync) _problems += "ERROR " + message + " " + exception + Environment.NewLine; }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        internal readonly List<MessageBody> Sent = [];
        internal readonly List<(Playfield World, Vector3 Position)> Transfers = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) { Transfers.Add((destination, landing)); return true; }
        public bool TransferToPlayfield(Playfield destination, Vector3 landing, AORebirth.Core.Vector.Quaternion heading) => TransferToPlayfield(destination, landing);
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    /// <summary>Accepts every write: these tests are about what the tick decides, not what is stored.</summary>
    sealed class Persistence : ICharacterCoalesceCommit, IInventoryMutationPersistence, ITradePersistence
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }
        public void Persist(InventoryMutationBatch batch) { }
        public void Persist(TradePersistenceBatch batch) { }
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
            item.AssignInstanceId(Interlocked.Increment(ref _next));
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    /// <summary>The transaction the quest completion code casts the mission DAO's transaction to.</summary>
    public interface ICompletionTransaction : IMissionDaoTransaction, ICharacterQuestCompletionTransaction
    {
    }

    /// <summary>An interface stub: every call goes to <see cref="Handler"/>, or fails the test when there is none.</summary>
    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler != null ? Handler(targetMethod!, args) : throw new AssertFailedException("Unexpected call " + targetMethod!.Name);
    }

    static T Fake<T>(Func<MethodInfo, object?[]?, object?>? handler = null) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static object Get(object target, string name) => Field(target.GetType(), name).GetValue(target)!;

    static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

    static FieldInfo Field(Type type, string name)
    {
        for (Type? at = type; at != null; at = at.BaseType)
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is FieldInfo field)
                return field;
        throw new MissingFieldException(type.Name, name);
    }
}
