namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using AORebirth.Core.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Metrics;
using ZoneEngine_New.Core.Quests.Dungeons;

/// <summary>
/// Mission acceptance runs on the playfield tick, and planning a dungeon's layout generated up to ten layouts there
/// (20-155 ms live). The pool searches plans off the tick so an accept takes one ready; these tests pin how it fills,
/// hands plans out once, and drops them on reload.
/// </summary>
[TestClass]
public sealed class DungeonLayoutPlanPoolTests
{
    static readonly DungeonLayoutPlanPool.Key Solo = new("386,388", 1, 12, 16, 0, 20);
    static readonly DungeonLayoutPlanPool.Key Team = new("386", 3, 8, 12, 50, 20);

    /// <summary>Runs fills by hand so a test sees the pool before and after each one.</summary>
    sealed class Scheduler
    {
        public readonly Queue<Action> Pending = new();
        public void Schedule(Action work) => Pending.Enqueue(work);
        public int RunAll()
        {
            int ran = 0;
            while (Pending.TryDequeue(out Action? work)) { work(); ran++; }
            return ran;
        }
    }

    static DungeonLayoutPlanPool Pool(Scheduler scheduler, Func<DungeonLayoutPlanPool.Key, int, LayoutPlanSearch?>? search = null,
        List<(DungeonLayoutPlanPool.Key Key, int Seed)>? searches = null)
        => new((key, seed) =>
        {
            searches?.Add((key, seed));
            return search != null ? search(key, seed) : new LayoutPlanSearch(seed, key.StyleIds()[0], 7, 0);
        }, null, scheduler.Schedule);

    [TestMethod]
    public void AFirstRequestMissesOnTheTickAndFillsOffItForTheNextAccept()
    {
        var scheduler = new Scheduler();
        var searches = new List<(DungeonLayoutPlanPool.Key, int)>();
        DungeonLayoutPlanPool pool = Pool(scheduler, searches: searches);

        Assert.IsFalse(pool.TryTake(Solo, out _), "nothing is ready before the first fill");
        Assert.AreEqual(0, searches.Count, "the tick thread searched nothing through the pool");
        Assert.AreEqual(1, scheduler.Pending.Count, "one fill was scheduled");

        scheduler.RunAll();
        Assert.AreEqual(DungeonLayoutPlanPool.DepthPerKey, pool.ReadyCount(Solo));
        Assert.AreEqual(DungeonLayoutPlanPool.DepthPerKey, searches.Count);
        Assert.IsTrue(pool.TryTake(Solo, out LayoutPlanSearch plan));
        Assert.AreEqual(386, plan.StyleId);
        Assert.AreEqual(7, plan.FloorSize);
    }

    [TestMethod]
    public void PlansAreHandedOutOnceAndEachTakeTopsThePoolUp()
    {
        var scheduler = new Scheduler();
        DungeonLayoutPlanPool pool = Pool(scheduler);
        pool.TryTake(Team, out _);
        scheduler.RunAll();

        var seeds = new HashSet<int>();
        for (int i = 0; i < DungeonLayoutPlanPool.DepthPerKey; i++)
        {
            Assert.IsTrue(pool.TryTake(Team, out LayoutPlanSearch plan), "take " + i);
            Assert.IsTrue(seeds.Add(plan.Seed), "a plan was handed out twice");
            // Every take below depth schedules at most one fill at a time; running it restores the depth.
            Assert.AreEqual(1, scheduler.Pending.Count);
            scheduler.RunAll();
            Assert.AreEqual(DungeonLayoutPlanPool.DepthPerKey, pool.ReadyCount(Team));
        }
    }

    [TestMethod]
    public void OneFillRunsAtATimePerRequest()
    {
        var scheduler = new Scheduler();
        DungeonLayoutPlanPool pool = Pool(scheduler);
        pool.TryTake(Solo, out _);
        pool.TryTake(Solo, out _);
        pool.TryTake(Solo, out _);
        Assert.AreEqual(1, scheduler.Pending.Count, "misses while a fill is pending do not stack fills");
        scheduler.RunAll();
        Assert.AreEqual(DungeonLayoutPlanPool.DepthPerKey, pool.ReadyCount(Solo));
    }

    [TestMethod]
    public void RequestsAreKeptApartByEveryFieldTheRoomCountDependsOn()
    {
        var scheduler = new Scheduler();
        DungeonLayoutPlanPool pool = Pool(scheduler);
        pool.TryTake(Solo, out _);
        pool.TryTake(Team, out _);
        scheduler.RunAll();
        Assert.IsTrue(pool.TryTake(Solo, out LayoutPlanSearch solo));
        Assert.IsTrue(pool.TryTake(Team, out LayoutPlanSearch team));
        Assert.AreEqual(386, solo.StyleId);
        Assert.AreEqual(386, team.StyleId);
        Assert.AreEqual(0, pool.ReadyCount(Solo with { Highest = 17 }), "a different room range is a different request");
        Assert.AreEqual(0, pool.ReadyCount(Solo with { LockedDoorChancePercent = 0 }), "a different door chance is a different request");
    }

