#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using AORebirth.Core.GameData;

using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Commands;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.PlayerShops;
using ZoneEngine_New.Core.WorldSimulation;

namespace ZoneEngine_New.Tests;

/// <summary>
/// A new playfield goes live through the GameData override folder: its Playfields\{id} folder is only there (the
/// DevelopmentModule's Playfields pull mirrors a playfield the shipped GameData lacks), and the zone must find it, read
/// its metadata and geometry, and let a GM teleport into it, without a restart. Uses playfield 10001 (Player Market,
/// tiers) from the private GameData (AO_REBIRTH_GAMEDATA_PATH); inconclusive where that is not set up.
/// </summary>
[TestClass]
public sealed class OverridePlayfieldTests
{
    const int NewPlayfield = 10001;
    const int MarketDoor = unchecked((int)0xC0002711);

    string _temp = null!;
    string _root = null!;
    string _overrides = null!;
    string? _previousOverride;

    [TestInitialize]
    public void SetUp()
    {
        _temp = Path.Combine(Path.GetTempPath(), "override-playfield-" + Guid.NewGuid().ToString("N"));
        _root = Path.Combine(_temp, "GameData");
        _overrides = Path.Combine(_temp, "overrides");
        Directory.CreateDirectory(Path.Combine(_root, GameDataPaths.PlayfieldsFolderName));
        Directory.CreateDirectory(_overrides);
        _previousOverride = Environment.GetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName);
        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, _overrides);
    }

    [TestCleanup]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, _previousOverride);
        PlayerMarkets.Reset();
        try { Directory.Delete(_temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [TestMethod]
    public void APlayfieldOnlyInTheOverrideFolderExistsAndIsListedWithTheShippedOnes()
    {
        Directory.CreateDirectory(Path.Combine(_root, GameDataPaths.PlayfieldRelativeDirectory(566)));
        Assert.IsFalse(GameDataPaths.PlayfieldExists(_root, NewPlayfield), "nothing of 10001 yet");

        Directory.CreateDirectory(Path.Combine(_overrides, GameDataPaths.PlayfieldRelativeDirectory(NewPlayfield)));
        Directory.CreateDirectory(Path.Combine(_overrides, GameDataPaths.PlayfieldsFolderName, "notes"));

        Assert.IsTrue(GameDataPaths.PlayfieldExists(_root, NewPlayfield));
        Assert.IsTrue(GameDataPaths.PlayfieldExists(_root, 566));
        CollectionAssert.AreEqual(new[] { 566, NewPlayfield }, GameDataPaths.EnumeratePlayfieldIds(_root).ToArray());

        Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, null);
        Assert.IsFalse(GameDataPaths.PlayfieldExists(_root, NewPlayfield), "without the override folder 10001 is unknown");
        CollectionAssert.AreEqual(new[] { 566 }, GameDataPaths.EnumeratePlayfieldIds(_root).ToArray());
    }

    [TestMethod]
    public void TheGmTeleportGoesAheadToAPlayfieldOnlyInTheOverrideFolder()
    {
        var command = new TeleportCommand(new Lazy<PlayfieldManager>(() => throw new InvalidOperationException("not reached")),
            new GameDataStore(new QuietLogger(), null, _root));
        Player gm = TestWorld.CreatePlayer(1, "Gm");

        var before = new RecordingZoneSession();
        command.Execute(new GmCommandContext(before, gm, ["0", "0", NewPlayfield.ToString()]));
        StringAssert.Contains(Texts(before), "Unknown playfield id: " + NewPlayfield);

        Directory.CreateDirectory(Path.Combine(_overrides, GameDataPaths.PlayfieldRelativeDirectory(NewPlayfield)));
        var after = new RecordingZoneSession();
        command.Execute(new GmCommandContext(after, gm, ["0", "0", NewPlayfield.ToString()]));
        Assert.IsFalse(Texts(after).Contains("Unknown playfield id", StringComparison.Ordinal), Texts(after));
        // Past the GameData check the command goes on to the subject (this test's GM stands on no playfield).
        StringAssert.Contains(Texts(after), "Not on a playfield.");
    }

    [TestMethod]
    public void APlayfieldOnlyInTheOverrideFolderReadsItsMetadataDoorsBoothsAndCollision()
    {
        CopyRealPlayfieldInto(_overrides);
        var store = new GameDataStore(new QuietLogger(), null, _root);

        PlayfieldMetaData? meta = store.GetPlayfieldMetaData(NewPlayfield);
        Assert.IsNotNull(meta, "metadata.json from the override folder");
        Assert.AreEqual(NewPlayfield, meta.PlayfieldId);

        PlayfieldGeometryData geometry = store.GetPlayfieldGeometry(NewPlayfield);
        Assert.IsTrue(geometry.HasAny);
        Assert.IsNotNull(geometry.Dynels?.Dynels.FirstOrDefault(d => d.IdentityInstance == MarketDoor
            && d.IdentityType != (int)ZoneEngine_New.Core.PlayerShops.PlayerShopTerminal.TerminalType), "door zero of 10001");
        Assert.IsTrue(geometry.Dynels!.Dynels.Count(d => d.IdentityType == (int)ZoneEngine_New.Core.PlayerShops.PlayerShopTerminal.TerminalType) > 0,
            "the market booths");
        Assert.IsNotNull(geometry.Collision, "Collision.dat and Surfaces.dat from the override folder");
        Assert.IsTrue(geometry.Collision.HasCollision, "collision meshes");
    }

    [TestMethod]
    public void APlayfieldsReloadFindsAPlayfieldPulledInAfterItWasFirstLookedUp()
    {
        var store = new GameDataStore(new QuietLogger(), null, _root);
        Assert.IsNull(store.GetPlayfieldMetaData(NewPlayfield), "not pulled yet");

        CopyRealPlayfieldInto(_overrides);
        Assert.IsNull(store.GetPlayfieldMetaData(NewPlayfield), "cached until the Playfields reload");

        store.ReleaseIdlePlayfieldCaches(new HashSet<int>());
        Assert.IsNotNull(store.GetPlayfieldMetaData(NewPlayfield), "found after the Playfields reload, with no restart");
    }

    [TestMethod]
    public void AShippedPlayfieldWithAWholeFileOverlayReadsTheOverlayAndItsOtherFilesFromTheShippedFolder()
    {
        CopyRealPlayfieldInto(_root);
        string relative = GameDataPaths.PlayfieldMetadataRelativePath(NewPlayfield);
        string overlay = Path.Combine(_overrides, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(overlay)!);
        File.WriteAllText(overlay, File.ReadAllText(Path.Combine(_root, relative))
            .Replace("\"Player Market, tiers [dng]\"", "\"Overlaid market\"", StringComparison.Ordinal));

        var store = new GameDataStore(new QuietLogger(), null, _root);
        Assert.AreEqual("Overlaid market", store.GetPlayfieldMetaData(NewPlayfield)?.PlayfieldName);
        PlayfieldGeometryData geometry = store.GetPlayfieldGeometry(NewPlayfield);
        Assert.IsNotNull(geometry.Dynels?.Dynels.FirstOrDefault(d => d.IdentityInstance == MarketDoor), "Dynels.dat from the shipped folder");
        Assert.IsTrue(geometry.Collision!.HasCollision, "collision from the shipped folder");
    }

    /// <summary>
    /// The Lost Eden go-live order: the route from Newland's door into 10001 is in place before the Playfields pull brings
    /// 10001's files. The market lookup in between finds no booths there; after the pull's reload it must find them, with
    /// no restart.
    /// </summary>
    [TestMethod]
    public void AMarketRoutedIntoAPlayfieldPulledInLaterOpensAfterThePlayfieldsReload()
    {
        PlayerMarkets.Reset();
        var route = new TeleportRoute
        {
            Playfield = 566, StatelType = (int)LostEden.Protocol.GameData.IdentityType.Door, StatelInstance = 0xC0210236u,
            DestinationPlayfield = NewPlayfield, DestinationType = (int)LostEden.Protocol.GameData.IdentityType.Door,
            DestinationInstance = unchecked((uint)MarketDoor)
        };
        var store = new GameDataStore(new QuietLogger(), new TeleportDestinationCatalog(new[] { route }), _root);
        Assert.IsFalse(PlayerMarkets.TryGetMarket(store, out _), "10001 is routed but not pulled yet: the market is closed");

        CopyRealPlayfieldInto(_overrides);
        store.ReleaseIdlePlayfieldCaches(new HashSet<int>());

        Assert.IsTrue(PlayerMarkets.TryGetMarket(store, out PlayerMarkets.Market market), "open after the Playfields reload");
        Assert.AreEqual(NewPlayfield, market.PlayfieldId);
        Assert.AreEqual(MarketDoor, market.EntranceDoor);
        Assert.AreEqual(123, market.Booths.Count, "every booth of 10001");
    }

    static string Texts(RecordingZoneSession session)
        => string.Join("\n", session.Sent.OfType<ChatTextMessage>().Select(m => m.Text));

    static void CopyRealPlayfieldInto(string root)
    {
        string? privateRoot = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        string source = string.IsNullOrWhiteSpace(privateRoot)
            ? string.Empty
            : Path.Combine(privateRoot, GameDataPaths.PlayfieldRelativeDirectory(NewPlayfield));
        if (!Directory.Exists(source))
            Assert.Inconclusive("Playfield 10001 is not in the private GameData (" + GameDataPaths.EnvironmentVariableName + ").");

        string target = Path.Combine(root, GameDataPaths.PlayfieldRelativeDirectory(NewPlayfield));
        Directory.CreateDirectory(target);
        foreach (string file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
    }

    sealed class QuietLogger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(Exception exception, string message) { }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }
}
