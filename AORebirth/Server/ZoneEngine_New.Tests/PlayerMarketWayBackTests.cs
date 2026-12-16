namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using AODB.Common.RDBObjects;

using AORebirth.Core.GameData;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.PlayerShops;
using ZoneEngine_New.Core.WorldSimulation;

/// <summary>
/// The way into the player market and back out, on the real playfield data: walking into a statel routed to the market
/// (Borealis' mission entrance C0000320 in Lost Eden's test route) crosses into the market, and walking out of the
/// market's door lands the character in front of the statel they came in by, or in front of the Market Terminal they
/// travelled from. Without it a character would be stuck in the market or thrown to a door elsewhere on Borealis
/// (door C0000320 is another statel 240 m away).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class PlayerMarketWayBackTests
{
    const int Borealis = 800;
    const int Market = 4356;
    const uint Entrance = 0xC0000320u;
    const uint MarketDoor = 0xC0001104u;
    const int MarketTerminalItem = 257705;

    [TestCleanup]
    public void Cleanup() => PlayerMarkets.Reset();

    [TestMethod]
    public void WalkingIntoTheRoutedEntranceOpensTheMarketAndItsDoorLeadsBackOutInFrontOfIt()
    {
        PlayerMarkets.Reset();
        var route = new TeleportRoute
        {
            Playfield = Borealis, StatelType = (int)IdentityType.ACGEntrance, StatelInstance = Entrance,
            DestinationPlayfield = Market, DestinationType = (int)IdentityType.Door, DestinationInstance = MarketDoor
        };
        var data = new GameDataStore(new Logger(), new TeleportDestinationCatalog(new[] { route }));
        PlayfieldDynel? entrance = data.GetPlayfieldGeometry(Borealis).Dynels?.Dynels.SingleOrDefault(d =>
            d.IdentityType == (int)IdentityType.ACGEntrance && unchecked((uint)d.IdentityInstance) == Entrance);
        PlayfieldDynel? door = data.GetPlayfieldGeometry(Market).Dynels?.Dynels.SingleOrDefault(d =>
            d.IdentityType == (int)IdentityType.Door && unchecked((uint)d.IdentityInstance) == MarketDoor);
        if (entrance == null || door == null)
            Assert.Inconclusive("Borealis' or the market's Dynels.dat is not in this GameData.");

        Assert.IsTrue(PlayerMarkets.TryGetMarket(data, out PlayerMarkets.Market market));
        Assert.AreEqual(Market, market.PlayfieldId);
        Assert.AreEqual(unchecked((int)MarketDoor), market.EntranceDoor);
        Assert.AreEqual(60, market.Booths.Count, "the market's booths are its Dynels.dat shop terminals");
        Assert.IsTrue(PlayerMarkets.IsMarket(data, Market));
        Assert.IsFalse(PlayerMarkets.IsMarket(data, Borealis));

        DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
        using var outside = PlayfieldWorldSimulation.Create(Borealis, data.GetPlayfieldGeometry(Borealis),
            data.GetPlayfieldMetaData(Borealis), DestinationsCatalog.Instance, data, new Logger());
        var at = new AORebirth.Core.Vector.Vector3(entrance!.Position.X, entrance.Position.Y, entrance.Position.Z);
        Assert.IsTrue(outside.TryResolveZoneCrossing(entrance.Position.X, entrance.Position.Z, at, new HashSet<int>(), default, out ZoneCrossing entry),
            "walking into the routed entrance crosses");
        Assert.AreEqual(Market, entry.DestPlayfieldId);
        Assert.IsTrue(entry.Trigger.RecordsReturn, "the crossing records the way back");

        using var inside = PlayfieldWorldSimulation.Create(Market, data.GetPlayfieldGeometry(Market),
            data.GetPlayfieldMetaData(Market), DestinationsCatalog.Instance, data, new Logger());
        inside.RegisterExitProxyDoor(unchecked((int)MarketDoor));
        var atDoor = new AORebirth.Core.Vector.Vector3(door!.Position.X, door.Position.Y, door.Position.Z);
        var cameIn = new ProxyReturn { PlayfieldId = Borealis, DoorInstance = unchecked((int)Entrance) };
        Assert.IsTrue(inside.TryResolveZoneCrossing(door.Position.X, door.Position.Z, atDoor, new HashSet<int>(), cameIn, out ZoneCrossing exit),
            "walking out of the market's door crosses");
        Assert.AreEqual(Borealis, exit.DestPlayfieldId);
        double fromEntrance = Distance(exit.Landing, entrance.Position.X, entrance.Position.Z);
        Assert.IsTrue(fromEntrance is > 1 and < 10, "lands in front of the entrance, not inside it nor at the door 240 m off: " + fromEntrance);

        // A travel from a Market Terminal records the terminal as the way back.
        PlayerMarkets.ConfigureTerminals(new[] { MarketTerminalItem });
        PlayfieldDynel terminal = data.GetPlayfieldGeometry(Borealis).Dynels!.Dynels.First(d => d.TemplateId == MarketTerminalItem);
        var travelled = new ProxyReturn { PlayfieldId = Borealis, DoorInstance = terminal.IdentityInstance };
        Assert.IsTrue(inside.TryResolveZoneCrossing(door.Position.X, door.Position.Z, atDoor, new HashSet<int>(), travelled, out ZoneCrossing back));
        Assert.AreEqual(Borealis, back.DestPlayfieldId);
        double fromTerminal = Distance(back.Landing, terminal.Position.X, terminal.Position.Z);
        Assert.IsTrue(fromTerminal is > 1 and < 10, "lands in front of the terminal: " + fromTerminal);
    }

    /// <summary>
    /// Lost Eden's market entrance is 655's Phasefront Display (door C022028F): walking into it opens the market, and
    /// walking out of the market's door lands the character in front of the display.
    /// </summary>
    [TestMethod]
    public void WalkingIntoThePhasefrontDisplayOpensTheMarketAndItsDoorLeadsBackOutInFrontOfIt()
    {
        const int Pf655 = 655;
        const uint PhasefrontDisplay = 0xC022028Fu;
        PlayerMarkets.Reset();
        var route = new TeleportRoute
        {
            Playfield = Pf655, StatelType = (int)IdentityType.Door, StatelInstance = PhasefrontDisplay,
            DestinationPlayfield = Market, DestinationType = (int)IdentityType.Door, DestinationInstance = MarketDoor
        };
        var data = new GameDataStore(new Logger(), new TeleportDestinationCatalog(new[] { route }));
        PlayfieldDynel? display = data.GetPlayfieldGeometry(Pf655).Dynels?.Dynels.SingleOrDefault(d =>
            d.IdentityType == (int)IdentityType.Door && unchecked((uint)d.IdentityInstance) == PhasefrontDisplay);
        PlayfieldDynel? door = data.GetPlayfieldGeometry(Market).Dynels?.Dynels.SingleOrDefault(d =>
            d.IdentityType == (int)IdentityType.Door && unchecked((uint)d.IdentityInstance) == MarketDoor);
        if (display == null || door == null)
            Assert.Inconclusive("655's or the market's Dynels.dat is not in this GameData.");

        Assert.IsTrue(PlayerMarkets.TryGetMarket(data, out PlayerMarkets.Market market));
        Assert.AreEqual(Market, market.PlayfieldId);
        Assert.AreEqual(unchecked((int)MarketDoor), market.EntranceDoor);

        DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
        using var outside = PlayfieldWorldSimulation.Create(Pf655, data.GetPlayfieldGeometry(Pf655),
            data.GetPlayfieldMetaData(Pf655), DestinationsCatalog.Instance, data, new Logger());
        var at = new AORebirth.Core.Vector.Vector3(display!.Position.X, display.Position.Y, display.Position.Z);
        Assert.IsTrue(outside.TryResolveZoneCrossing(display.Position.X, display.Position.Z, at, new HashSet<int>(), default, out ZoneCrossing entry),
            "walking into the Phasefront Display crosses");
        Assert.AreEqual(Market, entry.DestPlayfieldId);
        Assert.IsTrue(entry.Trigger.RecordsReturn, "the crossing records the way back");

        using var inside = PlayfieldWorldSimulation.Create(Market, data.GetPlayfieldGeometry(Market),
            data.GetPlayfieldMetaData(Market), DestinationsCatalog.Instance, data, new Logger());
        inside.RegisterExitProxyDoor(unchecked((int)MarketDoor));
        var atDoor = new AORebirth.Core.Vector.Vector3(door!.Position.X, door.Position.Y, door.Position.Z);
        var cameIn = new ProxyReturn { PlayfieldId = Pf655, DoorInstance = unchecked((int)PhasefrontDisplay) };
        Assert.IsTrue(inside.TryResolveZoneCrossing(door.Position.X, door.Position.Z, atDoor, new HashSet<int>(), cameIn, out ZoneCrossing exit),
            "walking out of the market's door crosses");
        Assert.AreEqual(Pf655, exit.DestPlayfieldId);
        double fromDisplay = Distance(exit.Landing, display.Position.X, display.Position.Z);
        Assert.IsTrue(fromDisplay is > 1 and < 10, "lands in front of the display: " + fromDisplay);
    }

    /// <summary>
    /// A Market Terminal inside the market (Lost Eden placed one in 4356): a travel from it to another copy keeps the way
    /// back the character came into the market by, so walking out of the copy's door still lets them out in front of the
    /// entrance. Recording the copy and its terminal instead (the live defect) left the door with nowhere to send them.
    /// </summary>
    [TestMethod]
    public void ATravelFromATerminalInsideTheMarketKeepsTheWayOutToTheEntranceTheCharacterCameInBy()
    {
        PlayerMarkets.Reset();
        var route = new TeleportRoute
        {
            Playfield = Borealis, StatelType = (int)IdentityType.ACGEntrance, StatelInstance = Entrance,
            DestinationPlayfield = Market, DestinationType = (int)IdentityType.Door, DestinationInstance = MarketDoor
        };
        var data = new GameDataStore(new Logger(), new TeleportDestinationCatalog(new[] { route }));
        PlayfieldDynel? entrance = data.GetPlayfieldGeometry(Borealis).Dynels?.Dynels.SingleOrDefault(d =>
            d.IdentityType == (int)IdentityType.ACGEntrance && unchecked((uint)d.IdentityInstance) == Entrance);
        PlayfieldDynel? door = data.GetPlayfieldGeometry(Market).Dynels?.Dynels.SingleOrDefault(d =>
            d.IdentityType == (int)IdentityType.Door && unchecked((uint)d.IdentityInstance) == MarketDoor);
        if (entrance == null || door == null)
            Assert.Inconclusive("Borealis' or the market's Dynels.dat is not in this GameData.");

        Assert.IsTrue(PlayerMarkets.TryCreateCopy(1, out int copyA));
        Assert.IsTrue(PlayerMarkets.TryCreateCopy(2, out int copyB));
        int insideTerminal = unchecked((int)0xC0011104);
        int cameInBy = unchecked((int)Entrance);

        // Outside the market a travel records the terminal; inside it the way in stays.
        Assert.AreEqual((Borealis, insideTerminal), PlayerMarkets.TravelWayBack(Borealis, insideTerminal, 0, 0));
        (int Playfield, int Instance) kept = PlayerMarkets.TravelWayBack(copyA, insideTerminal, Borealis, cameInBy);
        Assert.AreEqual((Borealis, cameInBy), kept, "a travel between copies keeps the way the character came into the market by");

        DestinationsCatalog.Instance.ConfigureRoot(data.RootPath);
        using var inside = PlayfieldWorldSimulation.Create(Market, data.GetPlayfieldGeometry(Market),
            data.GetPlayfieldMetaData(Market), DestinationsCatalog.Instance, data, new Logger());
        inside.RegisterExitProxyDoor(unchecked((int)MarketDoor));
        var atDoor = new AORebirth.Core.Vector.Vector3(door!.Position.X, door.Position.Y, door.Position.Z);

        // The defect: copy A and its terminal as the way back give copy B's door nowhere to send the character.
        var stranded = new ProxyReturn { PlayfieldId = copyA, DoorInstance = insideTerminal };
        Assert.IsFalse(inside.TryResolveZoneCrossing(door.Position.X, door.Position.Z, atDoor, new HashSet<int>(), stranded, out _),
            "a market copy is no way back");

        var wayBack = new ProxyReturn { PlayfieldId = kept.Playfield, DoorInstance = kept.Instance };
        Assert.IsTrue(inside.TryResolveZoneCrossing(door.Position.X, door.Position.Z, atDoor, new HashSet<int>(), wayBack, out ZoneCrossing exit),
            "walking out of copy " + copyB + "'s door crosses");
        Assert.AreEqual(Borealis, exit.DestPlayfieldId);
        double fromEntrance = Distance(exit.Landing, entrance!.Position.X, entrance.Position.Z);
        Assert.IsTrue(fromEntrance is > 1 and < 10, "lands in front of the entrance the character came in by: " + fromEntrance);
    }

    /// <summary>
    /// A Market Terminal placed on a live server goes into the GameData override folder's Dynels.dat. The live defect: the
    /// playfield files were read from the shipped folder only, so no reload ever brought the terminal into a market copy
    /// and every use of it was refused as "dynel not in registry". After the Playfields reload (and the same cache drop a
    /// <c>.playfield reload</c> does) the next build of the market reads the override's statics.
    /// </summary>
    [TestMethod]
    public void AMarketTerminalPlacedThroughTheOverrideFolderIsBuiltAfterThePlayfieldsReload()
    {
        PlayerMarkets.Reset();
        PlayerMarkets.ConfigureTerminals(new[] { MarketTerminalItem });
        var data = new GameDataStore(new Logger());
        string shippedMarket = Path.Combine(data.RootPath, GameDataPaths.PlayfieldDynelsRelativePath(Market));
        string shippedBorealis = Path.Combine(data.RootPath, GameDataPaths.PlayfieldDynelsRelativePath(Borealis));
        if (!File.Exists(shippedMarket) || !File.Exists(shippedBorealis))
            Assert.Inconclusive("Borealis' or the market's Dynels.dat is not in this GameData.");

        bool HasTerminal() => data.GetPlayfieldGeometry(Market).Dynels?.Dynels.Any(d => PlayerMarkets.IsMarketTerminalTemplate(d.TemplateId)) == true;
        Assert.IsFalse(HasTerminal(), "the shipped market has no Market Terminal");

        string? saved = Environment.GetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName);
        string overrides = Path.Combine(Path.GetTempPath(), "aorebirth-market-override-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Borealis' statics, which hold a Market Terminal, stand in for the market's statics with one placed.
            string placed = Path.Combine(overrides, GameDataPaths.PlayfieldDynelsRelativePath(Market));
            Directory.CreateDirectory(Path.GetDirectoryName(placed)!);
            File.Copy(shippedBorealis, placed);
            Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, overrides);

            Assert.IsFalse(HasTerminal(), "a running market keeps what it was built from");
            data.ReleaseIdlePlayfieldCaches(new HashSet<int>());
            Assert.IsTrue(HasTerminal(), "the next build of the market reads the override folder's Dynels.dat");
            PlayfieldDynel terminal = data.GetPlayfieldGeometry(Market).Dynels!.Dynels.First(d => PlayerMarkets.IsMarketTerminalTemplate(d.TemplateId));
            Assert.AreSame(terminal, data.FindPlacedDynel(Market, terminal.IdentityType, terminal.IdentityInstance));

            File.Delete(placed);
            data.ReleasePlayfieldCache(Market);
            Assert.IsFalse(HasTerminal(), "taking the override away falls back to the shipped file");
        }
        finally
        {
            Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, saved);
            if (Directory.Exists(overrides))
                Directory.Delete(overrides, true);
        }
    }

    static double Distance(AORebirth.Core.Vector.Vector3 landing, float x, float z)
        => Math.Sqrt((landing.x - x) * (landing.x - x) + (landing.z - z) * (landing.z - z));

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
