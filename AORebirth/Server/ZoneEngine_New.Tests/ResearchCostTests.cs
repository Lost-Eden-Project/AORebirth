namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Network;

/// <summary>
/// Team request 205: research tiers 9 and 10 cost 150 and 200 million XP, not 740 and 900. Who was part way through one
/// needs no more than the whole tier costs now, and the XP a finished tier does not need stays XP.
/// </summary>
[TestClass]
public sealed class ResearchCostTests
{
    const int Tier8 = 2027, Tier9 = 2028, Tier10 = 2029;
    const int Cost9 = 150_000_000, Cost10 = 200_000_000;

    [TestMethod]
    public void TheShippedTiersCostWhatTheRequestAsksFor()
    {
        foreach (string root in Roots())
        {
            using JsonDocument file = JsonDocument.Parse(File.ReadAllText(GameDataPaths.ResolveFile(root, GameDataPaths.ResearchFileName)));
            int lines = 0;
            foreach (JsonElement line in file.RootElement.GetProperty("PersonalResearch").EnumerateArray())
            {
                string name = line.GetProperty("Name").GetString()!;
                Dictionary<int, int> xp = line.GetProperty("Tiers").EnumerateArray()
                    .ToDictionary(tier => tier.GetProperty("Tier").GetInt32(), tier => tier.GetProperty("Xp").GetInt32());
                bool apotheosis = name == "Apotheosis";
                Assert.AreEqual(apotheosis ? 100_000_000 : Cost9, xp[9], $"{root}: {name} 9");
                Assert.AreEqual(apotheosis ? 100_000_000 : Cost10, xp[10], $"{root}: {name} 10");
                Assert.IsTrue(xp[8] < xp[9] || apotheosis, $"{root}: {name} 8 costs less than 9");
                lines++;
            }
            Assert.IsTrue(lines > 90, $"{root}: {lines} lines");
        }
    }

    /// <summary>600 of the old 740 million still missing: the whole new tier, no more.</summary>
    [TestMethod]
    public void WhoHadMoreLeftThanTheTierCostsNowNeedsTheWholeNewTier()
    {
        using var world = new World(stored: 600_000_000);

        Assert.IsTrue(world.Player.TrySelectPersonalResearch(Tier9));
        Assert.AreEqual(Cost9, world.LastRemaining(Tier9), "the client is told the new total");
        Assert.AreEqual(Cost9 / 10, world.Player.PlanResearchXp(int.MaxValue), "one grant gives a tenth of the tier at most, of the new total too");

        Assert.AreEqual(0, world.Player.ApplyResearchXp(50_000_000));
        Assert.AreEqual(100_000_000, world.LastRemaining(Tier9));
        Assert.AreEqual(100_000_000, world.Stored(Tier9));
        Assert.IsFalse(world.Player.TrainedPerks.Contains(Tier9));

        // What the tier does not need is handed back, to the XP it came from.
        Assert.AreEqual(25_000_000, world.Player.ApplyResearchXp(125_000_000));
        Assert.IsTrue(world.Player.TrainedPerks.Contains(Tier9));
        Assert.AreEqual(Tier10, world.Player.Stats.GetOrZero(CharacterStat.PersonalResearchGoal), "on to tier 10");
        Assert.AreEqual(Cost10 / 10, world.Player.PlanResearchXp(int.MaxValue));
    }

    [TestMethod]
    public void WhoHadLessLeftKeepsIt()
    {
        using var world = new World(stored: 40_000_000);

        Assert.IsTrue(world.Player.TrySelectPersonalResearch(Tier9));
        Assert.AreEqual(40_000_000, world.LastRemaining(Tier9));
        Assert.AreEqual(0, world.Player.ApplyResearchXp(10_000_000));
        Assert.AreEqual(30_000_000, world.Stored(Tier9));
    }

    [TestMethod]
    public void WhoStartsNowNeedsTheWholeTier()
    {
        using var world = new World(stored: null);

        Assert.IsTrue(world.Player.TrySelectPersonalResearch(Tier9));
        Assert.AreEqual(Cost9, world.LastRemaining(Tier9));
        Assert.AreEqual(1, world.Player.ApplyResearchXp(Cost9 + 1));
        Assert.IsTrue(world.Player.TrainedPerks.Contains(Tier9));
    }

    static IEnumerable<string> Roots()
    {
        DirectoryInfo? directory = new(Path.GetDirectoryName(SourceFile())!);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "GameData", GameDataPaths.ResearchFileName)))
            directory = directory.Parent;
        Assert.IsNotNull(directory, "the repository's GameData");
        yield return Path.Combine(directory.FullName, "GameData");
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (!string.IsNullOrWhiteSpace(root) && File.Exists(Path.Combine(root, GameDataPaths.ResearchFileName)))
            yield return root;
    }

    static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    /// <summary>A level 220 agent with tier 8 of Exploration finished and tier 9 as far as <c>stored</c> says, in play.</summary>
    sealed class World : IDisposable
    {
        readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-research-cost-" + Guid.NewGuid().ToString("N"));
        readonly RecordingZoneSession _session = new() { State = SessionState.InPlay };

        internal Player Player { get; }

        internal World(int? stored)
        {
            Directory.CreateDirectory(_root);
            File.Copy(Path.Combine(Roots().First(), GameDataPaths.ResearchFileName), Path.Combine(_root, GameDataPaths.ResearchFileName));
            File.WriteAllText(Path.Combine(_root, "Perks.json"), "{\"PerkLines\":[]}");
            var items = new StubItemBuilder();
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 205 }, new StubLogger(), items)
            {
                FirstName = "Researcher",
                ResearchCatalog = ResearchCatalog.Load(_root),
                PerkCatalog = PerkCatalog.Load(_root),
                PerkActionCatalog = PerkActionCatalog.Empty,
                Session = _session
            };
            Player.Inventory.Apply(new CharacterHydrationResult(), 205, items);
            Player.Stats.Set(CharacterStat.Level, 220);
            Player.Stats.Set(CharacterStat.PersonalResearchLevel, 100);
            Assert.IsTrue(Player.ResearchCatalog.TryGet(Tier9, out ResearchTier tier));
            Player.Stats.Set(CharacterStat.Profession, Enumerable.Range(1, 15).First(tier.AllowsProfession));
            Player.LoadTrainedPerks([Tier8]);
            Player.Research.Restore(stored is int left ? [new ResearchProgressRecord(Tier9, left)] : []);
        }

        internal int LastRemaining(int research)
            => _session.Sent.OfType<PerkUpdateMessage>().Last(message => message.PerkId == research).Remaining;

        internal int Stored(int research)
            => Player.Research.TryGetRemaining(research, out int left) ? left : -1;

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
