namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using AORebirth.Core.GameData;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Playfield;

/// <summary>
/// What a playfield thread costs between its ticks, and playfield files read by one thread while others tick: the
/// heartbeat sleeps to its next tick (it spun the last 1-2 ms, 4% of a core for every loaded playfield) and still keeps
/// its rate, and a geometry read holds up nobody asking for another playfield's cached files.
/// </summary>
[TestClass]
public sealed class PlayfieldTickCostTests
{
    [TestMethod]
    public void TheHeartbeatSleepsPastItsDueTimeNeverShortOfIt()
    {
        long millisecond = Stopwatch.Frequency / 1000;
        Assert.AreEqual(1, PlayfieldHeartbeat.WaitMilliseconds(1));
        Assert.AreEqual(1, PlayfieldHeartbeat.WaitMilliseconds(millisecond));
        Assert.AreEqual(2, PlayfieldHeartbeat.WaitMilliseconds(millisecond + 1));
        Assert.AreEqual(32, PlayfieldHeartbeat.WaitMilliseconds((long)(31.25 * millisecond)));
    }

    [TestMethod]
    [Timeout(20000)]
    public void TheHeartbeatKeepsItsRateAndStopsAtOnce()
    {
        var gaps = new List<double>();
        var clock = Stopwatch.StartNew();
        var heartbeat = new PlayfieldHeartbeat(new Identity { Type = IdentityType.Playfield2, Instance = 900001 }, delta => gaps.Add(delta));
        Thread.Sleep(3000);
        double seconds = clock.Elapsed.TotalSeconds;
        var stop = Stopwatch.StartNew();
        heartbeat.Dispose();
        Assert.IsTrue(stop.ElapsedMilliseconds < 500, "It stops without waiting a tick out: " + stop.ElapsedMilliseconds + " ms");

        double rate = gaps.Count / seconds;
        Assert.IsTrue(rate > heartbeat.TickRate * 0.9 && rate < heartbeat.TickRate * 1.1, "ticks per second: " + rate);
        // Every tick is given the time that really passed, so no movement or timer runs slow or fast.
        Assert.AreEqual(seconds, gaps.Sum(), 0.15);
    }

    const int Borealis = 800, NewlandDesert = 565;

    [TestMethod]
    [Timeout(60000)]
    public void GeometryIsReadOnceSaysWhenItIsInMemoryAndIsReadAgainAfterARelease()
    {
        GameDataStore data = Store();
        Assert.IsFalse(data.IsPlayfieldGeometryLoaded(Borealis));
        PlayfieldGeometryData[] read = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => data.GetPlayfieldGeometry(Borealis)))).Result;
        Assert.IsTrue(read.All(geometry => ReferenceEquals(geometry, read[0])), "Four callers share one read.");
        Assert.IsTrue(data.IsPlayfieldGeometryLoaded(Borealis));
        Assert.IsFalse(data.IsPlayfieldGeometryLoaded(NewlandDesert));

        data.ReleasePlayfieldCache(Borealis);
        Assert.IsFalse(data.IsPlayfieldGeometryLoaded(Borealis));
        Assert.AreNotSame(read[0], data.GetPlayfieldGeometry(Borealis));
    }

    [TestMethod]
    [Timeout(60000)]
    public void ATickAskingForCachedFilesDoesNotWaitForAnotherPlayfieldsRead()
    {
        GameDataStore data = Store();
        object? cached = data.GetPlayfieldMetaData(Borealis);
        // Held as a read under way holds it.
        object reading = typeof(GameDataStore).GetField("_geometryReadSync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(data)!;
        Task<PlayfieldGeometryData> slow;
        lock (reading)
        {
            slow = Task.Run(() => data.GetPlayfieldGeometry(NewlandDesert));
            Thread.Sleep(50);
            Task<bool> tick = Task.Run(() => ReferenceEquals(cached, data.GetPlayfieldMetaData(Borealis))
                && !data.IsPlayfieldGeometryLoaded(NewlandDesert));
            Assert.IsTrue(tick.Wait(TimeSpan.FromSeconds(5)), "A tick waited for another playfield's files.");
            Assert.IsTrue(tick.Result);
        }
        Assert.IsNotNull(slow.Result);
    }

    static GameDataStore Store()
    {
        var data = new GameDataStore(new NpcScriptNoRouteWalkTests.RecordingLogger());
        if (!System.IO.File.Exists(GameDataPaths.ResolveFile(data.RootPath, GameDataPaths.PlayfieldDynelsRelativePath(Borealis))))
            Assert.Inconclusive("The runtime GameData at " + data.RootPath + " has no playfield " + Borealis);
        return data;
    }
}