    [TestMethod]
    public void ClearDropsReadyPlansAndAFillInFlightAddsNothingBack()
    {
        var scheduler = new Scheduler();
        DungeonLayoutPlanPool pool = Pool(scheduler);
        pool.TryTake(Solo, out _);
        scheduler.RunAll();
        Assert.AreEqual(DungeonLayoutPlanPool.DepthPerKey, pool.ReadyCount(Solo));

        pool.TryTake(Solo, out _);
        Assert.AreEqual(1, scheduler.Pending.Count, "a fill is pending for the taken plan");
        pool.Clear();
        scheduler.RunAll();
        Assert.AreEqual(0, pool.ReadyCount(Solo), "a reload drops plans searched against the old definitions");
        Assert.IsFalse(pool.TryTake(Solo, out _), "after a clear the request is new again");
        scheduler.RunAll();
        Assert.AreEqual(DungeonLayoutPlanPool.DepthPerKey, pool.ReadyCount(Solo));
    }

    [TestMethod]
    public void AFillStopsWhenTheSearchCannotPlanAndAcceptsKeepSearchingOnTheTick()
    {
        var scheduler = new Scheduler();
        DungeonLayoutPlanPool pool = Pool(scheduler, search: (_, _) => null);
        pool.TryTake(Solo, out _);
        scheduler.RunAll();
        Assert.AreEqual(0, pool.ReadyCount(Solo));
        Assert.IsFalse(pool.TryTake(Solo, out _));
        Assert.AreEqual(1, scheduler.Pending.Count, "the next miss tries to fill again");
    }

    [TestMethod]
    public void AThrowingSearchIsContainedAndTheFillFlagIsReleased()
    {
        var scheduler = new Scheduler();
        int calls = 0;
        DungeonLayoutPlanPool pool = Pool(scheduler, search: (key, seed) =>
            ++calls == 1 ? throw new InvalidOperationException("style missing") : new LayoutPlanSearch(seed, 386, 7, 0));
        pool.TryTake(Solo, out _);
        scheduler.RunAll();
        Assert.AreEqual(0, pool.ReadyCount(Solo));
        Assert.IsFalse(pool.TryTake(Solo, out _));
        Assert.AreEqual(1, scheduler.RunAll(), "the fill flag was released, so the next miss fills again");
        Assert.AreEqual(DungeonLayoutPlanPool.DepthPerKey, pool.ReadyCount(Solo));
    }

    [TestMethod]
    public void BeyondTheRequestCapNewRequestsAreNotRemembered()
    {
        var scheduler = new Scheduler();
        DungeonLayoutPlanPool pool = Pool(scheduler);
        for (int i = 0; i < DungeonLayoutPlanPool.MaxKeys; i++)
            pool.TryTake(Solo with { Highest = 100 + i }, out _);
        scheduler.RunAll();
        var extra = Solo with { Highest = 999 };
        Assert.IsFalse(pool.TryTake(extra, out _));
        Assert.AreEqual(0, scheduler.Pending.Count, "no fill for a request past the cap");
        Assert.AreEqual(0, pool.ReadyCount(extra));
        Assert.AreEqual(DungeonLayoutPlanPool.DepthPerKey, pool.ReadyCount(Solo with { Highest = 100 }), "remembered requests still serve");
    }

    [TestMethod]
    public void TheKeyRoundTripsItsStyles()
    {
        int[] styles = [386, 388, 1234];
        var key = new DungeonLayoutPlanPool.Key(DungeonLayoutPlanPool.Key.StylesText(styles), 1, 1, 2, 0, 0);
        CollectionAssert.AreEqual(styles, key.StyleIds());
    }

