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
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.Teams;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.World;
using ZoneEngine_New.Core.WorldSimulation;

using EventType = AORebirth.Enums.EventType;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// What encounter items and nanos ask for in their own data, run by the engine instead of a script: repeating spawns
/// (team request #207), spawns at fixed spots (#184), a playfield item's spawns once per copy (#204), seasonal spawn points
/// (#206), mission bits set by a nano (#183), pads that test an NPC's hash (#182), a playfield nano's later ticks (#185),
/// hostile nanos around the caster (#193), items that expire (#191), high teleports (#192), announcements (#194).
/// </summary>
[TestClass]
public sealed class EncounterContentTests
{
    const string Mob = "AAAA";
    const string Prop = "PROP";
    const int PropTemplate = 900010;
    const int NanoId = 289611;
    const int ChildId = 281060;

    // ---- #207 ---------------------------------------------------------------------------------------------------------

    static ItemSpell RepeatingSpawn(int count, int interval, params ItemRequirement[] requirements)
    {
        ItemSpell spell = TestNanos.SpawnMonster2(Mob, 1, 0);
        spell.TickCount = count;
        spell.TickInterval = (uint)interval;
        spell.Requirements = [.. requirements];
        return spell;
    }

    [TestMethod]
    public void ANanoThatSpawnsRepeatedlyBringsOneEachIntervalUpToItsCount()
    {
        using var world = new World();
        world.Items.Add(TestNanos.Create(NanoId, durationCentiseconds: 100_000, modifiers: [RepeatingSpawn(3, 1000)]));
        NpcCharacter boss = world.AddNpc(5001);
        DateTime start = DateTime.UtcNow;

        world.Land(boss, NanoId, start);
        Assert.AreEqual(1, world.Mobs, "one as the nano lands");
        NanoRuntime.Tick(boss, start.AddSeconds(5));
        Assert.AreEqual(1, world.Mobs, "none before the interval");
        NanoRuntime.Tick(boss, start.AddSeconds(11));
        Assert.AreEqual(2, world.Mobs, "the second after 10 s");
        NanoRuntime.Tick(boss, start.AddSeconds(21));
        Assert.AreEqual(3, world.Mobs);
        NanoRuntime.Tick(boss, start.AddSeconds(300));
        Assert.AreEqual(3, world.Mobs, "its count is its total: it never makes more");
    }

    [TestMethod]
    public void ARepeatingSpawnStopsWithItsNanoAndWithItsCaster()
    {
        using var world = new World();
        world.Items.Add(TestNanos.Create(NanoId, durationCentiseconds: 100_000, modifiers: [RepeatingSpawn(20, 1000)]));
        NpcCharacter boss = world.AddNpc(5001);
        DateTime start = DateTime.UtcNow;
        world.Land(boss, NanoId, start);
        boss.TryRemoveBuff(NanoId, BuffRemovalReason.Stripped, out _);
        NanoRuntime.Tick(boss, start.AddSeconds(100));

        Assert.AreEqual(1, world.Mobs, "the nano is gone: nothing more comes");
    }

    /// <summary>
    /// Alien Cocoons run Exploding Cocoon Starter 257095 on themselves: it raises their stat 62 every 50 s, and past 3 its
    /// spawn row asks for a lootable alien every 20 s without end. A cocoon left alive must not become a loot farm.
    /// </summary>
    [TestMethod]
    public void AnOpenEndedSpawnNeverRepeats()
    {
        using var world = new World();
        world.Items.Add(TestNanos.Create(NanoId, durationCentiseconds: 60_000, modifiers:
        [
            new ItemSpell
            {
                FunctionType = (int)FunctionType.Hit, Target = (int)ItemTarget.User, TickCount = 5, TickInterval = 5000,
                Arguments = [62, 1, 1, 0], Requirements = []
            },
            RepeatingSpawn(999_999, 2000,
                new ItemRequirement { Operator = (int)Operator.OnSelf },
                new ItemRequirement { StatNumber = 62, Operator = (int)Operator.GreaterThan, Value = 3 })
        ]));
        NpcCharacter cocoon = world.AddNpc(5001);
        DateTime start = DateTime.UtcNow;
        world.Land(cocoon, NanoId, start);
        for (int second = 10; second <= 610; second += 10)
            NanoRuntime.Tick(cocoon, start.AddSeconds(second));

        Assert.IsTrue(cocoon.Stats.GetOrZero((CharacterStat)62) > 3, "the row's requirement never held, so this test proves nothing");
        Assert.AreEqual(0, world.Mobs);
    }

