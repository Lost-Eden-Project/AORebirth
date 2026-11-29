namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using AORebirth.Core.GameData;
using AORebirth.Modules.Content;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Pets;
using ZoneEngine_New.Core.Quests.Dungeons;
using ZoneEngine_New.Core.WorldSimulation;

/// <summary>
/// Staff edit GameData on a live zone and reload it (website, DevelopmentModule .gamedata pull, debug MCP). Each reload
/// here must reach the next player who uses the data, and must never hurt a player who is online when it runs: a
/// broken file keeps what the zone had (a shop does not empty, a level does not lose its XP row, a teleport does not
/// lose its landing), and a tick reading a table while a reload runs sees the old table or the new one, never a
/// half-built one.
/// </summary>
[TestClass]
public sealed class GameDataHotReloadTests
{
    string _root = string.Empty;

    [TestInitialize]
    public void CreateRoot()
    {
        _root = Path.Combine(Path.GetTempPath(), "aor-hotreload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, GameDataPaths.PlayfieldsFolderName));
    }

    [TestCleanup]
    public void DeleteRoot()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [TestMethod]
    public void AnXpReloadReachesTheNextLevelUpAndABrokenFileKeepsEveryLevel()
    {
        WriteXp(nextLevelXp: 100, levels: 3);
        GameDataStore store = Store();
        Assert.IsTrue(store.TryGetXpLevel(3, out XpLevelEntry before));
        Assert.AreEqual(100, before.NextLevelXp);

        WriteXp(nextLevelXp: 250, levels: 3);
        GameDataReloadResult reloaded = store.ReloadXpLevels();
        Assert.IsTrue(reloaded.Ok, string.Join("; ", reloaded.Problems));
        Assert.IsTrue(store.TryGetXpLevel(3, out XpLevelEntry after));
        Assert.AreEqual(250, after.NextLevelXp);
        Assert.AreEqual(500, after.FloorXp, "the cumulative floor is rebuilt from the new rows");

        Write(GameDataPaths.XpFileName, "{ \"1\": { \"NextLevelXp\": ");
        GameDataReloadResult broken = store.ReloadXpLevels();
        Assert.IsFalse(broken.Ok);
        Assert.AreNotEqual(0, broken.Problems.Count, "a refused reload says why");
        for (int level = 1; level <= 3; level++)
            Assert.IsTrue(store.TryGetXpLevel(level, out _), "level " + level + " lost its row to a broken file");
        Assert.IsTrue(store.TryGetXpLevel(3, out XpLevelEntry kept));
        Assert.AreEqual(250, kept.NextLevelXp);
    }

    [TestMethod]
    public void ALevelLookupOnATickNeverMissesWhileXpReloads()
    {
        WriteXp(nextLevelXp: 100, levels: 220);
        GameDataStore store = Store();
        using var stop = new CancellationTokenSource();
        int misses = 0;
        Task reader = Task.Run(() =>
        {
            var random = new Random(7);
            while (!stop.IsCancellationRequested)
            {
                if (!store.TryGetXpLevel(random.Next(1, 221), out XpLevelEntry entry) || entry.NextLevelXp <= 0)
                    Interlocked.Increment(ref misses);
            }
        });

        for (int i = 0; i < 40; i++)
        {
            WriteXp(nextLevelXp: 100 + i, levels: 220);
            Assert.IsTrue(store.ReloadXpLevels().Ok);
        }

        stop.Cancel();
        reader.Wait(TimeSpan.FromSeconds(30));
        Assert.AreEqual(0, misses, "a level lookup saw a half-built XP table");
    }

    [TestMethod]
    public void ShopsMonsterWeaponsAndBodiesSwapWholeAndKeepTheirDataOnABrokenFile()
    {
        Write(GameDataPaths.VendingMachinesFileName, "{ \"9001\": { \"Inventory\": [] } }");
        Write(GameDataPaths.MonsterWeaponsFileName, "{ \"ABCD\": [ 1, 2 ] }");
        Write(GameDataPaths.MonsterDataFileName, "[ { \"MonsterData\": 50, \"CatMesh\": 7, \"CharRadius\": 3, \"Mass\": 9 } ]");
        GameDataStore store = Store();
        Assert.IsTrue(store.TryGetVendingMachine(9001, out _));
        Assert.IsTrue(store.TryGetMonsterWeapon("ABCD", out int[] weapons) && weapons.Length == 2);
        Assert.IsTrue(store.TryGetCatMesh(50, out int mesh) && mesh == 7);

        Write(GameDataPaths.VendingMachinesFileName, "{ \"9002\": { \"Inventory\": [] } }");
        Write(GameDataPaths.MonsterWeaponsFileName, "{ \"WXYZ\": [ 3 ] }");
        Write(GameDataPaths.MonsterDataFileName, "[ { \"MonsterData\": 51, \"CatMesh\": 8, \"CharRadius\": 4 } ]");
        Assert.IsTrue(store.ReloadVendingMachines().Ok);
        Assert.IsTrue(store.ReloadMonsterWeapons().Ok);
        Assert.IsTrue(store.ReloadMonsterData().Ok);
        Assert.IsFalse(store.TryGetVendingMachine(9001, out _), "the old machine is gone, not merged");
        Assert.IsTrue(store.TryGetVendingMachine(9002, out _));
        Assert.IsFalse(store.TryGetMonsterWeapon("ABCD", out _));
        Assert.IsTrue(store.TryGetMonsterWeapon("WXYZ", out _));
        Assert.IsFalse(store.TryGetCatMesh(50, out _));
        Assert.IsTrue(store.TryGetCatMeshCharRadius(8, out int radius) && radius == 4, "the derived mesh index is rebuilt too");

        foreach (string file in new[] { GameDataPaths.VendingMachinesFileName, GameDataPaths.MonsterWeaponsFileName, GameDataPaths.MonsterDataFileName })
            Write(file, "not json");
        Assert.IsFalse(store.ReloadVendingMachines().Ok);
        Assert.IsFalse(store.ReloadMonsterWeapons().Ok);
        Assert.IsFalse(store.ReloadMonsterData().Ok);
        Assert.IsTrue(store.TryGetVendingMachine(9002, out _), "a broken file emptied a shop");
        Assert.IsTrue(store.TryGetMonsterWeapon("WXYZ", out _));
        Assert.IsTrue(store.TryGetCatMesh(51, out _));

        File.Delete(Path.Combine(_root, GameDataPaths.VendingMachinesFileName));
        Assert.IsFalse(store.ReloadVendingMachines().Ok);
        Assert.IsTrue(store.TryGetVendingMachine(9002, out _), "a missing file emptied a shop");
    }

    [TestMethod]
    public void ARespawnReloadRefusesAnUnusableStartLocation()
    {
        Write(GameDataPaths.NewCharacterFileName, "{ \"StartLocation\": { \"Playfield\": 4582, \"X\": 1, \"Y\": 2, \"Z\": 3 } }");
        GameDataStore store = Store();
        RespawnContentCatalog before = store.RespawnContent;

        Write(GameDataPaths.NewCharacterFileName, "{ \"StartLocation\": { \"Playfield\": 0, \"X\": 1, \"Y\": 2, \"Z\": 3 } }");
        GameDataReloadResult refused = store.ReloadRespawnContent();
        Assert.IsFalse(refused.Ok);
        Assert.AreSame(before, store.RespawnContent, "a new character would have been sent to playfield 0");

        Write(GameDataPaths.NewCharacterFileName, "{ \"StartLocation\": { \"Playfield\": 4583, \"X\": 1, \"Y\": 2, \"Z\": 3 } }");
        Assert.IsTrue(store.ReloadRespawnContent().Ok);
        Assert.AreNotSame(before, store.RespawnContent);
    }

    [TestMethod]
    public void AnOrganizationsReloadNeverTurnsOrganizationsOff()
    {
        string? source = PrivateGameData(GameDataPaths.OrganizationsFileName, GameDataPaths.GoverningFormsFileName);
        Copy(source, GameDataPaths.OrganizationsFileName);
        Copy(source, GameDataPaths.GoverningFormsFileName);
        GameDataStore store = Store();
        Assert.IsTrue(store.Organizations.Enabled, store.Organizations.DisabledReason);

        Write(GameDataPaths.GoverningFormsFileName, "{ broken");
        Assert.IsFalse(store.ReloadOrganizations().Ok);
        Assert.IsTrue(store.Organizations.Enabled, "a broken GoverningForms.json disabled every organization");

        File.Delete(Path.Combine(_root, GameDataPaths.OrganizationsFileName));
        Assert.IsFalse(store.ReloadOrganizations().Ok);
        Assert.IsTrue(store.Organizations.Enabled, "a missing Organizations.json disabled every organization");
    }

    [TestMethod]
    public void APetTypeReloadReachesTheNextSummonAndABrokenFileKeepsIt()
    {
        Write(PetTypeCatalog.FileName, "{ \"Types\": { \"PTAA\": 2 } }");
        Assert.AreEqual(2, PetTypeCatalog.For(_root).TypeOf("PTAA"));

        Write(PetTypeCatalog.FileName, "{ \"Types\": { \"PTAA\": 3 } }");
        Assert.IsTrue(PetTypeCatalog.Reload(_root).Ok);
        Assert.AreEqual(3, PetTypeCatalog.For(_root).TypeOf("PTAA"));

        Write(PetTypeCatalog.FileName, "{ \"Types\": ");
        Assert.IsFalse(PetTypeCatalog.Reload(_root).Ok);
        Assert.AreEqual(3, PetTypeCatalog.For(_root).TypeOf("PTAA"), "a broken file changed what a pet summons as");
    }

    [TestMethod]
    public void AnArMultiplierReloadReachesTheNextHitAndABrokenFileKeepsIt()
    {
        Write(ArMultiplierTable.FileName,
            "{ \"SoftCap\": { \"Ar\": 1000, \"Multiplier\": 3.5, \"ArPerPoint\": 400 }, \"FallbackGainPer400\": 1.0 }");
        Assert.AreEqual(4.5, ArMultiplierTable.For(_root, null, 1400), 1e-9);

        Write(ArMultiplierTable.FileName,
            "{ \"SoftCap\": { \"Ar\": 1000, \"Multiplier\": 3.5, \"ArPerPoint\": 400 }, \"FallbackGainPer400\": 2.0 }");
        Assert.IsTrue(ArMultiplierTable.Reload(_root).Ok);
        Assert.AreEqual(5.5, ArMultiplierTable.For(_root, null, 1400), 1e-9);

        Write(ArMultiplierTable.FileName, "{ \"SoftCap\": { \"Ar\": -1, \"Multiplier\": 3.5, \"ArPerPoint\": 400 } }");
        Assert.IsFalse(ArMultiplierTable.Reload(_root).Ok);
        Assert.AreEqual(5.5, ArMultiplierTable.For(_root, null, 1400), 1e-9, "an invalid file changed every hit's damage");
    }

    [TestMethod]
    public void ASpecialAttackFileThatDoesNotParseAtFirstUseStillLetsTheAttackLand()
    {
        Write(StealthMultiplierTable.FileName, "{ \"Rows\": [");
        Assert.AreEqual(1, StealthMultiplierTable.Roll(_root, 500), "a broken file threw on the attacker's tick");

        Write(StealthMultiplierTable.FileName, "{ \"Rows\": [ { \"Skill\": 1, \"Weights\": [ 0, 1 ] } ] }");
        Assert.IsTrue(StealthMultiplierTable.Reload(_root).Ok);
        Assert.AreEqual(2, StealthMultiplierTable.Roll(_root, 500));
    }

    [TestMethod]
    public void ALoginCatalogReloadReachesTheNextLoginAndOnlinePlayersKeepTheirs()
    {
        string next = "first";
        var catalog = new ReloadableRuntimeCatalog<string>(_ => "first", _ => next, _ => 1);
        string online = catalog.Current;

        next = "second";
        Assert.IsTrue(catalog.Reload(_root, "Test", "Test.json").Ok);
        Assert.AreEqual("second", catalog.Current, "the next login takes the new catalog");
        Assert.AreEqual("first", online, "an online player's catalog changed under them");

        var failing = new ReloadableRuntimeCatalog<string>(_ => "first", _ => throw new InvalidDataException("bad"), _ => 1);
        string held = failing.Current;
        GameDataReloadResult refused = failing.Reload(_root, "Test", "Test.json");
        Assert.IsFalse(refused.Ok);
        Assert.AreSame(held, failing.Current);
    }

    [TestMethod]
    public void ATeleportRouteReloadReachesTheNextTeleportAndAConflictKeepsTheRoutes()
    {
        const string door = "\"Playfield\": 100, \"Type\": \"Door\", \"Instance\": \"C0000064\", \"DestinationPlayfield\": 200";
        Write(GameDataPaths.TeleportRoutesFileName, "{ \"Routes\": [ { " + door + ", \"X\": 1, \"Y\": 2, \"Z\": 3 } ] }");
        TeleportDestinationCatalog routes = TeleportDestinationCatalog.Load(_root, new Logger());
        Assert.IsTrue(routes.TryGetLanding(100, (int)LostEden.Protocol.GameData.IdentityType.Door, 0xC0000064, out _,
            out var landing, out _));
        Assert.AreEqual(1.0, landing.x, 1e-6);

        Write(GameDataPaths.TeleportRoutesFileName, "{ \"Routes\": [ { " + door + ", \"X\": 5, \"Y\": 2, \"Z\": 3 } ] }");
        Assert.IsTrue(routes.Reload(_root).Ok);
        Assert.IsTrue(routes.TryGetLanding(100, (int)LostEden.Protocol.GameData.IdentityType.Door, 0xC0000064, out _,
            out landing, out _));
        Assert.AreEqual(5.0, landing.x, 1e-6);

        Write(GameDataPaths.TeleportRoutesFileName, "{ \"Routes\": [ { " + door + ", \"X\": 6, \"Y\": 2, \"Z\": 3 }, { "
            + door + ", \"X\": 7, \"Y\": 2, \"Z\": 3 } ] }");
        Assert.IsFalse(routes.Reload(_root).Ok);
        Assert.IsTrue(routes.TryGetLanding(100, (int)LostEden.Protocol.GameData.IdentityType.Door, 0xC0000064, out _,
            out landing, out _), "a conflicting file dropped the landing");
        Assert.AreEqual(5.0, landing.x, 1e-6);
    }

    [TestMethod]
    public void AMissionPolicyReloadReachesTheNextAcceptanceAndABrokenFileKeepsMissionsAvailable()
    {
        string? source = PrivateGameData(DungeonLayoutGenerator.GenerationFileName, GameDataPaths.ItemTemplatesFileName);
        Copy(source, GameDataPaths.ItemTemplatesFileName);
        JsonNode policy = JsonNode.Parse(File.ReadAllText(Path.Combine(source!, DungeonLayoutGenerator.GenerationFileName)))!;
        Write(DungeonLayoutGenerator.GenerationFileName, policy.ToJsonString());
        GameDataStore store = Store();
        var generator = new DungeonLayoutGenerator(store, new Logger());
        int lifetime = generator.AcceptedLifetimeSeconds;
        Assert.IsTrue(lifetime > 0, "the private DungeonGeneration.json did not load");

        string lifetimeKey = policy.AsObject().Select(property => property.Key)
            .First(key => string.Equals(key, "AcceptedLifetimeSeconds", StringComparison.OrdinalIgnoreCase));
        policy[lifetimeKey] = lifetime + 60;
        Write(DungeonLayoutGenerator.GenerationFileName, policy.ToJsonString());
        GameDataReloadResult reloaded = generator.ReloadGeneration();
        Assert.IsTrue(reloaded.Ok, string.Join("; ", reloaded.Problems));
        Assert.AreEqual(lifetime + 60, generator.AcceptedLifetimeSeconds);

        Write(DungeonLayoutGenerator.GenerationFileName, "{ \"AcceptedLifetimeSeconds\": 0 }");
        Assert.IsFalse(generator.ReloadGeneration().Ok);
        Assert.AreEqual(lifetime + 60, generator.AcceptedLifetimeSeconds, "a broken policy stopped mission acceptance");
    }

    [TestMethod]
    public void AMissionDestinationReloadKeepsTheEntrancesOnABrokenFile()
    {
        string? source = PrivateGameData(MissionDestinationSource.RelativePath);
        Copy(source, MissionDestinationSource.RelativePath);
        var destinations = new MissionDestinationSource(_root);
        int count = destinations.Current.Count;
        Assert.IsTrue(count > 0);

        Write(MissionDestinationSource.RelativePath, "{ \"SchemaVersion\": 2 ");
        Assert.IsFalse(destinations.Reload().Ok);
        Assert.AreEqual(count, destinations.Current.Count, "a broken file lost every mission entrance");

        Copy(source, MissionDestinationSource.RelativePath);
        Assert.IsTrue(destinations.Reload().Ok);
    }

    [TestMethod]
    public void EveryNewReloadHasItsOwnNameAndRunsThroughTheRegistry()
    {
        GameDataStore store = Store();
        var noKillXp = new NoKillXpFamilyCatalog(_root, []);
        var generator = new DungeonLayoutGenerator(store, new Logger());
        IReadOnlyList<GameDataFileReload> reloads = GameDataFileReload.All(store, noKillXp, generator);
        string[] names = reloads.Select(reload => reload.Name).ToArray();
        CollectionAssert.AllItemsAreUnique(names);
        foreach (string expected in new[] { "MonsterWeapons", "VendingMachines", "MonsterData", "Xp", "AlienXp", "Respawn",
                     "ComboNames", "Organizations", "SpawnExclusions", "PetTypes", "PetReplies", "WaterExits", "ArMultipliers",
                     "SpecialAttackMultipliers", "ItemBehavior", "Skills", "Perks", "PerkActions", "Research",
                     "DungeonDoorStyles", "DungeonGeneration", "TeamLevelEligibility" })
            CollectionAssert.Contains(names, expected);

        // The existing catalogs beside them: a clash would stop the zone at startup.
        var registry = new GameDataReloadRegistry(
            [new MonsterCombatRulesReload(store), new NpcTemplatesReload(store), new NoKillXpFamiliesReload(noKillXp),
             new MissionsReload(generator), new DungeonsReload(generator), new DungeonEntrancesReload(generator)],
            null, reloads);
        foreach (string name in names)
        {
            if (name is "ItemBehavior" or "Skills" or "Perks" or "PerkActions" or "Research" or "TeamLevelEligibility")
                continue; // process-wide catalogs: an empty test root would swap them for every other test.
            GameDataReloadResult result = registry.Reload(name);
            Assert.AreEqual(name, result.Name);
        }
    }

    GameDataStore Store() => new(new Logger(), null, _root);

    void WriteXp(int nextLevelXp, int levels)
    {
        var json = new StringBuilder("{ \"NoKillXpFamilies\": [], ");
        for (int level = 1; level <= levels; level++)
            json.Append('"').Append(level).Append("\": { \"KillAward\": 1, \"NextLevelXp\": ").Append(nextLevelXp)
                .Append(", \"XPKillRange\": 5 }").Append(level < levels ? ", " : " ");
        Write(GameDataPaths.XpFileName, json.Append('}').ToString());
    }

    void Write(string relativePath, string text)
    {
        string path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Write then move, as the DevelopmentModule does, so a reader never sees a half-written file.
        string temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }

    void Copy(string? sourceRoot, string relativePath)
        => Write(relativePath, File.ReadAllText(Path.Combine(sourceRoot!, relativePath)));

    static string? PrivateGameData(params string[] relativePaths)
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || relativePaths.Any(path => !File.Exists(Path.Combine(root, path))))
            Assert.Inconclusive("Needs the private GameData (" + GameDataPaths.EnvironmentVariableName + ") with "
                + string.Join(", ", relativePaths) + ".");
        return root;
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
}