    /// <summary>
    /// Against the runtime GameData: the second accept of a layout request takes a ready plan and still freezes a layout
    /// whose rooms per floor land in the request's range, with its seed and plan consistent for the later build.
    /// </summary>
    [TestMethod]
    public void AcceptsAfterTheFirstTakeReadyPlansThatBuildInsideTheRoomRange()
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !System.IO.File.Exists(System.IO.Path.Combine(root, "Missions", "Missions.json")))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (Missions.json, Dungeons).");

        var logger = new QuietLogger();
        var data = new GameDataStore(logger, null, root!);
        var generator = new DungeonLayoutGenerator(data, logger);
        if (!generator.IsAvailable)
        {
            // The dataset itself failed to load (2026-11-29: the dev GameData's Missions.json named NPC templates it does
            // not have); that is a content problem the sibling dungeon tests share, not this pool's.
            Assert.Inconclusive("The dungeon generator is unavailable with this GameData: " + string.Join(" | ", logger.Errors));
            return;
        }
        MissionDefinition definition = generator.Mission("rkSolo") ?? throw new AssertFailedException("Missions.json has no rkSolo mission.");
        ResolvedDungeon first = generator.Resolve(definition.Dungeon, 100, out string? problem)
            ?? throw new AssertFailedException("rkSolo does not resolve at QL 100: " + (problem ?? "?"));
        if (first.Layout.Rooms is not [int lowest, int highest])
        {
            Assert.Inconclusive("rkSolo has no room range; the pool only serves ranged layouts.");
            return;
        }

        var parameters = new QuestDungeonParameters { Seed = 12345, Quality = 100, EntranceInstance = unchecked((int)0xC00010F4) };
        Assert.IsTrue(generator.ConfigureNewDungeon(parameters, first, tokenReward: false, playerSide: 0, out problem), problem);

        var waited = Stopwatch.StartNew();
        while (generator.ReadyPlans(first.Layout) == 0 && waited.Elapsed < TimeSpan.FromSeconds(30))
            Thread.Sleep(50);
        Assert.IsTrue(generator.ReadyPlans(first.Layout) > 0, "the first accept started an off-tick fill that readied plans");

        ResolvedDungeon second = generator.Resolve(definition.Dungeon, 100, out problem) ?? throw new AssertFailedException(problem ?? "?");
        var pooledAccept = new QuestDungeonParameters { Seed = 777, Quality = 100, EntranceInstance = unchecked((int)0xC00010F4) };
        Assert.IsTrue(generator.ConfigureNewDungeon(pooledAccept, second, tokenReward: false, playerSide: 0, out problem), problem);
        Assert.AreNotEqual(777, pooledAccept.Seed, "the ready plan's seed became the mission's seed");
        Assert.IsNotNull(pooledAccept.LayoutPlan);
        Assert.IsTrue(pooledAccept.LayoutPlan!.IsValid);
        Assert.IsTrue(generator.TryGenerate(pooledAccept, out DungeonLayout layout), "the frozen plan builds");
        int floors = pooledAccept.LayoutPlan.FloorCount;
        int roomFloors = layout.BossRoomIndex == null ? floors : Math.Max(1, floors - 1);
        int perFloor = (layout.Generator.Rooms?.Count ?? 0) / roomFloors;
        Assert.IsTrue(perFloor >= lowest && perFloor <= highest,
            "rooms per floor " + perFloor + " outside " + lowest + "-" + highest + " from a pooled plan");
    }

    sealed class QuietLogger : IZoneLogger
    {
        public readonly List<string> Errors = new();
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) => Errors.Add(message);
        public void Error(Exception exception, string message) => Errors.Add(message + ": " + exception.Message);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }
}

/// <summary>
/// The watchdog channel told GMs which stage a slow tick was in even when the whole tick was a garbage-collector pause,
/// sending them after NPC brains that cost under a millisecond. A pause that covers the tick is now named as the cause.
/// </summary>
[TestClass]
public sealed class WatchdogSlowTickNoticeTests
{
    /// <summary>The notice without its AOML color tags, as a reader sees it.</summary>
    static string Plain(SlowTick slow, int suppressed)
        => System.Text.RegularExpressions.Regex.Replace(WatchdogFeed.SlowTickText(slow, suppressed), "<[^>]+>", string.Empty);

    static SlowTick Slow(double tickMs, double gcPauseMs, int gen1 = 0, int gen2 = 0) => new(
        new DateTime(2026, 11, 29, 3, 24, 0, DateTimeKind.Utc), 655, tickMs, 31.25, "heat.cellspawn", 2678, null, tickMs - 0.5, 398)
    {
        GcPauseMs = gcPauseMs,
        GcCollections = gcPauseMs > 0 ? 1 : 0,
        GcGen1 = gen1,
        GcGen2 = gen2
    };

    [TestMethod]
    public void APauseThatCoversTheTickIsNamedAsTheCauseWithTheStageItInterrupted()
    {
        SlowTick slow = Slow(61.3, 60.1, gen1: 1);
        Assert.IsTrue(WatchdogFeed.IsGcPause(slow));
        string text = Plain(slow, 0);
        StringAssert.Contains(text, "gc pause ");
        StringAssert.Contains(text, "60.1ms");
        StringAssert.Contains(text, "gen1");
        StringAssert.Contains(text, "during heat.cellspawn");
        Assert.IsFalse(text.Contains("worst ", StringComparison.Ordinal), "the stage is not blamed for the pause");
    }

    [TestMethod]
    public void AShortPauseInsideALongStageStillBlamesTheStage()
    {
        SlowTick slow = Slow(103.5, 9.7);
        Assert.IsFalse(WatchdogFeed.IsGcPause(slow));
        string text = Plain(slow, 2);
        StringAssert.Contains(text, "worst heat.cellspawn");
        StringAssert.Contains(text, "gc ");
        StringAssert.Contains(text, "9.70ms");
        StringAssert.Contains(text, "+2 more");
    }

    [TestMethod]
    public void NoPauseMeansNoGcText()
    {
        string text = Plain(Slow(34.7, 0), 0);
        Assert.IsFalse(text.Contains("gc", StringComparison.Ordinal));
        StringAssert.Contains(text, "worst heat.cellspawn");
    }
}
