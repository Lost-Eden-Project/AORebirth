namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using AORebirth.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Inventory.Dat;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.NpcScripts;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// The Alien Napalm (AINL) on retail (capture 20261201-215349Z): the Chemist's nano 268599 spawns it on the player, it
/// casts Searing Flame 268372 on itself (caster = target = napalm; the nano carries only the fire gfx 72017), then its
/// pulse 268363 on itself every ~2 s, whose area (268364, 2 m) burns the players at its feet. All 31 casts are the OnUse
/// functions of retail's Searing Flame Wearitem 268355 (Wearer, TickCount 1, TickInterval 1, 1, 200 .. 5800). The
/// napalm's script runs that item with UseItem. These tests run the real templates from items.dat (Inconclusive
/// without the private GameData): the fire shows at once, the pulses keep their 2 s cadence (not all 30 at once) and burn
/// only who stands in them, and death or despawn ends the burn.
/// </summary>
[TestClass]
public sealed class NpcScriptUseItemTests
{
    const int Wearitem = 268355;
    const int SearingFlame = 268372;
    const int Pulse = 268363;
    const int PulseHit = 268364;

    const string NapalmScript = """[ { "UseItem": 268355 }, { "Wait": 20000 }, { "End": true } ]""";

    [TestMethod]
    [Timeout(10000)]
    public void TheNapalmShowsItsSearingFlameOnItselfBeforeItsFirstPulse()
    {
        using var rig = new Rig(NapalmScript);
        Player standing = rig.Player(1, 1);

        rig.Spawn();
        rig.Advance(100);

        List<CastNanoSpellMessage> casts = rig.Casts(standing);
        Assert.IsTrue(casts.Count >= 2, "Searing Flame and the first pulse are cast at once: " + Describe(casts));
        Assert.AreEqual(SearingFlame, casts[0].NanoId, "The fire comes first, as on retail.");
        Assert.AreEqual(rig.Npc.Identity, casts[0].Caster, "The napalm casts it.");
        Assert.AreEqual(rig.Npc.Identity, casts[0].Target, "On itself.");
        Assert.AreEqual(Pulse, casts[1].NanoId);
        Assert.AreEqual(rig.Npc.Identity, casts[1].Target, "The pulse is cast on the napalm too.");
        Assert.IsTrue(rig.Health(standing) < Rig.PlayerHealth, "The first pulse burns a player at the napalm's feet.");
    }

    [TestMethod]
    [Timeout(10000)]
    public void ThePulsesKeepTheirTwoSecondCadenceAndBurnOnlyWhoStandsInThem()
    {
        using var rig = new Rig(NapalmScript);
        Player standing = rig.Player(1, 1);
        Player away = rig.Player(2, 6);

        rig.Spawn();
        rig.Advance(100);
        Assert.AreEqual(1, rig.PulseCount(standing), "One pulse at the start.");

        rig.Advance(1800);
        Assert.AreEqual(1, rig.PulseCount(standing), "Nothing more before 2 s: the 30 pulses are not run at once.");

        rig.Advance(200);
        Assert.AreEqual(2, rig.PulseCount(standing), "The second pulse at 2 s.");

        for (int i = 0; i < 9; i++)
            rig.Advance(2000);
        Assert.AreEqual(11, rig.PulseCount(standing), "One pulse every 2 s, 0 to 20 s.");
        Assert.AreEqual(1, rig.CastCount(standing, SearingFlame), "Searing Flame is cast once.");

        Assert.AreEqual(Rig.PlayerHealth, rig.Health(away), "A player 6 m away is outside the 2 m burn.");
        Assert.IsTrue(rig.Health(standing) < Rig.PlayerHealth);
    }

    [TestMethod]
    [Timeout(10000)]
    public void TheBurnEndsWhenTheNapalmDespawnsOrDies()
    {
        using (var despawned = new Rig(NapalmScript))
        {
            Player standing = despawned.Player(1, 1);
            despawned.Spawn();
            despawned.Advance(100);
            despawned.Despawn();
            int health = despawned.Health(standing);

            for (int i = 0; i < 5; i++)
                despawned.Advance(2000);

            Assert.AreEqual(1, despawned.PulseCount(standing), "No pulse after the despawn.");
            Assert.AreEqual(health, despawned.Health(standing), "No burn after the despawn.");
        }

        using var killed = new Rig(NapalmScript);
        Player victim = killed.Player(1, 1);
        killed.Spawn();
        killed.Advance(100);
        killed.Kill();

        for (int i = 0; i < 5; i++)
            killed.Advance(2000);

        Assert.AreEqual(1, killed.PulseCount(victim), "A dead napalm pulses no more.");
    }

    [TestMethod]
    public void UseItemCompilesAnIdOrAnIntParamAndRejectsAnythingElse()
    {
        Assert.IsNotNull(Compile("""[ { "UseItem": 268355 } ]""", out List<string> problems), string.Join("; ", problems));
        Assert.IsNotNull(Compile("""[ { "UseItem": "$Item" } ]""", out problems, """, "Params": { "Item": "Int" }"""),
            string.Join("; ", problems));

        Assert.IsNull(Compile("""[ { "UseItem": 0 } ]""", out _), "Not an item id.");
        Assert.IsNull(Compile("""[ { "UseItem": "268355" } ]""", out _), "A string that is not a param.");
        Assert.IsNull(Compile("""[ { "UseItem": { "Item": 268355 } } ]""", out _), "No object form.");
    }

