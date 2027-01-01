namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.NpcScripts;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #506: the Master of Silence (the Summoner feature) pulled players who had taken the lift to another floor back to
/// him, and set them down 1.5 m from him on the side they came from, wall or not. He pulls players on his own floor only,
/// and sets them down where he stands when that side is blocked. Runs the live Summoner pull with its real nano.
/// </summary>
[TestClass]
public sealed class BossPullTests
{
    const int Summoned = 286237;
    static readonly Vector3 Boss = new(10, 264, -1);

    [TestMethod]
    public void APlayerOnTheFloorBelowIsNotPulled()
    {
        using var rig = new Rig();
        Player fighter = rig.Player(1, new Vector3(13, 264, -4));
        Player below = rig.Player(2, new Vector3(10, 136, -21));
        var stood = new Vector3(below.Position.x, below.Position.y, below.Position.z);

        // The fighter stands inside the pull's 8 m minimum: the one downstairs is the only candidate there was.
        rig.Pull();

        AssertAt(stood, below.Position, "safe on the floor below");
        Assert.IsFalse(below.TryGetBuff(Summoned, out _), "and not rooted there either");
        Assert.IsTrue(rig.Brain.Hate.Contains(below.Identity), "still hated: the fight itself is unchanged");
        AssertAt(new Vector3(13, 264, -4), fighter.Position, "one close by is not pulled");
    }

    [TestMethod]
    public void APlayerOnTheBossesFloorIsStillPulledToHisFeet()
    {
        using var rig = new Rig();
        Player runner = rig.Player(1, new Vector3(10, 264, -21));

        rig.Pull();

        AssertAt(new Vector3(10, 264, -2.5), runner.Position, "1.5 m from him on the side the player came from");
    }

    [TestMethod]
    public void APlayerPulledFromBehindAWallIsSetDownWhereTheBossStands()
    {
        using var rig = new Rig();
        // The wall runs along z = 0, 1 m from him: 1.5 m toward the player is behind it.
        Player hidden = rig.Player(1, new Vector3(10, 264, 19));

        rig.Pull();

        AssertAt(Boss, hidden.Position, "on his side of the wall");
    }

    /// <summary>A pull aimed at his current target, or one still casting when the player rides the lift, holds to it too.</summary>
    [TestMethod]
    public void HisTargetOnTheFloorBelowIsNotPulledEither()
    {
        using var rig = new Rig(pick: "\"Target\": \"Target\"");
        Player runner = rig.Player(1, new Vector3(10, 136, -21));
        rig.Select(runner);

        rig.Pull();

        Assert.IsTrue(runner.TryGetBuff(Summoned, out _), "fixture: the nano landed on the player");
        AssertAt(new Vector3(10, 136, -21), runner.Position, "the player stays on the floor the lift went to");
    }

    /// <summary>Everywhere floors do not stack (The Beast, outdoors) height is no floor.</summary>
    [TestMethod]
    public void WithoutStackedFloorsHeightDoesNotStopThePull()
    {
        using var rig = new Rig(stacked: false);
        Player runner = rig.Player(1, new Vector3(10, 200, -21));

        rig.Pull();

        AssertAt(new Vector3(10, 264, -2.5), runner.Position);
    }

    static void AssertAt(Vector3 expected, Vector3 actual, string message = "")
    {
        string at = message + " (at " + actual.x + ", " + actual.y + ", " + actual.z + ")";
        Assert.AreEqual(expected.x, actual.x, 0.05, at);
        Assert.AreEqual(expected.y, actual.y, 0.05, at);
        Assert.AreEqual(expected.z, actual.z, 0.05, at);
    }

    sealed class Rig : IDisposable
    {
        const string RandomPick = "\"Target\": \"RandomHostile\", \"MinDistance\": 8";

        const string Script = """
            { "Id": "Test_Pull", "Handlers": [ { "On": "Spawned", "Do": [
              { "CastNano": { "Nano": 286237, "Target": "RandomHostile", "MinDistance": 8, "Warp": "ToSelf" } } ] } ] }
            """;

        /// <summary>Read once: a pull changes no template.</summary>
        static readonly Lazy<(GameDataStore Data, ItemTemplateCatalog Catalog)> Runtime = new(() =>
        {
            var data = new GameDataStore(new StubLogger());
            return (data, new ItemTemplateCatalog(data, new StubLogger()));
        });

        readonly ServiceProvider _services;
        readonly PlayfieldWorldSimulation _world;
        readonly Playfield _playfield;
        readonly NpcScriptRunner _runner;

