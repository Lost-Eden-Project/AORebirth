namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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
using ZoneEngine_New.Core.Quests;

/// <summary>
/// Bug #1382 / team request 246: combined alien armor asks for a mission bit only a finished Apotheosis 10 sets. The server
/// let it be worn, the client refused: it was never sent that stat, and its own SetFlag does nothing on a stat it does not
/// have. Every mission bit stat goes out at login, and a finished research's bits with it, always.
/// </summary>
[TestClass]
public sealed class ResearchMissionBitTests
{
    const int Apotheosis10 = 10011;
    const int Apotheosis10Item = 303277;
    const int ApotheosisBit = 1 << 16;
    const CharacterStat ApotheosisStat = CharacterStat.MissionBits5;

    /// <summary>The 18 the client knows; the last two are the server's own.</summary>
    static readonly CharacterStat[] ClientMissionBits =
    [
        CharacterStat.MissionBits1, CharacterStat.MissionBits2, CharacterStat.MissionBits3, CharacterStat.MissionBits4,
        CharacterStat.MissionBits5, CharacterStat.MissionBits6, CharacterStat.MissionBits7, CharacterStat.MissionBits8,
        CharacterStat.MissionBits9, CharacterStat.MissionBits10, CharacterStat.MissionBits11, CharacterStat.MissionBits12,
        CharacterStat.MissionBits13, CharacterStat.MissionBits14, CharacterStat.MissionBits15, CharacterStat.MissionBits16,
        CharacterStat.MissionBits17, CharacterStat.MissionBits18
    ];

    [TestMethod]
    public void AFreshCharacterIsSentEveryMissionBitStatAsZero()
    {
        using var world = new World();
        Dictionary<int, uint> sent = world.Login();

        foreach (CharacterStat stat in ClientMissionBits)
            Assert.AreEqual(0u, sent.TryGetValue((int)stat, out uint value) ? value : uint.MaxValue, $"{stat} is sent, and is 0");
        Assert.IsFalse(sent.ContainsKey((int)CharacterStat.MissionBits19), "the server's own stay with the server");
        Assert.IsFalse(sent.ContainsKey((int)CharacterStat.MissionBits20));
    }

    [TestMethod]
    public void AFinishedApotheosisIsSentTogetherWithTheBitsAlreadySet()
    {
        using var world = new World();
        world.Player.Stats.Set(ApotheosisStat, 0b101, StatDetail.Base);
        Assert.AreEqual(0b101u, world.Login()[(int)ApotheosisStat], "not before the research is finished");

        world.Player.LoadTrainedPerks([Apotheosis10]);

        Assert.AreEqual((uint)(ApotheosisBit | 0b101), world.Login()[(int)ApotheosisStat]);
        Assert.AreEqual(0b101, world.Player.Stats.GetOrZero(ApotheosisStat, StatDetail.Base), "the stored value stays as it was");
    }

    /// <summary>A quest that sets or clears another bit of the stat sends the whole stat: the research's bit must be in it.</summary>
    [TestMethod]
    public void AnotherBitChangingLaterDoesNotTakeTheResearchsAway()
    {
        using var world = new World();
        world.Player.LoadTrainedPerks([Apotheosis10]);
        world.Player.Stats.DrainDirty();
        int other = MissionBitOf(ApotheosisStat, 3);

        MissionBits.Set(world.Player.Stats, other);
        Assert.AreEqual(ApotheosisBit | 0b1000, Sent(world.Player, ApotheosisStat));
        MissionBits.Clear(world.Player.Stats, other);
        Assert.AreEqual(ApotheosisBit, Sent(world.Player, ApotheosisStat));
    }

    /// <summary>A perk reset or a reset research takes its bit with it.</summary>
    [TestMethod]
    public void WithoutTheResearchTheBitIsGone()
    {
        using var world = new World();
        world.Player.LoadTrainedPerks([Apotheosis10]);
        world.Player.LoadTrainedPerks([]);

        Assert.AreEqual(0u, world.Login()[(int)ApotheosisStat]);
    }

