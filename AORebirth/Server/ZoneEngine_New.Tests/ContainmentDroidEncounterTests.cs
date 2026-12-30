namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;

    using AORebirth.Core.GameData;
    using AORebirth.World.Pathfinding;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.NpcScripts;

    using NVector3 = System.Numerics.Vector3;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Bug #659, Foreman's (1941): given an SD Power Core, the Containment Unit System Droid put the first Transgenic
    /// Experiment into the glass cylinder in the middle of the room. The runtime script runs on the runtime navmesh.
    /// </summary>
    [TestClass]
    public sealed class ContainmentDroidEncounterTests
    {
        const int PlayfieldId = 1941;
        const int LifetimeMs = 900_000;

        static readonly Vector3 Droid = new(413.1, 22.5, 348.87);

        /// <summary>The Containment Units of Spawns.json: four with an experiment each, the last with the scorpiods.</summary>
        static readonly (double X, double Z)[] Units = [(388.52, 326.55), (388.55, 352.9), (436.84, 353.79), (437.36, 326.05), (413.1, 367.38)];

        static readonly (double X, double Z) Cylinder = (413.0, 340.9);

        [TestMethod]
        public void EachAddStandsAtItsOwnUnitWhereTheDroidCouldWalk()
        {
            using var room = new Room();
            room.GiveCore();
            var spots = new List<Vector3>();
            for (int i = 0; i < 4; i++)
            {
                NpcCharacter experiment = room.Living("TREX").Single();
                spots.Add(experiment.Position);
                room.Kill(experiment);
            }

            NpcCharacter[] scorpiods = room.Living("RSKB");
            Assert.AreEqual(2, scorpiods.Length, "the last unit holds two");
            spots.AddRange(scorpiods.Select(scorpiod => scorpiod.Position));

            for (int i = 0; i < spots.Count; i++)
            {
                Vector3 spot = spots[i];
                (double X, double Z) unit = Units[Math.Min(i, 4)];
                string where = "add " + i + " at " + spot.x + ", " + spot.y + ", " + spot.z;
                Assert.IsTrue(Distance(spot, unit) < 7, where + " is not at its unit");
                Assert.IsTrue(Distance(spot, Cylinder) > 10, where + " is in the middle of the room");
                Assert.IsTrue(room.CanWalkTo(spot), where + " cannot be reached");
            }

            room.GiveCore();
            Assert.AreEqual(0, room.Living("TREX").Length, "a core given while the scorpiods live starts nothing");
            foreach (NpcCharacter scorpiod in scorpiods)
                room.Kill(scorpiod);
            room.GiveCore();
            Assert.AreEqual(1, room.Living("TREX").Length, "with both dead the next core starts again");
        }

        /// <summary>An experiment nobody killed despawned and left the droid taking cores for nothing until it respawned.</summary>
        [TestMethod]
        public void AnAbandonedEncounterFreesTheDroidOnlyAfterItsAddsAreGone()
        {
            using var room = new Room();
            room.GiveCore();
            NpcCharacter abandoned = room.Living("TREX").Single();
            Assert.IsTrue(abandoned.DespawnAtMs <= room.Now + LifetimeMs);

            room.Wait(LifetimeMs);
            room.GiveCore();
            Assert.AreEqual(1, room.Living("TREX").Length, "no second encounter while an add may still live");

            room.Wait(60_000);
            room.GiveCore();
            Assert.AreEqual(2, room.Living("TREX").Length, "later the droid takes a core again");
        }

        static double Distance(Vector3 at, (double X, double Z) other) => Math.Sqrt(Math.Pow(at.x - other.X, 2) + Math.Pow(at.z - other.Z, 2));

        sealed class Room : IDisposable
        {
            readonly RealDataZone _zone;
            readonly NavMeshPathfinder _paths;
            readonly NpcCharacter _droid;
            readonly NpcScriptRunner _runner;
            long _now = Environment.TickCount64;

            internal long Now => _now;

            internal Room()
            {
                string root = GameDataPaths.ResolveRuntimeRoot();
                string file = GameDataPaths.ResolveFile(root, "NpcScripts/Biomare_ContainmentDroid.json");
                if (!File.Exists(file) || !NavMeshPathfinder.TryLoad(root, PlayfieldId, out NavMeshPathfinder? paths) || paths == null)
                {
                    Assert.Inconclusive("The runtime GameData has no Foreman's script or navmesh.");
                    throw new InvalidOperationException();
                }

                _paths = paths;
                _zone = new RealDataZone(PlayfieldId, paths);
                _droid = _zone.Npc("CNUN", 80, Droid);
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file));
                var problems = new List<string>();
                NpcScriptProgram? program = new NpcScriptCompiler(_zone.Data).CompileProgram(Path.GetFileName(file), document.RootElement, problems);
                Assert.IsNotNull(program, string.Join("; ", problems));
                Assert.AreEqual(0, problems.Count, string.Join("; ", problems));
                _runner = new NpcScriptRunner(program, ScriptArgs.Empty, _droid);
            }

            internal NpcCharacter[] Living(string hash) => [.. _zone.Npcs.Where(npc => npc.SpawnHash == hash && !npc.IsDead)];

            internal bool CanWalkTo(Vector3 spot)
                => _paths.TryCanReach(new NVector3(_droid.Position.xf, _droid.Position.yf, _droid.Position.zf), new NVector3(spot.xf, spot.yf, spot.zf));

            /// <summary>The droid's dialog takes the core and raises event 1; the script waits 2 s before the first spawn.</summary>
            internal void GiveCore()
            {
                _now = Math.Max(_now, Environment.TickCount64);
                _runner.Raise(NpcScriptTrigger.Dialog, 1);
                Wait(5000);
            }

            internal void Kill(NpcCharacter add)
            {
                add.OnDeath();
                Wait(5000);
            }

            internal void Wait(int milliseconds)
            {
                for (int passed = 0; passed < milliseconds; passed += 100)
                    _runner.Tick(_now += 100);
            }

            public void Dispose()
            {
                _zone.Dispose();
                _paths.Dispose();
            }
        }
    }
}
