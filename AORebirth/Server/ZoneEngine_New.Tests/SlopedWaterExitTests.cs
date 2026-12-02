namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.IO;

    using AORebirth.Core.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.WorldSimulation;

    /// <summary>
    /// Zoning water (Water.dat 0x10 planes listed in WaterExits.json) is often a sloped sheet: one of the Shadowlands
    /// seas runs from about 9.5 at its low corner to 26 at its high one. A player standing on dry ground above the
    /// sheet's local surface was zoned out because the whole sheet was tested against its highest corner.
    /// </summary>
    [TestClass]
    public sealed class SlopedWaterExitTests
    {
        const int PlayfieldId = 4321;
        const int Destination = 605;

        string _root = null!;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "SlopedWaterExitTests_" + Guid.NewGuid().ToString("N"));
            string playfieldDir = Path.Combine(_root, GameDataPaths.PlayfieldRelativeDirectory(PlayfieldId));
            Directory.CreateDirectory(playfieldDir);

            // A sloped zoning sea (low corner 9.5, high corner 26) and a flat non-zoning pond.
            var sea = new PlayfieldWaterEntry(
                -1,
                0x10,
                new float[]
                {
                    2817f, 20.8f, 952f,
                    1777f, 11.3f, 630.6f,
                    1577f, 9.5f, 1f,
                    2790f, 20.5f, 1f,
                    3402f, 26.15f, 952.6f
                },
                new short[] { 3, 4, 0, 3, 0, 1, 2, 3, 1 });
            var pond = new PlayfieldWaterEntry(
                -1,
                0,
                new float[] { 1830f, 14.3f, 88f, 1875f, 14.3f, 88f, 1875f, 14.3f, 123f, 1830f, 14.3f, 123f },
                new short[] { 0, 1, 2, 0, 2, 3 });
            File.WriteAllBytes(
                Path.Combine(_root, GameDataPaths.PlayfieldWaterRelativePath(PlayfieldId)),
                PlayfieldWaterDat.Build(PlayfieldId, new List<PlayfieldWaterEntry> { sea, pond }));
            File.WriteAllText(
                Path.Combine(_root, WaterExitCatalog.FileName),
                "{ \"4321\": { \"DestinationPlayfield\": 605, \"X\": 945.5, \"Y\": 27.3, \"Z\": 2313.9 } }");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        PlayfieldWorldSimulation CreateWorld()
        {
            var data = new GameDataStore(new StubLogger(), null, _root);
            return PlayfieldWorldSimulation.Create(
                PlayfieldId,
                new PlayfieldGeometryData(),
                null,
                DestinationsCatalog.Instance,
                data,
                new StubLogger());
        }

        static bool Crosses(PlayfieldWorldSimulation world, float x, float y, float z, out ZoneCrossing crossing)
            => world.TryResolveZoneCrossing(
                x,
                z,
                new AORebirth.Core.Vector.Vector3(x, y, z),
                new HashSet<int>(),
                new ProxyReturn(),
                out crossing);

        [TestMethod]
        public void Dry_ground_above_the_low_end_of_a_sloped_sea_does_not_zone()
        {
            using PlayfieldWorldSimulation world = CreateWorld();
            Assert.AreEqual(1, world.WaterExitTriggerCount);

            // Surface here is about 12.3; the sheet's highest corner is 26.15. Feet at 20 are on dry ground.
            Assert.IsFalse(Crosses(world, 1884.3f, 20f, 180.2f, out _));
        }

        [TestMethod]
        public void Under_the_local_surface_of_a_sloped_sea_zones_to_the_configured_destination()
        {
            using PlayfieldWorldSimulation world = CreateWorld();

            Assert.IsTrue(Crosses(world, 1884.3f, 11.5f, 180.2f, out ZoneCrossing crossing));
            Assert.AreEqual(Destination, crossing.DestPlayfieldId);
        }

        [TestMethod]
        public void High_end_of_the_sea_still_zones_just_under_its_surface()
        {
            using PlayfieldWorldSimulation world = CreateWorld();

            // Surface here is about 25.2.
            Assert.IsTrue(Crosses(world, 3300f, 24.5f, 930f, out ZoneCrossing crossing));
            Assert.AreEqual(Destination, crossing.DestPlayfieldId);
            Assert.IsFalse(Crosses(world, 3300f, 25.8f, 930f, out _));
        }

        [TestMethod]
        public void Swimming_in_a_pond_above_the_sea_sheet_does_not_zone()
        {
            using PlayfieldWorldSimulation world = CreateWorld();

            // The pond (14.3, unflagged) lies over the sea sheet, whose surface here is about 12.0.
            Assert.IsFalse(Crosses(world, 1850f, 13f, 100f, out _));
            Assert.IsTrue(Crosses(world, 1850f, 11.5f, 100f, out _));
        }
    }
}
