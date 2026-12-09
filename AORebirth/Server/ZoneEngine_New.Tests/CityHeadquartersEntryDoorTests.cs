namespace ZoneEngine_New.Tests
{
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;

    using AORebirth.Core.GameData;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Cities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.WorldSimulation;

    /// <summary>
    /// Bug #964: entering a Small Omni HQ put the player in the bar (the Lounge) instead of at the entrance. An HQ inside
    /// has several doors and nothing marks the entrance in its Dynels.dat, so the first door in the file won, and for the
    /// Neutral and Omni Small HQs and every Large HQ that is the Lounge's. The inside's rooms do say it: the Lobby's door
    /// connection with zone link -1 opens onto nothing, the door the client registers as the entrance (DungeonExitDoors).
    /// </summary>
    [TestClass]
    public sealed class CityHeadquartersEntryDoorTests
    {
        [TestMethod]
        public void EnteringAnyHeadquartersLandsAtItsEntranceNotInTheBar()
        {
            var data = new GameDataStore(new QuietLogger());
            var catalog = new CityCatalog(data.RootPath);
            List<int> insides = catalog.AllTemplates
                .Where(t => t.Type == HouseType.Headquarters && t.InsideTemplate > 0)
                .Select(t => t.InsideTemplate).Distinct().OrderBy(id => id).ToList();
            if (insides.Count == 0
                || insides.Any(id => !File.Exists(Path.Combine(data.RootPath, GameDataPaths.PlayfieldRoomsRelativePath(id)))))
                Assert.Inconclusive("HQ insides or their rooms are not in GameData " + data.RootPath);

            var wrong = new List<string>();
            foreach (int inside in insides)
            {
                PlayfieldGeometryData geometry = data.GetPlayfieldGeometry(inside);
                PlayfieldRoomsData? rooms = JsonSerializer.Deserialize<PlayfieldRoomsData>(
                    File.ReadAllText(Path.Combine(data.RootPath, GameDataPaths.PlayfieldRoomsRelativePath(inside))),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                int[]? entrances = DungeonExitDoors.Find(rooms, geometry.Dynels, data.GetPlayfieldMetaData(inside)?.TileSize ?? 0f);
                Assert.IsNotNull(entrances, "Inside " + inside + "'s rooms name no entrance door.");

                AODB.Common.RDBObjects.PlayfieldDynel? entry = CityService.InsideEntryDoor(catalog.Rules, inside, geometry);
                Assert.IsNotNull(entry, "Inside " + inside + " has no door to land at.");
                if (!entrances.Contains(entry.IdentityInstance))
                    wrong.Add(string.Format("inside {0} lands at door {1:X8} ({2}), entrance is {3}", inside,
                        (uint)entry.IdentityInstance, entry.Position, string.Join("/", entrances.Select(e => ((uint)e).ToString("X8")))));
                else
                    Assert.IsTrue(PortalDoorLandingResolver.TryResolveDoorLanding(geometry, entry.IdentityInstance,
                        PortalDoorLandingResolver.ProxyEntryDoorClearance, out _, out _),
                        "Inside " + inside + "'s entrance door gives no landing.");
            }

            Assert.AreEqual(0, wrong.Count, string.Join("; ", wrong));
        }

        sealed class QuietLogger : ZoneEngine_New.Core.Logging.IZoneLogger
        {
            public void Debug(string message) { }
            public void Info(string message) { }
            public void Warn(string message) { }
            public void Error(string message) { }
            public void Error(System.Exception exception, string message) { }
            public ZoneEngine_New.Core.Logging.IZoneLogger CreateForPlayfield(int playfieldId) => this;
        }
    }
}
