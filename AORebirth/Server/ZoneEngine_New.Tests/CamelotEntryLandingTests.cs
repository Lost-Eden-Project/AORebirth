namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using AODB.Common.RDBObjects;

    using AORebirth.Core.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.WorldSimulation;

    using IdentityType = LostEden.Protocol.GameData.IdentityType;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Camelot (120) is entered from Avalon (505) by walking onto terminal C02501F9, whose OnTargetInVicinity
    /// LineTeleport names Camelot destination line 2. That line lies across the entrance stairs, and the line landing
    /// is its midpoint pushed 4 m to its left at the line's own height: 4 m further up the stairs but 1.8 m under them
    /// (217.8, 24.3, 193.0 with the steps at 26.1), so every arrival dropped into the closed gap under the staircase
    /// (Lost Eden 2026-12-02, found at 217.2, 22.4, 196.8). Nothing leads into Camelot through door C01F0078, so its
    /// DoorLandings.json spot never applied. A TeleportRoutes.json landing route on the terminal puts arrivals on the
    /// stairs instead.
    /// </summary>
    [TestClass]
    public sealed class CamelotEntryLandingTests
    {
        const int Avalon = 505;
        const int Camelot = 120;
        const int AvalonCamelotTerminal = unchecked((int)0xC02501F9);
        const byte CamelotEntryLine = 2;

        /// <summary>How far above the stairs an arrival may stand and still just drop onto them.</summary>
        const float MaxDrop = 2.0f;

        [TestMethod]
        public void The_terminals_own_line_landing_is_under_the_camelot_stairs()
        {
            GameDataStore data = Data();
            Assert.IsTrue(PortalDoorLandingResolver.TryResolveLineLanding(
                DestinationsCatalog.Instance, Camelot, CamelotEntryLine, out Vector3 lineLanding));
            using PlayfieldWorldSimulation camelot = World(data, Camelot);

            // The stairs are above the line landing: dropping from overhead meets them before it.
            var overhead = new Vector3(lineLanding.x, lineLanding.y + 10, lineLanding.z);
            Assert.IsTrue(camelot.TryRaycastDown(overhead, 20f, out Vector3 stairs));
            Assert.IsTrue(stairs.y > lineLanding.y + 1, $"Stairs at {stairs.y:F2}, line landing at {lineLanding.y:F2}.");
        }

        [TestMethod]
        public void Walking_onto_avalons_camelot_terminal_lands_on_the_stairs_not_under_them()
        {
            GameDataStore data = Data();
            PlayfieldDynel terminal = data.GetPlayfieldGeometry(Avalon).Dynels!.Dynels.First(d =>
                d.IdentityType == (int)IdentityType.Terminal && d.IdentityInstance == AvalonCamelotTerminal);

            using PlayfieldWorldSimulation avalon = World(data, Avalon);
            Assert.IsTrue(avalon.TryResolveZoneCrossing(
                terminal.Position.X - 6f,
                terminal.Position.Z,
                new Vector3(terminal.Position.X, terminal.Position.Y, terminal.Position.Z),
                new HashSet<int>(),
                default,
                out ZoneCrossing crossing),
                "Walking onto the terminal crossed nothing.");
            Assert.AreEqual(Camelot, crossing.DestPlayfieldId, "The terminal did not send the character to Camelot.");
            Vector3 landing = crossing.Landing;

            using PlayfieldWorldSimulation camelot = World(data, Camelot);

            // The first surface under the landing is the stairs, a short drop away.
            Assert.IsTrue(camelot.TryRaycastDown(landing, 10f, out Vector3 stairs), "Nothing under the Camelot landing.");
            double drop = landing.y - stairs.y;
            Assert.IsTrue(drop > 0 && drop <= MaxDrop, $"Landing is {drop:F2} m over the stairs.");

            // Nothing above it: dropping from well overhead meets the same stairs first, so the landing is not under them.
            var overhead = new Vector3(landing.x, landing.y + 20, landing.z);
            Assert.IsTrue(camelot.TryRaycastDown(overhead, 30f, out Vector3 firstFromAbove));
            Assert.AreEqual(stairs.y, firstFromAbove.y, 0.01, "Something stands over the Camelot landing.");

            // Standing where they land does not walk them into Camelot's exit pad and back out to Avalon.
            Assert.IsFalse(
                camelot.TryResolveZoneCrossing((float)landing.x, (float)landing.z, landing, new HashSet<int>(), default, out _),
                "The Camelot landing stands in a zone trigger.");
            Assert.IsFalse(
                camelot.TryResolveZoneCrossing((float)landing.x, (float)landing.z, stairs, new HashSet<int>(), default, out _),
                "The stairs under the Camelot landing stand in a zone trigger.");
        }

        static GameDataStore Data()
        {
            var logger = new Logger();
            string root = GameDataPaths.ResolveRuntimeRoot();
            var data = new GameDataStore(logger, TeleportDestinationCatalog.Load(root, logger));
            DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
            if (data.GetPlayfieldGeometry(Camelot).Dynels?.Dynels == null
                || data.GetPlayfieldGeometry(Avalon).Dynels?.Dynels == null)
                Assert.Inconclusive("GameData has no Camelot or Avalon Dynels.dat.");
            return data;
        }

        static PlayfieldWorldSimulation World(GameDataStore data, int playfieldId)
            => PlayfieldWorldSimulation.Create(
                playfieldId,
                data.GetPlayfieldGeometry(playfieldId),
                data.GetPlayfieldMetaData(playfieldId),
                DestinationsCatalog.Instance,
                data,
                new Logger());

        sealed class Logger : IZoneLogger
        {
            public void Debug(string message) { }

            public void Info(string message) { }

            public void Warn(string message) { }

            public void Error(string message) { }

            public void Error(Exception exception, string message) { }

            public IZoneLogger CreateForPlayfield(int playfieldId) => this;
        }
    }
}