    static string Describe(IEnumerable<CastNanoSpellMessage> casts)
        => string.Join(", ", casts.Select(cast => cast.NanoId));

    static NpcScriptProgram? Compile(string spawnedOps, out List<string> problems, string extra = "")
    {
        string json = """{ "Id": "Test_UseItem", "Handlers": [ { "On": "Spawned", "Do": """ + spawnedOps + " } ]" + extra + " }";
        using JsonDocument document = JsonDocument.Parse(json);
        problems = new List<string>();
        return new NpcScriptCompiler(NpcScriptedWalkPaceTests.RootOnlyGameData.Create(Path.GetTempPath()))
            .CompileProgram("Test_UseItem.json", document.RootElement, problems);
    }

    /// <summary>The napalm's item and nanos as items.dat has them; Inconclusive without the private GameData.</summary>
    static StubItemBuilder RealTemplates()
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        string path = string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, "items.dat");
        if (!File.Exists(path))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (items.dat).");

        var wanted = new HashSet<int> { Wearitem, SearingFlame, Pulse, PulseHit };
        var items = new StubItemBuilder();
        foreach (DatItemTemplate entry in ItemsDatReader.Read(path).Where(entry => wanted.Contains(entry.ID)))
            items.Add(DatItemMapper.ToTemplate(entry, entry.Name ?? string.Empty));
        return items;
    }

    sealed class Rig : IDisposable
    {
        internal const int PlayerHealth = 100000;

        internal readonly NpcCharacter Npc;
        internal readonly StubItemBuilder Items = RealTemplates();
        internal readonly IInventoryRepository Inventory = new StubInventoryRepository();
        readonly NpcScriptRunner _runner;
        readonly ServiceProvider _services;
        readonly DynelRegistry _registry = new();
        readonly Playfield _playfield;
        readonly Cell _cell = new CellGrid(null, visibilityNeighborLevel: 0).ResolveCell(default);
        readonly Dictionary<int, RecordingZoneSession> _sessions = new();
        long _nowMs = Environment.TickCount64;

        internal Rig(string spawnedOps)
        {
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(new PlayfieldLocality(4475, null))
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton<IItemBuilder>(Items)
                .AddSingleton(Inventory)
                .BuildServiceProvider();
            _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 4475 });
            Set("_serviceProvider", _services);
            Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set("_lifecycleSync", new Lock());
            Set("<FightModes>k__BackingField", DistrictFightModes.None);

            // As the AINL template has it: level 300, no nano of its own.
            Npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 7001 }, Items)
            {
                Name = "Alien Napalm",
                Playfield = _playfield,
                Attackable = true,
                Position = new Vector3(0, 0, 0)
            };
            Npc.Stats.Set(CharacterStat.Level, 300);
            Npc.Stats.Set(CharacterStat.MaxHealth, 1000);
            Npc.Stats.Set(CharacterStat.Health, 1000);
            Npc.Stats.Set(CharacterStat.Side, 3);
            _registry.Register(Npc);
            Npc.Cell = _cell;
            _cell.Add(Npc);

            NpcScriptProgram? program = Compile(spawnedOps, out List<string> problems);
            Assert.IsNotNull(program, string.Join("; ", problems));
            _runner = new NpcScriptRunner(program, ScriptArgs.Empty, Npc);
            Npc.AttachScript(_runner);
        }

        internal Player Player(int id, double x)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Playfield = _playfield;
            player.Position = new Vector3(x, 0, 0);
            player.Stats.Set(CharacterStat.Level, 200);
            player.Stats.Set(CharacterStat.MaxHealth, PlayerHealth);
            player.Stats.Set(CharacterStat.Health, PlayerHealth);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            session.BindPlayer(player);
            player.Session = session;
            _sessions[id] = session;
            _registry.Register(player);
            player.Cell = _cell;
            _cell.Add(player);
            return player;
        }

        void Set(string field, object value)
            => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

        internal void Spawn()
        {
            // The handler starts on the runner's real clock (Environment.TickCount64); the rig's clock runs on from there.
            _runner.Raise(NpcScriptTrigger.Spawned);
            _nowMs = Environment.TickCount64;
            _runner.Tick(_nowMs);
        }

        /// <summary>Moves the clock on and ticks the runner every 100 ms, as the NPC's cell does.</summary>
        internal void Advance(int ms)
        {
            long end = _nowMs + ms;
            while (_nowMs < end)
            {
                _nowMs = Math.Min(end, _nowMs + 100);
                _runner.Tick(_nowMs);
            }
        }

        internal void Despawn() => _runner.OnDespawn();

        /// <summary>The death hook the NPC raises on its runner (the rig has no services for the rest of a death).</summary>
        internal void Kill() => _runner.Raise(NpcScriptTrigger.Death);

        internal int Health(Player player) => player.Stats.GetOrZero(CharacterStat.Health);

        internal List<CastNanoSpellMessage> Casts(Player observer)
            => _sessions[observer.Identity.Instance].Sent.OfType<CastNanoSpellMessage>().ToList();

        internal int CastCount(Player observer, int nanoId) => Casts(observer).Count(cast => cast.NanoId == nanoId);

        internal int PulseCount(Player observer) => CastCount(observer, Pulse);

        public void Dispose() => _services.Dispose();
    }
}
