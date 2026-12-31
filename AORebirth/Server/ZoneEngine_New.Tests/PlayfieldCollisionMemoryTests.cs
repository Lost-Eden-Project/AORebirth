namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Threading;
    using System.Threading.Tasks;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using N3Lite;
    using N3Lite.Surfaces;

    using AORebirth.World.Collision;
    using AORebirth.World.Pathfinding;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.WorldSimulation;

    /// <summary>
    /// A playfield's collision memory sits outside the GC heap, so nothing but the unload gives it back: every way a
    /// world ends must, and a sight line or a body still using it on another thread must not crash the zone.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public sealed class PlayfieldCollisionMemoryTests
    {
        const int PlayfieldId = 655;

        [TestMethod]
        public void UnloadingAPlayfieldGivesBackItsCollisionMemory()
        {
            var data = new GameDataStore(new StubLogger());
            (long bytes, long blocks) = Settle();
            for (int round = 0; round < 5; round++)
            {
                PlayfieldWorldSimulation world = Create(data);
                Assert.IsTrue(world.Surface!.GetLineIntersection(new Vec3(500f, 500f, 500f), new Vec3(500f, -500f, 500f),
                    out _, out _, false, null));
                Assert.IsTrue(SurfaceMemory.NativeBytes > bytes + 1_000_000, "the playfield holds collision memory while it is loaded");

                world.Dispose();
                world.Dispose();
                Assert.AreEqual(blocks, SurfaceMemory.NativeBlocks);
                Assert.AreEqual(bytes, SurfaceMemory.NativeBytes);
            }
        }

        [TestMethod]
        public void APlayfieldThatFailsToLoadKeepsNothing()
        {
            var data = new GameDataStore(new StubLogger());
            IGameData failing = DispatchProxy.Create<IGameData, FailingGameData>();
            ((FailingGameData)(object)failing).Inner = data;
            (long bytes, long blocks) = Settle();

            Exception? thrown = null;
            try
            {
                Create(failing, data);
            }
            catch (Exception exception)
            {
                thrown = exception;
            }

            Assert.IsNotNull(thrown, "the bake was meant to fail");
            Assert.AreEqual(blocks, SurfaceMemory.NativeBlocks);
            Assert.AreEqual(bytes, SurfaceMemory.NativeBytes);
        }

        [TestMethod]
        public void UnloadingUnderSightLinesAndBodiesIsSafe()
        {
            var data = new GameDataStore(new StubLogger());
            (long bytes, long blocks) = Settle();
            Exception? thrown = null;
            long queries = 0;

            for (int round = 0; round < 10; round++)
            {
                PlayfieldWorldSimulation world = Create(data);
                ISurface surface = world.Surface!;
                int stop = 0;
                using var ready = new CountdownEvent(4);
                List<Thread> threads = Enumerable.Range(0, 4).Select(t => new Thread(() =>
                {
                    var random = new Random((round * 10) + t);
                    var body = new CharVehicleSim { Surface = surface, FallingEnabled = true, Position = new Vec3(500f, 80f, 500f) };
                    try
                    {
                        ready.Signal();
                        while (Volatile.Read(ref stop) == 0)
                        {
                            var from = new Vec3(random.NextSingle() * 1500f, 100f, random.NextSingle() * 1500f);
                            surface.GetLineIntersection(from, from + new Vec3(40f, -120f, 40f), out _, out _, false, null);
                            surface.CalculateClosestPoint(from, out _, out _, null);
                            body.Run(0.03f);
                            Interlocked.Increment(ref queries);
                        }
                    }
                    catch (Exception exception)
                    {
                        thrown = exception;
                    }
                })).ToList();
                threads.ForEach(thread => thread.Start());
                ready.Wait();
                Thread.Sleep(round);

                world.Dispose();
                Thread.Sleep(5);
                Volatile.Write(ref stop, 1);
                threads.ForEach(thread => thread.Join());

                Assert.IsNull(thrown, thrown?.ToString());
                Assert.AreEqual(blocks, SurfaceMemory.NativeBlocks);
                Assert.AreEqual(bytes, SurfaceMemory.NativeBytes);
            }

            Assert.IsTrue(queries > 1000, "only " + queries + " queries ran");
        }

        /// <summary>A mission dungeon's navmesh is baked on the live zone, over a collision world of its own.</summary>
        [TestMethod]
        public void BakingANavMeshKeepsNoCollisionMemory()
        {
            // A floor and a deck over its middle: two islands, so the bake builds the collision to probe the drop.
            var collision = new PlayfieldCollisionSet(1, new[] { Floor(0f, 40f, 0f), Floor(17f, 6f, 5f) }, null);
            (long bytes, long blocks) = Settle();

            NavMeshBakeResult baked = NavMeshBaker.Bake(collision, new NavMeshBuildSettings
            {
                CellSize = 0.13f, CellHeight = 0.15f, AgentRadius = 0.25f, AgentHeight = 0.5f, AgentMaxClimb = 0.3f, AgentMaxSlope = 60f,
            });

            Assert.IsTrue(baked.DropLinks!.Links.Count > 0, "the deck's edges drop to the floor");
            Assert.AreEqual(blocks, SurfaceMemory.NativeBlocks);
            Assert.AreEqual(bytes, SurfaceMemory.NativeBytes);
        }

        /// <summary>A level square from (at, at), facing up.</summary>
        static CollisionTriangleMesh Floor(float at, float size, float y)
            => new(
                new System.Numerics.Vector3[] { new(at, y, at), new(at + size, y, at), new(at, y, at + size), new(at + size, y, at + size) },
                new[] { new CollisionTriangle(0, 2, 1), new CollisionTriangle(1, 2, 3) });

        [TestMethod]
        public async Task UnloadsCloseTogetherShareOneTrimAndLaterOnesGetTheirOwn()
        {
            int trims = 0;
            var trim = new NativeMemoryTrim(() => Interlocked.Increment(ref trims), TimeSpan.FromMilliseconds(200));
            for (int i = 0; i < 20; i++)
                trim.Request(new StubLogger());
            Assert.AreEqual(0, Volatile.Read(ref trims), "the unloading thread never trims");
            await Task.Delay(1000);
            Assert.AreEqual(1, Volatile.Read(ref trims));

            trim.Request(new StubLogger());
            await Task.Delay(1000);
            Assert.AreEqual(2, Volatile.Read(ref trims));
        }

        [TestMethod]
        public async Task ATrimThatIsNotThereIsTriedOnce()
        {
            int tries = 0;
            var trim = new NativeMemoryTrim(() =>
            {
                Interlocked.Increment(ref tries);
                throw new EntryPointNotFoundException("malloc_trim");
            }, TimeSpan.Zero);
            trim.Request(new StubLogger());
            await Task.Delay(500);
            trim.Request(new StubLogger());
            await Task.Delay(500);
            Assert.AreEqual(1, Volatile.Read(ref tries));
        }

        static PlayfieldWorldSimulation Create(IGameData data, GameDataStore? store = null)
        {
            store ??= (GameDataStore)data;
            DestinationsCatalog.Instance.ConfigureRoot(store.RootPath);
            return PlayfieldWorldSimulation.Create(PlayfieldId, store.GetPlayfieldGeometry(PlayfieldId),
                store.GetPlayfieldMetaData(PlayfieldId), DestinationsCatalog.Instance, data, new StubLogger());
        }

        /// <summary>The counters once every surface other tests dropped has been finalized.</summary>
        static (long Bytes, long Blocks) Settle()
        {
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            return (SurfaceMemory.NativeBytes, SurfaceMemory.NativeBlocks);
        }

        /// <summary>The real GameData until the exits are baked, after the collision was built.</summary>
        public class FailingGameData : DispatchProxy
        {
            public IGameData Inner { get; set; } = null!;

            protected override object? Invoke(MethodInfo? method, object?[]? args)
                => method!.Name == nameof(IGameData.GetConfiguredExitProxyDoorInstances)
                    ? throw new InvalidOperationException("bake failed")
                    : method.Invoke(Inner, args);
        }
    }
}
