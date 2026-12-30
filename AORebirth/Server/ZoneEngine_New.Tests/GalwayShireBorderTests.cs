namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;

using AODB.Common.RDBObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug 1274: 10 of the 17 border segments from Galway Shire (687) into Galway County (685) name landing lines 685 does
/// not have, so a player ran off the map there and nothing happened. Runs on the shipped playfields.
/// </summary>
[TestClass]
public sealed class GalwayShireBorderTests
{
    const int Shire = 687;
    const int County = 685;

    [TestMethod]
    public void EveryBorderSegmentIntoGalwayCountyZonesAndLandsAtTheSameSpot()
    {
        var data = new GameDataStore(new StubLogger());
        DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
        List<(PlayfieldWall A, PlayfieldWall B)> borders = Borders(data, Shire, County);
        if (borders.Count == 0)
            Assert.Inconclusive("The runtime GameData has no Galway Shire border.");
        using PlayfieldWorldSimulation shire = Open(data, Shire);
        using PlayfieldWorldSimulation county = Open(data, County);

        var problems = new List<string>();
        foreach ((PlayfieldWall a, PlayfieldWall b) in borders)
        {
            string name = "line " + b.DestinationIndex;
            double x = (a.X + b.X) / 2, z = (a.Z + b.Z) / 2, length = Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Z - a.Z, 2));
            double outX = (b.Z - a.Z) / length, outZ = -(b.X - a.X) / length;
            bool crossed = false;
            ZoneCrossing crossing = default;
            // The way out is on one side of the segment; a run from the other side comes in.
            foreach (int side in new[] { 1, -1 })
            {
                var to = new Vector3(x + (outX * side), (a.Y + b.Y) / 2, z + (outZ * side));
                if (shire.TryResolveZoneCrossing((float)(x - (outX * side)), (float)(z - (outZ * side)), to, new HashSet<int>(), default, out crossing))
                {
                    crossed = true;
                    break;
                }
            }

            if (!crossed || crossing.DestPlayfieldId != County)
            {
                problems.Add(name + " does not zone");
                continue;
            }

            // The two maps meet here: the landing is just across, not somewhere else along the border.
            double off = Math.Sqrt(Math.Pow(crossing.Landing.x - x, 2) + Math.Pow(crossing.Landing.z - z, 2));
            if (off > 80)
                problems.Add($"{name} lands {off:0} m away at {crossing.Landing}");
            if (county.TryResolveZoneCrossing((float)crossing.Landing.x, (float)crossing.Landing.z, crossing.Landing, new HashSet<int>(), default, out _))
                problems.Add(name + " lands on the border back");
        }

        Assert.AreEqual(0, problems.Count, string.Join(Environment.NewLine, problems));
    }

    /// <summary>The segment found for a border is the one retail's line runs along, wherever that line exists.</summary>
    [TestMethod]
    public void TheBorderBackIsTheLineOfEveryBorderThatHasOne()
    {
        var data = new GameDataStore(new StubLogger());
        DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
        int compared = 0;
        foreach ((int from, int to) in new[] { (Shire, County), (716, 717), (717, 716), (716, 630) })
            foreach ((PlayfieldWall a, PlayfieldWall b) in Borders(data, from, to))
            {
                if (!DestinationsCatalog.Instance.TryGetDestination(to, b.DestinationIndex, out PlayfieldDestination? line))
                    continue;
                PlayfieldDestination? found = WallZoneLandingResolver.FindBorderBack(DestinationsCatalog.Instance, from, a, b, data.GetPlayfieldGeometry(to).Walls);
                Assert.IsNotNull(found, from + " to " + to + " line " + b.DestinationIndex);
                Assert.AreEqual(line!.StartX, found.StartX, 1f);
                Assert.AreEqual(line.StartZ, found.StartZ, 1f);
                Assert.AreEqual(line.EndX, found.EndX, 1f);
                Assert.AreEqual(line.EndZ, found.EndZ, 1f);
                compared++;
            }
        if (compared == 0)
            Assert.Inconclusive("The runtime GameData has none of these borders.");
    }

    static PlayfieldWorldSimulation Open(GameDataStore data, int playfield)
        => PlayfieldWorldSimulation.Create(playfield, data.GetPlayfieldGeometry(playfield), data.GetPlayfieldMetaData(playfield),
            DestinationsCatalog.Instance, data, new StubLogger());

    static List<(PlayfieldWall A, PlayfieldWall B)> Borders(GameDataStore data, int from, int to)
        => (data.GetPlayfieldGeometry(from).Walls?.WallGroups ?? []).SelectMany(group => group.Walls
                .Select((wall, i) => (A: wall, B: group.Walls[(i + 1) % group.Walls.Count])))
            .Where(border => border.B.DestinationPlayfield == to).ToList();
}
