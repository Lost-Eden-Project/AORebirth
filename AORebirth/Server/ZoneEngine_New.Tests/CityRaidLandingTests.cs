namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Modules.Content;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Cities;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Inventory.Dat;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.NpcScripts;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Playfield = ZoneEngine_New.Core.Playfield.Playfield;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// An alien raid's waves land where CityRaidLandings.json says for the raided controller, else where the raid script
/// says, and the file applies to the next raid when reloaded through the zone's GameData reload (as a module does).
/// </summary>
[TestClass]
public sealed class CityRaidLandingTests
{
    const int PlayfieldId = 550;
    static readonly Vector3 ControllerAt = new(300, 10, 300);

    [TestMethod]
    public void AReloadedLandingMovesTheNextRaidsWavesForThatControllerOnly()
    {
        using var zone = new Zone();
        AssertLandsAt(zone.Raid(0), 300, 340, "no landing set: the raid script's, 40 m north of the controller");

        GameDataReloadResult reloaded = zone.SetLandings("""{ "PlayfieldId": 550, "Index": 0, "X": 250, "Y": 12, "Z": 280 }""");
        Assert.IsTrue(reloaded.Ok, string.Join("; ", reloaded.Problems));
        Assert.AreEqual(1, reloaded.Entries);
        Assert.AreEqual(0, reloaded.Problems.Count);

        AssertLandsAt(zone.Raid(0), 250, 280, "the controller's own landing");
        AssertLandsAt(zone.Raid(1), 300, 440, "the other controller keeps the script's");

        File.Delete(zone.LandingsFile);
        Assert.IsTrue(zone.Reload().Ok);
        AssertLandsAt(zone.Raid(0), 300, 340, "the file removed: the script's again");
    }

    [TestMethod]
    public void ABrokenFileKeepsTheLandingsAndSaysWhy()
    {
        using var zone = new Zone();
        Assert.IsTrue(zone.SetLandings("""{ "PlayfieldId": 550, "Index": 0, "X": 250, "Y": 12, "Z": 280 }""").Ok);

        foreach (string rows in new[]
        {
            """{ "PlayfieldId": 550, "Index": 0, "X": 1, "Y": 2""",
            """{ "PlayfieldId": 550, "Index": 0, "X": 1, "Y": 2 }""",
            """{ "PlayfieldId": 550, "Index": 0, "X": 1, "Y": 2, "Z": 3 }, { "PlayfieldId": 550, "Index": 0, "X": 4, "Y": 5, "Z": 6 }"""
        })
        {
            GameDataReloadResult broken = zone.SetLandings(rows);
            Assert.IsFalse(broken.Ok, rows);
            Assert.AreEqual(1, broken.Problems.Count, rows);
        }

        AssertLandsAt(zone.Raid(0), 250, 280, "the last good landing");

        GameDataReloadResult unknown = zone.SetLandings("""{ "PlayfieldId": 550, "Index": 9, "X": 1, "Y": 2, "Z": 3 }""");
        Assert.IsTrue(unknown.Ok);
        StringAssert.Contains(unknown.Problems.Single(), "controller 9");
    }

    static void AssertLandsAt(NpcCharacter alien, double x, double z, string why)
    {
        Assert.AreEqual(x, alien.Position.x, 0.1, why);
        Assert.AreEqual(z, alien.Position.z, 0.1, why);
    }

    sealed class Zone : IDisposable
    {
        readonly string _root = Path.Combine(Path.GetTempPath(), "city-raid-landing-" + Guid.NewGuid().ToString("N"));
        readonly Playfield _playfield = Blank<Playfield>();
        readonly DynelRegistry _registry = new();
        readonly ServiceProvider _services;
        readonly CityService _cities = Blank<CityService>();
        readonly CityCatalog _catalog;
        readonly GameDataReloadRegistry _reloads;

        internal string LandingsFile => Path.Combine(_root, "CityRaidLandings.json");