        internal NpcCharacter Npc { get; }
        internal NpcBrain Brain { get; }

        internal Rig(bool stacked = true, string pick = RandomPick)
        {
            var logger = new StubLogger();
            (GameDataStore data, ItemTemplateCatalog catalog) = Runtime.Value;
            _world = (PlayfieldWorldSimulation)Activator.CreateInstance(typeof(PlayfieldWorldSimulation),
                BindingFlags.Instance | BindingFlags.NonPublic, binder: null,
                args: [1, null, new PlayfieldGeometryData(), null, data, logger], culture: null)!;
            // A closed door stands in for the wall, as in NpcLineOfSightLeashTests.
            _world.Doors.Add(10, new Vector3(10, 264, 0), 0f, 1f, 3f, 1.5f, flags: 0);

            var items = new ItemBuilder(catalog, new StubInstanceIdAllocator(), logger);
            _services = new ServiceCollection()
                .AddSingleton(new DynelRegistry())
                .AddSingleton(new WorldSimulationAccess { Instance = _world })
                .AddSingleton(new PlayfieldLocality(1, null))
                .AddSingleton(new GameplaySettings())
                .AddSingleton<IGameData>(data)
                .AddSingleton<IItemTemplateCatalog>(catalog)
                .AddSingleton<IItemBuilder>(items)
                .AddSingleton<Core.Data.IInventoryRepository>(new StubInventoryRepository())
                .BuildServiceProvider();
            _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(QuestDungeonPlayfield));
            Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 506 });
            Set("_serviceProvider", _services);
            Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set("_lifecycleSync", new Lock());
            Set("<FightModes>k__BackingField", DistrictFightModes.None);
            // Three floors 128 apart, as the missions place them; he is on the top one.
            if (stacked)
                ((AcgDungeonPlayfield)_playfield).FloorBands = DungeonFloorBands.FromRooms(128f, [(0, 7f), (1, 135f), (2, 263f)]);

            Npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 506001 }, items) { Name = "Master of Silence" };
            Npc.Stats.Set(CharacterStat.Level, 200);
            Npc.Stats.Set(CharacterStat.MaxHealth, 100000);
            Npc.Stats.Set(CharacterStat.Health, 100000);
            Npc.Stats.Set(CharacterStat.MaxNanoEnergy, 100000);
            Npc.Stats.Set(CharacterStat.CurrentNano, 100000);
            Npc.Position = new Vector3(Boss.x, Boss.y, Boss.z);
            Place(Npc);
            Brain = NpcBrain.Create(Npc, Npc.Position);

            using JsonDocument document = JsonDocument.Parse(Script.Replace(RandomPick, pick, StringComparison.Ordinal));
            var problems = new List<string>();
            NpcScriptProgram? program = new NpcScriptCompiler(data).CompileProgram("Test_Pull.json", document.RootElement, problems);
            Assert.IsNotNull(program, string.Join("; ", problems));
            _runner = new NpcScriptRunner(program, ScriptArgs.Empty, Npc);
            Npc.AttachScript(_runner);
        }

        internal Player Player(int id, Vector3 at)
        {
            Player player = TestWorld.CreatePlayer(id, "Player" + id);
            player.Stats.Set(CharacterStat.Level, 200);
            player.Stats.Set(CharacterStat.MaxNCU, 2000);
            player.Stats.Set(CharacterStat.MaxHealth, 20000);
            player.Stats.Set(CharacterStat.Health, 20000);
            player.Position = at;
            Place(player);
            Brain.Hate.Add(player.Identity, 500f);
            return player;
        }

        /// <summary>He is fighting <paramref name="player"/>, who was in his reach when he picked them.</summary>
        internal void Select(Player player)
            => typeof(NpcBrain).GetField("_currentTarget", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Brain, player.Identity);

        internal void Pull()
        {
            _runner.Raise(NpcScriptTrigger.Spawned);
            _runner.Tick(Environment.TickCount64 + 1000);
            NanoRuntime.Tick(Npc, DateTime.UtcNow.AddSeconds(30));
        }

        void Place(Character character)
        {
            character.Playfield = _playfield;
            _services.GetRequiredService<DynelRegistry>().Register(character);
            _services.GetRequiredService<PlayfieldLocality>().RegisterDynel(character);
        }

        void Set(string field, object value)
            => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

        public void Dispose()
        {
            _world.Dispose();
            _services.Dispose();
        }
    }
}
