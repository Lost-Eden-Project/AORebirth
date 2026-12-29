namespace ZoneEngine_New.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Quests;

/// <summary>
/// Brandon Thorn's startup rechargers (QuestRewards.json 8439) came as 291082/291083 at QL 1 while shops sell the same
/// item as 291082/291082, so a new character's two stacks never joined. Runs against the runtime GameData.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class StarterRechargerStackTests
{
    const string StarterReward = "8439";
    const int Recharger = 291082;

    [TestMethod]
    public void TheStarterRechargersStackWithTheShopsRechargers()
    {
        var log = new Logger();
        var data = new GameDataStore(log);
        var catalog = new ItemTemplateCatalog(data, log);
        if (catalog.Count == 0)
            Assert.Inconclusive("items.dat is not available");
        var items = new ItemBuilder(catalog, log);
        var minter = new HashItemMinter(data, catalog, items);
        QuestRewardTable rewards = SharedStarterReward(data, minter, log);
        var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 8439 }, log, items);

        Assert.IsTrue(rewards.TryResolve(StarterReward, player, null, out var given), log.Problems);
        QuestRewardItem starter = given.Single(item => item.Id == Recharger);
        Assert.AreEqual(50, starter.Count);

        Assert.IsTrue(data.TryResolveHashInstance("FIAI", out HashInstance family));
        Assert.IsTrue(minter.TryRollShopIds(family, 1, out int low, out int high, out int quality));
        Item fromReward = items.Create(starter.Id, starter.HighId ?? starter.Id, starter.Quality, ItemSource.Quest);
        Item fromShop = items.Create(low, high, quality, ItemSource.Quest);

        Assert.IsTrue(InventoryStacking.IsStackable(fromReward));
        Assert.IsTrue(InventoryStacking.SameStack(fromReward, fromShop),
            $"starter {starter.Id}/{starter.HighId} QL {starter.Quality}, shop {low}/{high} QL {quality}");
    }

    /// <summary>
    /// The runtime table's entry that every new character gets, alone: a hash another row names may live only in the
    /// overlays, and one unknown hash keeps the whole table from loading.
    /// </summary>
    static QuestRewardTable SharedStarterReward(GameDataStore data, HashItemMinter minter, Logger log)
    {
        JsonNode table = JsonNode.Parse(File.ReadAllText(GameDataPaths.ResolveFile(data.RootPath, QuestRewardTable.FileName)))!;
        JsonNode shared = table[StarterReward]!["Entries"]![0]!;
        string? previous = Environment.GetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName);
        string folder = Path.Combine(Path.GetTempPath(), "aorebirth-starter-reward-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, QuestRewardTable.FileName),
                "{\"" + StarterReward + "\":{\"Entries\":[" + shared.ToJsonString() + "]}}");
            Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, folder);
            return new QuestRewardTable(data, minter, log);
        }
        finally
        {
            Environment.SetEnvironmentVariable(GameDataPaths.OverrideEnvironmentVariableName, previous);
            Directory.Delete(folder, true);
        }
    }

    sealed class Logger : IZoneLogger
    {
        internal string Problems = string.Empty;
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) => Problems += message + Environment.NewLine;
        public void Error(string message) { }
        public void Error(Exception exception, string message) { }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }
}
