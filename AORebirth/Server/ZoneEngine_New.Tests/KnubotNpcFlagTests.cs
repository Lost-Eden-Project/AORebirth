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
using AORebirth.Interfaces.Persistence.Characters;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Knubot;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.NpcScripts;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Elliot Fairlane's reward window: a hand-in opens it for everyone for 15 hours, and it was lost whenever he despawned
/// (his playfield unloaded, the zone restarted), because it lived in his script's variables. It is now a timed flag stored
/// in the transaction that takes the item. Runs against the runtime GameData for the item hash.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class KnubotNpcFlagTests
{
    const string ItemHash = "PRRS";
    const int Window = 54000;

    const string Script = """
        {
          "Npcs": [ "UIRC" ],
          "Openers": [ { "If": [ "NpcFlag reward" ], "Say": "open" }, { "Say": "closed" } ],
          "Replies": {
            "do": { "Text": "I do!", "Goto": "taken" },
            "wrist": { "Text": "(offer up your wrist)", "If": [ "NpcFlag reward" ], "Goto": "buff" }
          },
          "Lines": {
            "open": { "Text": "Stick out your wrist.", "Replies": [ "wrist", "do" ] },
            "closed": { "Text": "Do you have something for me?", "Replies": [ "do" ] },
            "taken": { "Text": "Perfect. {take PRRS}{npcflag reward 54000} Thank you.", "Fail": "not_right" },
            "buff": { "Text": "There." },
            "not_right": { "Text": "No, that isn't right." }
          }
        }
        """;

    static readonly DateTime Start = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>A template the item hash names, read once: loading the GameData takes seconds. 0 when it has none.</summary>
    static readonly Lazy<int> StrandId = new(() =>
    {
        var data = new GameDataStore(new KnubotDungeonQuestGateTests.Logger(), null, GameDataPaths.ResolveRuntimeRoot());
        var templates = new List<HashInstance>();
        if (data.CanResolveItemHash(ItemHash))
            data.CollectHashLeafInstances(ItemHash, templates);
        return templates.SelectMany(leaf => leaf.TemplateIds).FirstOrDefault();
    });

    // ---- the window ---------------------------------------------------------------------------------------------------

    [TestMethod]
    public void AHandInOpensTheWindowThroughARestartUntilItsRealEnd()
    {
        using var folder = new Folder();
        var database = new Database();
        var clock = new Clock();
        using (var zone = new Zone(folder, database, clock))
        {
            Item strand = zone.Give(1);
            Assert.IsFalse(zone.OffersReward(), "closed before any hand-in");
            zone.Answer("I do!");
            zone.Rig.Flush();

            Assert.AreEqual(0, zone.Rig.Player.Inventory.Inventory.Content.Count, "the strand is gone. " + zone.Rig.Log.Problems);
            InventoryMutationBatch paid = zone.Rig.Stored.Batches.Single(batch => batch.NpcFlag != null);
            Assert.IsTrue(paid.Locations.Any(row => row.InstanceId == strand.InstanceId && row.ContainerType == (int)IdentityType.None),
                "the transaction that stores the window also removes the strand");
            Assert.AreEqual(1, zone.Rig.Stored.Batches.Count(batch => batch.NpcFlag != null), "stored once");
            Assert.IsFalse(zone.Rig.Player.IsPersistenceQuarantined);
            database.Apply(zone.Rig.Stored);
            zone.Answer("Goodbye");
            Assert.IsTrue(zone.OffersReward(), "open for whoever talks to him next");
        }

        clock.Now = Start.AddHours(14);
        using (var restarted = new Zone(folder, database, clock))
            Assert.IsTrue(restarted.OffersReward(), "a new zone, a new Elliot: still open 14 hours on");

        clock.Now = Start.AddHours(15).AddSeconds(1);
        using (var later = new Zone(folder, database, clock))
            Assert.IsFalse(later.OffersReward(), "it ran out while he was not there");
    }

    [TestMethod]
    public void ItRunsOutWhileHeStandsThere()
    {
        using var folder = new Folder();
        var clock = new Clock();
        using var zone = new Zone(folder, new Database(), clock);
        zone.Give(1);
        zone.OffersReward();
        zone.Answer("I do!");
        zone.Rig.Flush();
        zone.Answer("Goodbye");
        clock.Now = Start.AddSeconds(Window - 1);
        Assert.IsTrue(zone.OffersReward());
        zone.Answer("Goodbye");
        clock.Now = Start.AddSeconds(Window);
        Assert.IsFalse(zone.OffersReward());
    }

    /// <summary>EXPLOIT: a write refused on purpose gives the strand back at the next login; it may not also open the window.</summary>
    [TestMethod]
    public void AHandInThatIsNotStoredOpensNothing()
    {
        using var folder = new Folder();
        using var zone = new Zone(folder, new Database(), new Clock());
        zone.Give(1);
        zone.OffersReward();
        zone.Rig.Stored.Fail = true;
        zone.Answer("I do!");
        try
        {
            zone.Rig.Flush();
        }
        catch (Exception)
        {
            // A refused write ends the lane; the player reloads from storage.
        }

        Assert.IsTrue(zone.Rig.Player.IsPersistenceQuarantined, "the player reloads from storage, with the strand");
        Assert.IsNull(zone.Flags.EndOf(zone.Rig.Npc, "reward"));
    }

    [TestMethod]
    public void WithoutTheItemNothingIsSet()
    {
        using var folder = new Folder();
        using var zone = new Zone(folder, new Database(), new Clock());
        zone.OffersReward();
        zone.Answer("I do!");
        zone.Rig.Flush();
        Assert.IsNull(zone.Flags.EndOf(zone.Rig.Npc, "reward"));
        Assert.IsFalse(zone.Rig.Stored.Batches.Any(batch => batch.NpcFlag != null));
    }

    [TestMethod]
    public void OneOfAStackIsTakenAndTheRestIsStoredWithTheWindow()
    {
        using var folder = new Folder();
        using var zone = new Zone(folder, new Database(), new Clock());
        Item stack = zone.Give(3);
        zone.OffersReward();
        zone.Answer("I do!");
        zone.Rig.Flush();

        Assert.AreEqual(2, stack.StackCount);
        InventoryMutationBatch paid = zone.Rig.Stored.Batches.Single(batch => batch.NpcFlag != null);
        Assert.IsTrue(paid.Locations.Any(row => row.InstanceId == stack.InstanceId && row.StackCount == 2),
            "the stack's new count is in the window's transaction");
        Assert.IsNotNull(zone.Flags.EndOf(zone.Rig.Npc, "reward"));
    }

    /// <summary>Two players' lanes may store their hand-ins in either order: the later end always stays.</summary>
    [TestMethod]
    public void WritesInAnyOrderKeepTheLaterEnd()
    {
        using var folder = new Folder();
        var clock = new Clock();
        using var zone = new Zone(folder, new Database(), clock);
        NpcFlagData first = zone.Flags.Plan(zone.Rig.Npc, "reward", Window)!;
        clock.Now = Start.AddHours(1);
        NpcFlagData second = zone.Flags.Plan(zone.Rig.Npc, "reward", Window)!;
        foreach (NpcFlagData[] order in new[] { new[] { first, second }, new[] { second, first } })
        {
            var flags = new NpcFlagService(new Database(), zone.Rig.Log, () => clock.Now);
            foreach (NpcFlagData flag in order)
                flags.Stored(flag);
            Assert.AreEqual(Start.AddHours(16), flags.EndOf(zone.Rig.Npc, "reward"));
        }
    }

    /// <summary>A team's copy hands its id to the next team, so nothing is kept there, and nothing is taken for it either.</summary>
    [TestMethod]
    public void OnATeamCopyTheHandInIsRefusedAndTheItemKept()
    {
        using var folder = new Folder();
        using var zone = new Zone(folder, new Database(), new Clock());
        Item strand = zone.Give(1);
        zone.OffersReward();
        Set(zone.Rig.Npc.Playfield!, "<Identity>k__BackingField",
            new Identity { Type = IdentityType.Playfield2, Instance = TeamPlayfieldCopies.First });
        zone.Answer("I do!");
        zone.Rig.Flush();

        Assert.IsTrue(zone.Rig.Player.Inventory.Inventory.Content.Values.Contains(strand), "the strand stays");
        Assert.IsFalse(zone.Rig.Stored.Batches.Any(batch => batch.NpcFlag != null));
    }

    [TestMethod]
    public void AFailedReadLeavesThePlayfieldLoadingAndWhatIsRemembered()
    {
        using var folder = new Folder();
        var database = new Database();
        using var zone = new Zone(folder, database, new Clock());
        zone.Flags.Stored(zone.Flags.Plan(zone.Rig.Npc, "reward", Window)!);
        database.Down = true;
        zone.Flags.Load(zone.Rig.Npc.Playfield!.Identity.Instance);
        Assert.IsNotNull(zone.Flags.EndOf(zone.Rig.Npc, "reward"));
        StringAssert.Contains(zone.Rig.Log.Problems, "NPC flags not loaded");
    }

    /// <summary>A lost commit answer, or a read that failed at load, left a paid-for window closed until the next restart.</summary>
    [TestMethod]
    public void AWindowThisZoneWasNotToldOfIsFoundByTheNextRefresh()
    {
        using var folder = new Folder();
        var database = new Database { Down = true };
        using var zone = new Zone(folder, database, new Clock());
        database.Store(zone.Flags.Plan(zone.Rig.Npc, "reward", Window)!);
        zone.Flags.Refresh();
        Assert.IsNull(zone.Flags.EndOf(zone.Rig.Npc, "reward"), "the database is still down");
        database.Down = false;
        zone.Flags.Refresh();
        Assert.AreEqual(Start.AddSeconds(Window), zone.Flags.EndOf(zone.Rig.Npc, "reward"));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public void ASessionLeavingAsHeTakesItLosesNothing(int count)
    {
        using var folder = new Folder();
        using var zone = new Zone(folder, new Database(), new Clock());
        Item strand = zone.Give(count);
        KnubotScript script = zone.Rig.Scripts.LoadedScripts()["Flag"];
        var context = new KnubotContext(zone.Rig.Player, zone.Rig.Npc, script, false, zone.Rig.Quests);
        zone.Rig.Session.State = SessionState.Closed;
        bool applied = true;
        zone.Rig.OnTick(() =>
        {
            lock (zone.Rig.Player.PersistenceGate)
                applied = KnubotEffect.ApplyAll(script.Lines["taken"].Effects, context, zone.Rig.Effects, out _);
        });

        Assert.IsFalse(applied);
        Assert.AreEqual(count, strand.StackCount);
        Assert.IsTrue(zone.Rig.Player.Inventory.Inventory.Content.Values.Contains(strand));
    }

    [TestMethod]
    public void TagAndConditionAreCheckedWhenTheScriptLoads()
    {
        using var folder = new Folder();
        using var zone = new Zone(folder, new Database(), new Clock());
        string Check(string from, string to) => string.Join("; ", zone.Rig.Scripts.Check("check", Script.Replace(from, to, StringComparison.Ordinal)));
        Assert.AreEqual(string.Empty, Check("x", "x"));
        foreach (string bad in new[] { "{npcflag reward}", "{npcflag reward 0}", "{npcflag reward 99999999}", "{npcflag re.ward 5}" })
            StringAssert.Contains(Check("{npcflag reward 54000}", bad), "expected {npcflag NAME SECONDS", bad);
        StringAssert.Contains(Check("{npcflag reward 54000}", "{npcflag a 5}{npcflag b 5}"), "only one {npcflag}");
        StringAssert.Contains(Check("\"NpcFlag reward\"", "\"NpcFlag\""), "expected 'NpcFlag NAME'");
    }

    // ---- his own nano -------------------------------------------------------------------------------------------------

    const int PlusTen = 293679;

    [TestMethod]
    public void ARespawnedNpcWearsItsNanoForTheTimeLeft()
    {
        DateTime end = DateTime.UtcNow.AddSeconds(20);
        NpcCharacter npc = Spawn(end, out ServiceProvider services);
        using (services)
        {
            Assert.IsTrue(npc.TryGetBuff(PlusTen, out Buff? buff));
            Assert.AreEqual(0, (buff!.ExpiresAtUtc - end).TotalSeconds, 2, "what is left of the window, not the nano's full time");
        }
    }

    [TestMethod]
    public void WithNoWindowItWearsNothing()
    {
        NpcCharacter npc = Spawn(null, out ServiceProvider services);
        using (services)
            Assert.IsFalse(npc.TryGetBuff(PlusTen, out _));
    }

    [TestMethod]
    public void ApplyFlagNanoRejectsBadForms()
    {
        foreach (string bad in new[] { "5", """{ "Nano": 5 }""", """{ "Flag": "a" }""", """{ "Nano": 0, "Flag": "a" }""", """{ "Nano": 5, "Flag": "a b" }""" })
            Assert.IsNull(Compile(bad, out _), bad);
    }

    static NpcScriptProgram? Compile(string op, out List<string> problems)
    {
        using JsonDocument document = JsonDocument.Parse("""{ "Id": "T", "Handlers": [ { "On": "Spawned", "Do": [ { "ApplyFlagNano": """ + op + " } ] } ] }");
        problems = [];
        return new NpcScriptCompiler(NpcScriptedWalkPaceTests.RootOnlyGameData.Create(Path.GetTempPath())).CompileProgram("T.json", document.RootElement, problems);
    }

    static NpcCharacter Spawn(DateTime? end, out ServiceProvider services)
    {
        var items = new StubItemBuilder().Add(TestNanos.Create(PlusTen, canCancel: false));
        var registry = new DynelRegistry();
        var flags = new NpcFlagService(new Database(), new KnubotDungeonQuestGateTests.Logger());
        services = new ServiceCollection().AddSingleton(registry).AddSingleton<WorldSimulationAccess>().AddSingleton(flags)
            .AddSingleton<IItemBuilder>(items).AddSingleton<IInventoryRepository>(new StubInventoryRepository()).BuildServiceProvider();
        var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
        Set(playfield, "_serviceProvider", services);
        Set(playfield, "_lifecycleSync", new Lock());
        Set(playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
        Set(playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 710 });
        var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 7001 }, items)
        {
            Name = "Elliot Fairlane", SpawnHash = "ELFA", Playfield = playfield, Position = new Vector3(0, 0, 0)
        };
        npc.Stats.Set(CharacterStat.MaxHealth, 1000);
        npc.Stats.Set(CharacterStat.Health, 1000);
        npc.Stats.Set(CharacterStat.MaxNCU, 100);
        registry.Register(npc);
        if (end is DateTime at)
            flags.Stored(new NpcFlagData { PlayfieldId = 710, NpcHash = "ELFA", Name = "reward", ExpiresAtUtcTicks = at.Ticks });

        NpcScriptProgram? program = Compile("""{ "Nano": 293679, "Flag": "reward" }""", out List<string> problems);
        Assert.IsNotNull(program, string.Join("; ", problems));
        var runner = new NpcScriptRunner(program, ScriptArgs.Empty, npc);
        npc.AttachScript(runner);
        runner.Raise(NpcScriptTrigger.Spawned);
        runner.Tick(Environment.TickCount64 + 1000);
        return npc;
    }

    static void Set(object target, string name, object value)
    {
        for (Type? at = target.GetType(); at != null; at = at.BaseType)
        {
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is FieldInfo field)
            {
                field.SetValue(target, value);
                return;
            }
        }

        throw new MissingFieldException(name);
    }

    sealed class Clock
    {
        internal DateTime Now = Start;
    }

    /// <summary>npc_script_state: the later end wins, as the DAO's upsert.</summary>
    sealed class Database : INpcFlagStore
    {
        readonly Dictionary<(int, string, string), NpcFlagData> _rows = new();
        internal bool Down;

        internal void Apply(KnubotDungeonQuestGateTests.Persistence stored)
        {
            foreach (NpcFlagData flag in stored.Batches.Select(batch => batch.NpcFlag).OfType<NpcFlagData>())
                Store(flag);
        }

        internal void Store(NpcFlagData flag)
        {
            var key = (flag.PlayfieldId, flag.NpcHash, flag.Name);
            if (!_rows.TryGetValue(key, out NpcFlagData? held) || held.ExpiresAtUtcTicks < flag.ExpiresAtUtcTicks)
                _rows[key] = flag;
        }

        public IReadOnlyList<NpcFlagData> LoadAll(long nowUtcTicks)
            => Down ? throw new InvalidOperationException("down") : _rows.Values.Where(row => row.ExpiresAtUtcTicks > nowUtcTicks).ToList();

        public IReadOnlyList<NpcFlagData> Load(int playfieldId, long nowUtcTicks)
            => Down ? throw new InvalidOperationException("down")
                : _rows.Values.Where(row => row.PlayfieldId == playfieldId && row.ExpiresAtUtcTicks > nowUtcTicks).ToList();
    }

    /// <summary>One zone run: its own flag service, playfield and NPC over the shared database.</summary>
    sealed class Zone : IDisposable
    {
        internal readonly KnubotDungeonQuestGateTests.Rig Rig;
        internal readonly NpcFlagService Flags;

        internal Zone(Folder folder, Database database, Clock clock)
        {
            // Resolved on first use, once Flags has the rig's log.
            Rig = new KnubotDungeonQuestGateTests.Rig(dungeons: false, knubotRoot: folder.Path,
                services: services => services.AddSingleton(_ => Flags!));
            Flags = new NpcFlagService(database, Rig.Log, () => clock.Now);
            Flags.Load(Rig.Npc.Playfield!.Identity.Instance);
            Assert.IsTrue(Rig.Scripts.LoadedScripts().ContainsKey("Flag"), Rig.Log.Problems);
        }

        internal Item Give(int count)
        {
            int id = StrandId.Value;
            if (id == 0)
                Assert.Inconclusive("The runtime GameData has no item " + ItemHash + ".");
            Item item = TestWorld.CreateItem(lowId: id, highId: id, instanceId: 5001);
            item.StackCount = count;
            Assert.IsTrue(Rig.Player.Inventory.TryPlace(item, out _, out _));
            item.IsPersisted = true;
            return item;
        }

        /// <summary>Talks to him: true when he offers the reward.</summary>
        internal bool OffersReward()
        {
            Rig.OnTick(() => Assert.IsTrue(Rig.Knubot.TryOpen(Rig.Session, Rig.Npc.Identity)));
            Rig.Settle();
            return Rig.Session.Sent.OfType<KnuBotAnswerListMessage>().Last().DialogOptions.Any(option => option.Text.StartsWith("(offer", StringComparison.Ordinal));
        }

        internal void Answer(string text)
        {
            // A line with no replies closes the chat by itself.
            if (!Rig.Knubot.HasSession(Rig.Player))
                return;
            int option = Rig.Option(text);
            Rig.Inbound(() => Assert.IsTrue(Rig.Knubot.TryAnswer(Rig.Session, Rig.Npc.Identity, option)));
            Rig.Drain();
            Rig.Settle();
        }

        public void Dispose() => Rig.Dispose();
    }

    sealed class Folder : IDisposable
    {
        internal readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aorebirth-knubot-flag-" + Guid.NewGuid().ToString("N"));

        internal Folder()
        {
            Directory.CreateDirectory(Path);
            File.WriteAllText(System.IO.Path.Combine(Path, "Flag.json"), Script);
        }

        public void Dispose() => Directory.Delete(Path, true);
    }
}