        internal Zone()
        {
            Directory.CreateDirectory(Path.Combine(_root, "Playfields", PlayfieldId.ToString()));
            Directory.CreateDirectory(Path.Combine(_root, "NpcScripts"));
            Write("NpcTemplates.json", "{" + Template("RDIR") + "," + Template("ALEN") + ","
                + "\"AAAA\":{\"Templates\":[{\"Name\":\"Diagnostic fixture\",\"Level\":1,\"Stats\":{\"54\":1}}]}}");
            Write("Playfields/" + PlayfieldId + "/Spawns.json", "{\"SchemaVersion\":1,\"PlayfieldId\":" + PlayfieldId + ",\"Spawns\":[]}");
            Write("NpcScripts/Raid.json", """
                { "Id": "Raid", "Params": { "Landing": "Vector3" },
                  "Handlers": [ { "On": "Spawned", "Do": [ { "SpawnNpc": { "Hash": "ALEN", "Offset": "$Landing", "JoinFight": false } } ] } ],
                  "Bindings": [ { "Hash": "RDIR", "Args": { "Landing": [0, 0, 40] } } ] }
                """);
            Write("CityRules.json", "{ \"Playfields\": [550] }");
            Write("HouseTemplates.json", "{ \"Templates\": [] }");
            Write("CityControllers.json", "{ \"Playfields\": [ { \"PlayfieldId\": 550, \"Name\": \"Athen Shire\", \"TileExtentX\": 40, \"TileExtentZ\": 40, \"Controllers\": ["
                + Controller(0) + "," + Controller(1) + "] } ] }");

            var logger = new QuietLogger();
            var data = new GameDataStore(logger, null, _root);
            _catalog = new CityCatalog(_root);
            Assert.IsTrue(_catalog.Enabled, string.Join("; ", _catalog.LoadProblems));
            _reloads = new GameDataReloadRegistry([new CitiesReload(_catalog), new CityRaidLandingsReload(_catalog)]);

            Set(_playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
            Set(_playfield, "<ResourceId>k__BackingField", PlayfieldId);
            Set(_playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(_playfield, "_lifecycleSync", new Lock());
            Set(_cities, "_catalog", _catalog);
            Set(_cities, "_gameData", data);
            Set(_cities, "_logger", logger);
            Set(_cities, "_started", 1);
            foreach (string field in new[] { "_raids", "_raidInitiators", "_raidDistricts" })
                Set(_cities, field, Activator.CreateInstance(Field(typeof(CityService), field).FieldType)!);

            var locality = new PlayfieldLocality(PlayfieldId, data.GetPlayfieldMetaData(PlayfieldId));
            var items = new StubItemBuilder();
            var templates = new NoTemplates();
            var moves = Blank<InventoryMoveService>();
            Set(moves, "_gate", new object());
            Set(moves, "_pending", Activator.CreateInstance(Field(typeof(InventoryMoveService), "_pending").FieldType)!);
            _services = new ServiceCollection()
                .AddSingleton(_registry).AddSingleton(locality).AddSingleton<IGameData>(data).AddSingleton(_cities)
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IItemBuilder>(items).AddSingleton<IItemTemplateCatalog>(templates).AddSingleton(new WorldSimulationAccess())
                .AddSingleton(moves).AddSingleton(new GameplaySettings())
                .AddSingleton(new NpcContentActivationService(_playfield, _registry, locality, items, templates, data))
                .AddSingleton(new NpcScriptCatalog(data, logger))
                .AddSingleton(services => new SpawnService(services, _registry, logger, _playfield, Blank<PlayfieldManager>(), data, items,
                    new HashItemMinter(data, templates, items), Blank<InventoryFlushService>(),
                    Blank<ZoneEngine_New.Core.Trade.TradeService>(), Blank<CharacterSnapshotService>()))
                .BuildServiceProvider();
            Set(_playfield, "_serviceProvider", _services);

            for (int index = 0; index < 2; index++)
                _registry.Register(new CityController(new Identity(IdentityType.CityController, Instance(index)),
                    new ItemTemplate { Id = 249767, Quality = 1 })
                {
                    Playfield = _playfield, Position = new Vector3(ControllerAt.x, ControllerAt.y, ControllerAt.z + (index * 100))
                });
        }

        /// <summary>Starts a raid on the controller as lowering its cloak does, and returns the alien its script lands.</summary>
        internal NpcCharacter Raid(int index)
        {
            Assert.IsTrue(_catalog.TryGetController(PlayfieldId, index, out CityControllerDefinition controller));
            object?[] arguments = [_playfield, controller, 1, null];
            object? refused = typeof(CityService).GetMethod("StartRaid", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_cities, arguments);
            Assert.IsNull(refused);
            var director = (NpcCharacter)arguments[3]!;
            Assert.IsNotNull(director.Scripts, "the director runs its script");
            long now = Environment.TickCount64;
            for (int i = 0; i < 3; i++)
                director.Scripts.Tick(now + (i * 100));
            NpcCharacter alien = _registry.Dynels().OfType<NpcCharacter>().Single(npc => ReferenceEquals(npc.ScriptOwner, director));

            // The raid is over: the next one may start.
            ((ConcurrentDictionary<(int, int), NpcCharacter>)Field(typeof(CityService), "_raids").GetValue(_cities)!).Clear();
            return alien;
        }

        internal GameDataReloadResult SetLandings(string rows)
        {
            File.WriteAllText(LandingsFile, "{ \"Landings\": [" + rows + "] }");
            return Reload();
        }

        internal GameDataReloadResult Reload() => _reloads.Reload(CityRaidLandings.ReloadName);

        public void Dispose()
        {
            _services.Dispose();
            Directory.Delete(_root, recursive: true);
        }

        void Write(string path, string text) => File.WriteAllText(Path.Combine(_root, path), text);

        static int Instance(int index) => unchecked((int)(0xC0000000u | ((uint)index << 16) | PlayfieldId));

        static string Controller(int index)
            => "{ \"Index\": " + index + ", \"DynelType\": " + (int)IdentityType.CityController + ", \"DynelInstance\": " + unchecked((uint)Instance(index))
                + ", \"PurchaseCost\": 1, \"UpkeepCost\": 1, \"Zones\": [ { \"ZoneId\": " + index + ", \"Type\": 0, \"Mask\": \"" + new string('f', 26) + "\" } ] }";

        static string Template(string hash)
            => "\"" + hash + "\":{\"Templates\":[{\"Name\":\"" + hash + "\",\"Level\":200,\"Stats\":{\"54\":200,\"1\":100000,\"27\":100000}}]}";
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static FieldInfo Field(Type type, string name)
        => type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.Name, name);

    static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

    sealed class NoTemplates : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = null!;
            return false;
        }

        public ItemTemplate Require(int aoid) => throw new KeyNotFoundException(aoid.ToString());
    }

    sealed class QuietLogger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) { }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }
}