    // ---- #184 ---------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void ADeathSpawnFlaggedAsAFixedSpotStandsThereAndAnUnflaggedOneBesideTheBody()
    {
        foreach ((int flags, double x, double z) in new[] { (1, 30.0, 35.0), (0, 80.0, 45.0) })
        {
            using var world = new World();
            NpcCharacter boss = world.AddNpc(5001, new Vector3(50, 0, 10));
            var item = new Item
            {
                LowId = 286149, HighId = 286149, Quality = 1, Identity = Identity.None,
                Definition = new ItemTemplate
                {
                    Id = 286149, Name = "Botanicus_wallknocker",
                    SpellList = new Dictionary<EventType, List<ItemSpell>>
                    {
                        [EventType.OnTerminate] =
                        [
                            new ItemSpell
                            {
                                FunctionType = (int)FunctionType.DelayedSpawnNpc, Target = (int)ItemTarget.Wearer, TickCount = 1,
                                Arguments = [Mob, 1, 30, 0, 35, 90, 0, 0, flags]
                            }
                        ]
                    }
                }
            };
            Assert.IsTrue(boss.Equipment.Add(1, item));

            world.Spawns.ScheduleEquipmentSpawns(boss, EventType.OnTerminate);
            typeof(SpawnService).GetMethod("SpawnDueItemSpawns", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(world.Spawns, null);

            NpcCharacter add = world.SpawnedMobs.Single();
            Assert.AreEqual(x, add.Position.x, 0.01, "flags " + flags);
            Assert.AreEqual(z, add.Position.z, 0.01, "flags " + flags);
            if (flags == 1)
                Assert.AreEqual(Math.Sin(Math.PI / 4), add.Rotation.y, 0.001, "faced 90 degrees");
        }
    }

    // ---- #204 ---------------------------------------------------------------------------------------------------------

    static ItemTemplate EntryItem(params ItemRequirement[] spawnRequirements) => new()
    {
        Id = PropTemplate, Name = "Playfield Item", Quality = 1,
        SpellList = new Dictionary<EventType, List<ItemSpell>>
        {
            [EventType.OnUse] =
            [
                RepeatingSpawn(1, 0, spawnRequirements),
                new ItemSpell { FunctionType = (int)FunctionType.CastNano, Target = (int)ItemTarget.User, TickCount = 1, Arguments = [NanoId], Requirements = [] }
            ]
        }
    };

    [TestMethod]
    public void APlayfieldItemSpawnsOnceForTheCopyButActsOnEveryArrival()
    {
        using var world = new World(entryItem: true);
        world.Items.Add(TestNanos.Create(NanoId, durationCentiseconds: 6000));
        world.Items.Add(EntryItem());
        Player first = world.AddPlayer(1);
        Player second = world.AddPlayer(2);

        Assert.IsTrue(PlayfieldEntryItems.Run(first, new Logger()));
        Assert.IsTrue(PlayfieldEntryItems.Run(second, new Logger()));
        Assert.IsTrue(PlayfieldEntryItems.Run(first, new Logger()), "a return after death");

        Assert.AreEqual(1, world.Mobs, "one layout, however often anyone arrives");
        Assert.IsTrue(first.TryGetBuff(NanoId, out _));
        Assert.IsTrue(second.TryGetBuff(NanoId, out _), "what the item casts still reaches each arrival");
    }

    [TestMethod]
    public void AnArrivalTheItemTurnsAwayLeavesTheSpawnForTheNextOne()
    {
        using var world = new World(entryItem: true);
        world.Items.Add(TestNanos.Create(NanoId, durationCentiseconds: 6000));
        world.Items.Add(EntryItem(new ItemRequirement
        {
            StatNumber = (int)CharacterStat.Level, Operator = (int)Operator.GreaterThan, Value = 100
        }));
        Player low = world.AddPlayer(1, level: 10);
        Player high = world.AddPlayer(2, level: 200);

        PlayfieldEntryItems.Run(low, new Logger());
        Assert.AreEqual(0, world.Mobs);
        PlayfieldEntryItems.Run(high, new Logger());
        PlayfieldEntryItems.Run(high, new Logger());

        Assert.AreEqual(1, world.Mobs);
    }

    // ---- #206 ---------------------------------------------------------------------------------------------------------

    static GameplaySettings Season(bool enabled, DateTime? start = null, DateTime? end = null) => new()
    {
        Events = new GameplayEvents
        {
            Seasons = new Dictionary<string, GameplaySeason>(StringComparer.OrdinalIgnoreCase)
            {
                ["christmas"] = new() { Enabled = enabled, StartUtc = start, EndUtc = end, Events = ["christmas_all", "christmas_decor"] }
            }
        }
    };

    static int Points(GameplaySettings settings, bool active, params string[] events)
    {
        using var world = new World(settings: settings, point: new PlayfieldSpawnEntry
        {
            HashText = Mob, Position = [20, 0, 20], Radius = 0.001f, MinLevel = 1, MaxLevel = 1, RespawnChance = 100, RespawnTime = 60,
            Extensions = new PlayfieldHashSpawnExtensionBlock
            {
                Events = events.Select(name => new PlayfieldHashSpawnExtensionEvent { Name = name, Active = active }).ToArray()
            }
        });
        return world.Points.Count;
    }

    [TestMethod]
    public void ASeasonBringsItsInactiveSpawnPointsWhileItRunsAndOnlyThem()
    {
        DateTime now = DateTime.UtcNow;
        Assert.AreEqual(0, Points(new GameplaySettings(), false, "christmas_all"), "no season configured: as GameData says");
        Assert.AreEqual(1, Points(Season(true), false, "christmas_all", "christmas_decor"), "the season runs");
        Assert.AreEqual(0, Points(Season(false), true, "christmas_all"), "a season that is off keeps them away, whatever the point says");
        Assert.AreEqual(0, Points(Season(true, start: now.AddDays(1)), false, "christmas_all"), "not started");
        Assert.AreEqual(0, Points(Season(true, end: now.AddDays(-1)), false, "christmas_all"), "over");
        Assert.AreEqual(1, Points(Season(true, now.AddDays(-1), now.AddDays(1)), false, "christmas_all"));
        Assert.AreEqual(0, Points(Season(true), false, "christmas_all", "valentines_all"), "another inactive event still holds it back");
        Assert.AreEqual(0, Points(Season(true), false, "valentines_all"));
        Assert.AreEqual(0, Points(Season(true), false, "halloween_all"), "Halloween keeps its own switch");
    }

    [TestMethod]
    public void ASeasonWithoutNamesOrEndingBeforeItStartsIsRefused()
    {
        string path = Path.Combine(Path.GetTempPath(), "aorebirth-season-" + Guid.NewGuid().ToString("N") + ".json");
        string shipped = File.ReadAllText(Path.Combine(RepositoryConfig(), "Gameplay.json"));
        const string Dates = "\"christmas\": {\n        \"enabled\": false,";
        string text = shipped.Replace("\r\n", "\n", StringComparison.Ordinal);
        StringAssert.Contains(text, Dates);
        try
        {
            File.WriteAllText(path, text.Replace(Dates, Dates + "\"startUtc\":\"2026-12-01T00:00:00Z\",\"endUtc\":\"2027-01-10T00:00:00Z\",", StringComparison.Ordinal));
            GameplaySeason christmas = GameplaySettings.Load(path).Events.Seasons["christmas"];
            CollectionAssert.Contains(christmas.Events.ToList(), "christmas_leets");
            Assert.IsFalse(christmas.IsActive(new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc)), "shipped switched off");

            File.WriteAllText(path, text.Replace(Dates, Dates + "\"startUtc\":\"2026-12-01T00:00:00Z\",\"endUtc\":\"2026-11-01T00:00:00Z\",", StringComparison.Ordinal));
            Assert.ThrowsException<InvalidDataException>(() => GameplaySettings.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    static string RepositoryConfig([CallerFilePath] string file = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "Config"));

    // ---- #183 ---------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void AMissionBitSetByANanoStaysWhenTheNanoEndsAndAnyOtherFlagGoesWithIt()
    {
        using var world = new World();
        const CharacterStat Bits = (CharacterStat)618;
        Assert.IsTrue(MissionBits.IsMissionBitStat((int)Bits));
        world.Items.Add(TestNanos.Create(NanoId, durationCentiseconds: 6000,
            modifiers: [TestNanos.SetFlag(Bits, 16), TestNanos.SetFlag(CharacterStat.PetReq1, 2)]));
        Player player = world.AddPlayer(1);

        world.Land(player, NanoId, DateTime.UtcNow);
        player.Rebase();
        Assert.AreEqual(1 << 16, player.Stats.GetOrZero(Bits, StatDetail.Base) & (1 << 16), "written to the character, so it is saved");
        Assert.AreEqual(4, player.Stats.GetOrZero(CharacterStat.PetReq1) & 4, "held while the nano runs");
        Assert.AreEqual(0, player.Stats.GetOrZero(CharacterStat.PetReq1, StatDetail.Base) & 4);

        Assert.AreNotEqual(BuffRemovalOutcome.NotFound, player.TryRemoveBuff(NanoId, BuffRemovalReason.Stripped, out _));
        player.Rebase();
        Assert.AreEqual(1 << 16, player.Stats.GetOrZero(Bits) & (1 << 16), "the mark outlives the nano");
        Assert.AreEqual(0, player.Stats.GetOrZero(CharacterStat.PetReq1) & 4);
    }

    // ---- #182 ---------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void APadThatTestsAnNpcsHashActsOnThatNpcAndOnNoOther()
    {
        const string Wanted = "NOVI";
        int packed = (Wanted[0] << 24) | (Wanted[1] << 16) | (Wanted[2] << 8) | Wanted[3];
        var pool = new ItemTemplate
        {
            Id = PropTemplate, Name = "Novictum Pool", Quality = 1,
            SpellList = new Dictionary<EventType, List<ItemSpell>>
            {
                [EventType.OnEnter] =
                [
                    new ItemSpell
                    {
                        FunctionType = (int)FunctionType.CastNano, Target = (int)ItemTarget.Wearer, TickCount = 1, Arguments = [NanoId],
                        Requirements = [new ItemRequirement { Operator = (int)Operator.NpcTemplateHash, Value = packed }]
                    }
                ]
            }
        };
        using var world = new World(prop: pool, point: PropPoint());
        world.Items.Add(TestNanos.Create(NanoId, durationCentiseconds: 6000));
        WorldItem placed = world.SpawnProp();
        NpcCharacter wanted = world.AddNpc(5001, new Vector3(70, 0, 20), Wanted);
        NpcCharacter other = world.AddNpc(5002, new Vector3(70, 0, 20), "OTHR");

        world.WalkOnto(wanted, placed.Position);
        world.WalkOnto(other, placed.Position);

        Assert.IsTrue(wanted.TryGetBuff(NanoId, out _), "the pool's nano lands on the NPC it names");
        Assert.IsFalse(other.TryGetBuff(NanoId, out _));
    }

    static PlayfieldSpawnEntry PropPoint() => new()
    {
        HashText = Prop, Position = [20, 0, 20], Radius = 0.001f, MinLevel = 1, MaxLevel = 1, RespawnChance = 100, RespawnTime = 1
    };

    // ---- #185 ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Blue Tower's Ancient Collapse 281060: its rows are all delayed and act on the User, a Hit and a cast of itself. On
    /// retail it went on hitting every player each 10 s; here the tick ran as the tower's, so it stopped after one.
    /// </summary>
    [TestMethod]
    public void APlayfieldNanosLaterTicksHitThePlayerItRunsOnAndKeepItGoing()
    {
        using var world = new World();
        ItemSpell Delayed(FunctionType function, params object[] arguments) => new()
        {
            FunctionType = (int)function, Target = (int)ItemTarget.User, TickCount = 1, TickInterval = 1000, Arguments = [.. arguments], Requirements = []
        };
        world.Items.Add(TestNanos.Create(ChildId, durationCentiseconds: 1001, flags: NanoFlags.NoTimerNotify,
            can: CanFlags.ApplyOnSelf | CanFlags.ApplyOnFriendly,
            modifiers: [Delayed(FunctionType.Hit, (int)CharacterStat.Health, -100, -100, 0), Delayed(FunctionType.CastNano, ChildId)]));
        NpcCharacter tower = world.AddNpc(5001);
        Player player = world.AddPlayer(1);
        DateTime start = DateTime.UtcNow;

        Assert.IsTrue(NanoRuntime.TryApplyPlayfieldLanding(tower, player, ChildId, world.Items, world.Inventory, start, attack: false));
        int health = player.Stats.GetOrZero(CharacterStat.Health);
        for (int pulse = 1; pulse <= 3; pulse++)
        {
            // 10 s after it landed, 10 ms before it ends (a recast lands on the wall clock).
            Assert.IsTrue(player.TryGetBuff(ChildId, out Buff? before));
            NanoRuntime.Tick(player, before!.ExpiresAtUtc.AddMilliseconds(-5));
            Assert.AreEqual(health - 100 * pulse, player.Stats.GetOrZero(CharacterStat.Health), "pulse " + pulse);
            Assert.IsTrue(player.TryGetBuff(ChildId, out Buff? running) && running.IsPlayfieldLanding, "it recast itself on the player");
        }

        Assert.IsFalse(tower.TryGetBuff(ChildId, out _), "the tower never runs it");
        Assert.AreEqual(1000, tower.Stats.GetOrZero(CharacterStat.Health), "nor is hit by it");
    }

    // ---- #193 ---------------------------------------------------------------------------------------------------------

    static NanoSpell Hostile(int id, params ItemSpell[] spells) => TestNanos.Create(id, durationCentiseconds: 2000, attackDelay: 100,
        can: 0, flags: NanoFlags.IsHostile, modifiers: spells);

    static ItemSpell OnUser(FunctionType function, params object[] arguments) => new()
    {
        FunctionType = (int)function, Target = (int)ItemTarget.User, TickCount = 1, Arguments = [.. arguments], Requirements = []
    };

    /// <summary>What an NPC holding <paramref name="nano"/> starts casting in a fight with an enemy this far off.</summary>
    static bool Casts(NanoSpell nano, double distance, bool fighting = true, bool running = false, NanoSpell? others = null)
    {
        using var world = new World();
        world.Items.Add(nano);
        if (others != null)
            world.Items.Add(others);
        world.Items.Add(TestNanos.Create(ChildId, flags: NanoFlags.IsHostile, can: CanFlags.ApplyOnHostile));
        NpcCharacter beast = world.AddNpc(5001, new Vector3(20, 0, 20));
        Player tank = world.AddPlayer(1, at: new Vector3(20 + distance, 0, 20));
        NpcBrain.Create(beast, beast.Position);
        Assert.IsTrue(beast.TryAddUploadedNano(nano.Id));
        if (running)
            world.Land(beast, nano.Id, DateTime.UtcNow);
        if (fighting)
        {
            beast.Brain!.AddThreatFrom(tank, 50f, fromDamage: true);
            beast.SetFightingTarget(tank.Identity);
            Field(beast.Brain, "_currentTarget", tank.Identity);
        }

        object caster = GetField(beast.Brain!, "_nanos");
        caster.GetType().GetMethod("Tick")!.Invoke(caster, [DateTime.UtcNow.AddMinutes(5)]);
        return beast.IsCastingNano;
    }

    [TestMethod]
    public void AnNpcCastsItsHostileSelfOnlyNanosInAFight()
    {
        NanoSpell buff = Hostile(246752, OnUser(FunctionType.CastNano, ChildId));
        Assert.IsTrue(buff.IsHostile && buff.IsSelfOnly, "the test nano is not of the kind the request is about");

        Assert.IsTrue(Casts(buff, 5), "Hit me hit you: a buff on itself");
        Assert.IsFalse(Casts(buff, 5, fighting: false), "never outside a fight");
        Assert.IsFalse(Casts(buff, 5, running: true), "not over itself while it runs");

        NanoSpell area = Hostile(245480, OnUser(FunctionType.AreaCastNano, ChildId, 10));
        Assert.IsTrue(Casts(area, 5), "Ring of Fire with the enemy inside it");
        Assert.IsFalse(Casts(area, 20), "wasted on an enemy outside its radius");
    }

    [TestMethod]
    public void AnNpcNeverCastsAHostileSelfOnlyNanoThatBringsMonsters()
        => Assert.IsFalse(Casts(Hostile(149993, OnUser(FunctionType.SpawnMonster2, Mob, 1, 0)), 5),
            "nothing would bound how many it makes, nor their loot");

    /// <summary>Figment of Imagination 152800 (Neleb the Deranged): the monsters come from the nanos it casts by chance.</summary>
    [TestMethod]
    public void AnNpcNeverCastsAHostileSelfOnlyNanoWhoseChildBringsMonsters()
    {
        NanoSpell child = Hostile(152790, OnUser(FunctionType.SpawnMonster2, Mob, 1, 0));
        Assert.IsFalse(Casts(Hostile(152800, OnUser(FunctionType.CastChance, 152790, 25)), 5, others: child));
        Assert.IsFalse(Casts(Hostile(152800, OnUser(FunctionType.CastNano, 152790)), 5, others: child));
        Assert.IsTrue(Casts(Hostile(152800, OnUser(FunctionType.CastChance, ChildId, 25)), 5, others: child), "a harmless child is fine");
    }

    [TestMethod]
    public void AnAnnouncementIsNotRepeatedWithinAQuarterOfAnHour()
    {
        var announcements = new ServerAnnouncements(new Lazy<PlayfieldManager>(() => throw new InvalidOperationException()), new Logger());
        DateTime now = DateTime.UtcNow;
        Assert.IsTrue(announcements.MaySay("Father Time enters this plane.", now));
        Assert.IsFalse(announcements.MaySay("Father Time enters this plane.", now.AddMinutes(10)), "he spawned again with his playfield");
        Assert.IsTrue(announcements.MaySay("Father Time is no longer immortal.", now.AddMinutes(10)), "another line");
        Assert.IsTrue(announcements.MaySay("Father Time enters this plane.", now.AddMinutes(16)));
    }

    // ---- #191 ---------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void AWorldItemWithALifetimeLeavesWhenItIsUpAndItsPointBringsItBack()
    {
        var breeze = new ItemTemplate { Id = PropTemplate, Name = "Cleansing Breeze", Quality = 1 };
        breeze.Stats[CharacterStat.TimeExist] = 300;
        using var world = new World(prop: breeze, point: PropPoint());
        WorldItem first = world.SpawnProp();
        Assert.AreEqual(3, (first.ExpiresAtUtc!.Value - DateTime.UtcNow).TotalSeconds, 0.5, "TimeExist 300 is three seconds");

        world.Expire();
        Assert.AreSame(world.Playfield, first.Playfield, "not before its time");
        typeof(WorldItem).GetProperty(nameof(WorldItem.ExpiresAtUtc))!.SetValue(first, DateTime.UtcNow.AddSeconds(-1));
        world.Expire();
        Assert.IsNull(first.Playfield, "gone when its time is up");
        HashSpawnPoint point = world.Points.Single();
        Assert.AreEqual(0, point.MemberCount);

        point.NextSpawnTime = DateTime.UtcNow.AddSeconds(-1);
        WorldItem second = world.SpawnProp();
        Assert.AreNotSame(first, second, "the point's respawn timer brings the next one");
    }

    [TestMethod]
    public void AWorldItemWithNoLifetimeStays()
    {
        foreach (int? time in new int?[] { null, -1, 0 })
        {
            var item = new ItemTemplate { Id = PropTemplate, Name = "Fence", Quality = 1 };
            if (time is int timeExist)
                item.Stats[CharacterStat.TimeExist] = timeExist;
            using var world = new World(prop: item, point: PropPoint());
            Assert.IsNull(world.SpawnProp().ExpiresAtUtc, "TimeExist " + time);
        }
    }

    // ---- #192 ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Notum Grenade 267419 throws Brigadier Crux's tank to (3184, 400, 501) in Belial Forest. The floor under a landing
    /// is only taken within 2.5 m, so the height is kept and the client falls. On the real playfield's ground.
    /// </summary>
    [TestMethod]
    public void ATeleportHighAboveTheGroundKeepsItsHeight()
    {
        const int BelialForest = 605;
        var data = new GameDataStore(new Logger());
        if (data.GetPlayfieldGeometry(BelialForest).Collision?.Terrain is not { } terrain)
        {
            Assert.Inconclusive("The runtime GameData has no ground for playfield 605.");
            return;
        }

        DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
        using var simulation = PlayfieldWorldSimulation.Create(BelialForest, data.GetPlayfieldGeometry(BelialForest),
            data.GetPlayfieldMetaData(BelialForest), DestinationsCatalog.Instance, data, new Logger());
        using var world = new World(simulation: simulation);
        Player tank = world.AddPlayer(1);

        Assert.IsTrue(ItemUseFunctions.TeleportTo(tank, 0, new Vector3(3184, 400, 501)));
        Assert.AreEqual(400, tank.Position.y, 0.01, "thrown into the sky, not put at the boss's feet");

        Assert.IsTrue(terrain.TryGetHeight(3184, 501, out float ground));
        Assert.IsTrue(ItemUseFunctions.TeleportTo(tank, 0, new Vector3(3184, ground + 1, 501)));
        Assert.AreEqual(ground, tank.Position.y, 1.0, "a landing near the ground still stands on it");
    }

    // ---- #194 ---------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void AnNpcsAnnouncementReachesEveryPlayerAndAPlayersReachesNobody()
    {
        using var world = new World();
        NpcCharacter boss = world.AddNpc(5001);
        Player[] players = [world.AddPlayer(1), world.AddPlayer(2)];
        world.Items.Add(TestNanos.Create(NanoId, durationCentiseconds: 500,
            modifiers: [OnUser(FunctionType.Announcement, "Father Time is immortal!", 0, 0, 0, 1)],
            terminate: [OnUser(FunctionType.Announcement, "Father Time is no longer immortal.", 0, 0, 0, 1)]));
        int Heard(Player player, string text) => ((Session)player.Session!).Sent.OfType<ChatTextMessage>().Count(m => m.Text == text);
        DateTime start = DateTime.UtcNow;

        world.Land(boss, NanoId, start);
        foreach (Player player in players)
            Assert.AreEqual(1, Heard(player, "Father Time is immortal!"));
        NanoRuntime.Tick(boss, start.AddSeconds(6));
        foreach (Player player in players)
            Assert.AreEqual(1, Heard(player, "Father Time is no longer immortal."));

        world.Land(players[0], NanoId, start);
        Assert.AreEqual(1, Heard(players[1], "Father Time is immortal!"), "a player cannot speak to the whole server with it");
    }

    // ------------------------------------------------------------------------------------------------------------------

    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Field(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    static object GetField(object target, string name)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    /// <summary>
    /// An outdoor playfield with hash spawning, locality and soft triggers over a content folder of its own, as
    /// <see cref="NpcWalkInFenceTests"/> builds one, with one spawn point at most and one world item template.
    /// </summary>
    sealed class World : IDisposable
    {
        const int PlayfieldId = 4374;
        readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-encounter-test-" + Guid.NewGuid().ToString("N"));
        readonly ServiceProvider _services;
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly HashSet<int> _own = [];

        internal World(ItemTemplate? prop = null, PlayfieldSpawnEntry? point = null, GameplaySettings? settings = null,
            bool entryItem = false, PlayfieldWorldSimulation? simulation = null)
        {
            string spawns = Path.Combine(_root, "Playfields", PlayfieldId.ToString(), "Spawns.json");
            Directory.CreateDirectory(Path.GetDirectoryName(spawns)!);
            File.WriteAllText(Path.Combine(_root, "NpcTemplates.json"),
                "{\"" + Mob + "\":{\"Templates\":[{\"Name\":\"Diagnostic fixture\",\"Level\":1,\"Stats\":{\"54\":1}}]}}");
            File.WriteAllText(Path.Combine(_root, "ItemTemplates.json"), "{\"" + Prop + "\":{\"Templates\":[" + PropTemplate + "]}}");
            File.WriteAllText(Path.Combine(_root, "DynelCollision.json"),
                "{\"SchemaVersion\":1,\"PlayerSphere\":{\"Radius\":0.25075,\"CenterY\":0.25075},\"Templates\":{},\"Meshes\":{}}");
            File.WriteAllText(spawns, JsonSerializer.Serialize(new PlayfieldSpawnsData
            {
                SchemaVersion = 1, PlayfieldId = PlayfieldId, Spawns = point == null ? [] : [point]
            }));

            settings ??= new GameplaySettings();
            var rules = new Dictionary<int, PlayfieldRule>();
            if (entryItem)
                rules.Add(PlayfieldId, new PlayfieldRule { EntryItem = PropTemplate });
            if (prop != null)
                Items.Add(prop);
            Field(_manager, "_sync", new Lock());
            Field(_manager, "_playersByCharacterId", new Dictionary<int, Player>());
            Field(_manager, "<UnloadedSpawns>k__BackingField",
                Activator.CreateInstance(typeof(PlayfieldManager).GetField("<UnloadedSpawns>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.FieldType, true)!);
            Field(Playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
            Field(Playfield, "<ResourceId>k__BackingField", PlayfieldId);
            Field(Playfield, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Field(Playfield, "_lifecycleSync", new Lock());
            Field(Playfield, "_tickSync", new Lock());
            Field(Playfield, "<FightModes>k__BackingField", DistrictFightModes.None);
            // The test's thread is the playfield's tick.
            ((Lock)GetField(Playfield, "_tickSync")).Enter();
            var data = new GameDataStore(new Logger(), null, _root);
            Locality = new PlayfieldLocality(PlayfieldId, new PlayfieldMetaData
            {
                SchemaVersion = 1, TilemapFormat = PlayfieldMetaData.ChunkedGroundFormat, TilemapResource = 1, Width = 100, Height = 100, TileSize = 1f
            });
            Simulation = simulation ?? PlayfieldWorldSimulation.Create(PlayfieldId, new PlayfieldGeometryData(), null, DestinationsCatalog.Instance,
                data, new Logger());
            var minter = new HashItemMinter(data, Items, Items);
            _services = new ServiceCollection()
                .AddSingleton(Registry).AddSingleton(Locality).AddSingleton<IGameData>(data).AddSingleton(Inventory)
                .AddSingleton<IItemBuilder>(Items).AddSingleton<IItemTemplateCatalog>(Items)
                .AddSingleton(new WorldSimulationAccess { Instance = Simulation })
                .AddSingleton(new InventoryMoveService(new Logger(), Blank<InventoryFlushService>(), Blank<InventoryActionService>()))
                .AddSingleton(new NpcContentActivationService(Playfield, Registry, Locality, Items, Items, data))
                .AddSingleton(settings).AddSingleton(new PlayfieldRuleCatalog(rules)).AddSingleton(_manager)
                .AddSingleton(new TeamService(dispatchOnOwner: (_, action) => action()))
                .AddSingleton(new ServerAnnouncements(new Lazy<PlayfieldManager>(_manager), new Logger()))
                .AddSingleton(_ => Spawns).AddSingleton(_ => System)
                .BuildServiceProvider();
            Field(Playfield, "_serviceProvider", _services);
            Spawns = new SpawnService(_services, Registry, new Logger(), Playfield, _manager, data, Items, minter,
                Blank<InventoryFlushService>(), Blank<TradeService>(), Blank<CharacterSnapshotService>());
            System = new HashSpawnSystem(Playfield, Spawns, data, new Logger(), settings);
            System.Initialize(Locality);
        }

        internal Items Items { get; } = new();
        internal IInventoryRepository Inventory { get; } = NullProxy<IInventoryRepository>.Create();
        internal Playfield Playfield { get; } = Blank<Playfield>();
        internal DynelRegistry Registry { get; } = new();
        internal PlayfieldLocality Locality { get; }
        internal PlayfieldWorldSimulation Simulation { get; }
        internal SpawnService Spawns { get; }
        internal HashSpawnSystem System { get; }

        internal List<HashSpawnPoint> Points => (List<HashSpawnPoint>)GetField(System, "_allPoints");

        /// <summary>The NPCs the engine spawned: not the ones a test placed.</summary>
        internal IEnumerable<NpcCharacter> SpawnedMobs
        {
            get
            {
                var all = new List<Dynel>();
                Registry.CopyDynels(all);
                return all.OfType<NpcCharacter>().Where(npc => !_own.Contains(npc.Identity.Instance));
            }
        }

        internal int Mobs => SpawnedMobs.Count();

        internal void Land(Character target, int nanoId, DateTime at)
            => NanoRuntime.TryApplyImmediate(target, target, nanoId, Items, Inventory, at, gmApply: true);

        internal WorldItem SpawnProp()
        {
            HashSpawnPoint point = Points.Single();
            typeof(HashSpawnSystem).GetMethod("OnCellTick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(System, [point.CellId]);
            return point.MembersSnapshot().OfType<WorldItem>().Single();
        }

        internal void Expire()
        {
            var all = new List<Dynel>();
            Registry.CopyDynels(all);
            typeof(SpawnService).GetMethod("DespawnExpiredWorldItems", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Spawns, [all]);
        }

        internal Player AddPlayer(int id, int level = 60, Vector3? at = null)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), Items) { FirstName = "Tester" + id };
            player.Inventory.Apply(new CharacterHydrationResult(), id, Items);
            SetUp(player, level);
            var session = new Session();
            session.BindPlayer(player);
            player.Session = session;
            Place(player, at ?? new Vector3(60, 0, 20));
            _manager.RegisterPlayer(player);
            return player;
        }

        internal NpcCharacter AddNpc(int instance, Vector3? at = null, string hash = "OWNR")
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, Items)
            {
                Name = "Encounter NPC", Attackable = true, SpawnHash = hash, MobTemplate = new MobTemplate { Hash = hash }
            };
            SetUp(npc, 60);
            npc.Stats.Set(CharacterStat.Side, 3);
            _own.Add(instance);
            Place(npc, at ?? new Vector3(60, 0, 20));
            return npc;
        }

        static void SetUp(Character character, int level)
        {
            foreach (StatDetail detail in new[] { StatDetail.Base })
            {
                character.Stats.Set(CharacterStat.Level, level, detail);
                character.Stats.Set(CharacterStat.MaxNCU, 500, detail);
                character.Stats.Set(CharacterStat.MaxHealth, 1000, detail);
                character.Stats.Set(CharacterStat.Health, 1000, detail);
            }
        }

        void Place(Character character, Vector3 at)
        {
            character.Playfield = Playfield;
            character.Position = at;
            Registry.Register(character);
            Locality.RegisterDynel(character);
        }

        internal void WalkOnto(Character character, Vector3 at)
        {
            Simulation.TickSoftTriggers(Playfield, 0.1);
            Locality.Tick(0.1);
            character.Position = new Vector3(at.x, at.y, at.z);
            Simulation.TickSoftTriggers(Playfield, 0.1);
            Locality.Tick(0.1);
        }

        public void Dispose()
        {
            ((Lock)GetField(Playfield, "_tickSync")).Exit();
            Simulation.Dispose();
            _services.Dispose();
            Directory.Delete(_root, true);
        }
    }

    sealed class Session : IZoneSession
    {
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        internal readonly List<MessageBody> Sent = [];
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void SendIntrazoneTeleport(Vector3 landing, AORebirth.Core.Vector.Quaternion heading, int destinationKey) { }
        public void Close() => State = SessionState.Closed;
    }

    /// <summary>Answers every call with the default value: for services the spawn path resolves but this fence never uses.</summary>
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
        public void Error(Exception exception, string message) => Console.WriteLine("ERROR " + message + " " + exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    /// <summary>The templates and nanos a test adds; anything else is an empty item.</summary>
    sealed class Items : IItemBuilder, IItemTemplateCatalog
    {
        readonly Dictionary<int, ItemTemplate> _templates = [];
        int _next = 700000;

        internal void Add(ItemTemplate template) => _templates[template.Id] = template;

        public bool TryGet(int aoid, out ItemTemplate template) => _templates.TryGetValue(aoid, out template!);

        public ItemTemplate Require(int aoid) => TryGet(aoid, out ItemTemplate template) ? template : throw new KeyNotFoundException(aoid.ToString());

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

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality)
            => TryGet(lowId, out ItemTemplate template) ? template : new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