    /// <summary>Only research: the client works out a worn item's own flags, and takes them away with the item.</summary>
    [TestMethod]
    public void AFlagHeldByWornGearIsLeftToTheClient()
    {
        using var world = new World();
        world.Player.Stats.AddBonus(ApotheosisStat, 1 << 7);

        Assert.AreEqual(1 << 7, world.Player.Stats.GetOrZero(ApotheosisStat));
        Assert.AreEqual(0u, world.Login()[(int)ApotheosisStat]);
    }

    /// <summary>The real research and the real armor: what the client checks passes on the values it was sent.</summary>
    [TestMethod]
    public void TheShippedApotheosisSetsTheBitTheArmorAsksFor()
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !File.Exists(Path.Combine(root, GameDataPaths.ItemsFileName)))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData.");
        PerkCatalog perks = PerkCatalog.Load(root!);
        Assert.IsTrue(perks.TryGetItemId(Apotheosis10, out int item));
        Assert.AreEqual(Apotheosis10Item, item);
        Assert.IsTrue(perks.IsResearch(Apotheosis10));
        var catalog = new ItemTemplateCatalog(new GameDataStore(new StubLogger()), new StubLogger());
        Assert.IsTrue(catalog.TryGet(item, out ItemTemplate template));
        ItemSpell flag = template.SpellList[EventType.OnWear].Single(spell => spell.Is(FunctionType.SetFlag));
        Assert.IsTrue(flag.TryReadInt(0, out int stat) && flag.TryReadInt(1, out int bit) && bit == 16);
        Assert.AreEqual((int)ApotheosisStat, stat);
        Assert.IsTrue(flag.Requirements is not { Count: > 0 });
    }

    static int MissionBitOf(CharacterStat stat, int bit)
        => Enumerable.Range(0, MissionBits.Count).Single(number => MissionBits.Locate(number) == (stat, 1 << bit));

    static int Sent(Player player, CharacterStat stat)
        => player.Stats.DrainDirty().Single(row => (int)row.Value1 == (int)stat).Value2;

    sealed class World : IDisposable
    {
        readonly string _root = Path.Combine(Path.GetTempPath(), "aorebirth-research-bits-" + Guid.NewGuid().ToString("N"));

        internal Player Player { get; }

        internal World()
        {
            Directory.CreateDirectory(_root);
            File.WriteAllText(Path.Combine(_root, "Perks.json"), $$"""
                { "PerkLines": [ { "Flags": 64, "Perks": [ { "Id": {{Apotheosis10}}, "ItemId": {{Apotheosis10Item}}, "Tier": 10 } ] } ] }
                """);
            StubItemBuilder items = new StubItemBuilder().Add(new ItemTemplate
            {
                Id = Apotheosis10Item,
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnWear] =
                    [
                        new ItemSpell { FunctionType = (int)FunctionType.SetFlag, Arguments = [(int)ApotheosisStat, 16] }
                    ]
                }
            });
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 41 }, new StubLogger(), items)
            {
                FirstName = "Researcher",
                PerkCatalog = PerkCatalog.Load(_root),
                PerkActionCatalog = PerkActionCatalog.Empty
            };
            Player.Inventory.Apply(new CharacterHydrationResult(), 41, items);
            foreach ((CharacterStat stat, int value) in new[]
                     {
                         (CharacterStat.Breed, 1), (CharacterStat.Profession, 1), (CharacterStat.TitleLevel, 7), (CharacterStat.Level, 220),
                         (CharacterStat.MaxHealth, 10000), (CharacterStat.Health, 10000)
                     })
                Player.Stats.Set(stat, value);
        }

        /// <summary>The stats of the FullCharacter the client gets at login.</summary>
        internal Dictionary<int, uint> Login()
        {
            FullCharacterMessage full = Player.BuildFullCharacterMessage();
            return full.Stats1.Select(row => ((int)row.Value1, (uint)row.Value2))
                .Concat(full.Stats2.Select(row => ((int)row.Value1, (uint)row.Value2)))
                .ToDictionary(row => row.Item1, row => row.Item2);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
