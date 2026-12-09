namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Team request #122: live prints a nano cast's lines on chat group 0x42000018 (Feedback Unknown1), the window the
/// client's own "Executing Nano Program: %s." goes to; ours went out on group 0 and landed in another window. Also the two
/// broken lines (a full weapon's reload printed a literal "%s"; not enough nano used a line live never sends) and the live
/// lines for a resisted hostile nano and XP assigned to research with no goal.
/// </summary>
[TestClass]
public sealed class FeedbackChatGroupTests
{
    const int NanoGroup = 0x42000018;
    const int ResearchGroup = 0x4200001C;
    const int BuffId = 31202;
    const int HostileId = 31207;
    const int ResistId = 31208;
    const int HostileStrain = 777;

    static readonly DateTime Start = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Each cast refusal live sends on the nano group, with live's message id (category 110).</summary>
    [TestMethod]
    [DataRow(NanoCastRefusal.AlreadyCasting, 214890029, DisplayName = "Wait for current nano program execution to finish.")]
    [DataRow(NanoCastRefusal.OutOfRange, 32054429, DisplayName = "Target out of range for nano program.")]
    [DataRow(NanoCastRefusal.Falling, 34043559, DisplayName = "You can't execute nanoprograms while falling!")]
    [DataRow(NanoCastRefusal.NotEnoughNcu, 220179189, DisplayName = "Target does not have enough NCU left.")]
    [DataRow(NanoCastRefusal.NoLineOfSight, 8605508, DisplayName = "Target is not in line of sight!")]
    [DataRow(NanoCastRefusal.NotEnoughNano, 206104233, DisplayName = "Not enough nano energy to execute nanoprogram.")]
    public void ACastRefusalGoesOutOnTheNanoGroup(NanoCastRefusal refusal, int messageId)
    {
        using var world = new World();
        Player caster = world.Player(1);

        NanoRuntime.Refuse(caster, refusal);

        FeedbackMessage line = world.Session(caster).Sent.OfType<FeedbackMessage>().Single();
        Assert.AreEqual(110, line.CategoryId);
        Assert.AreEqual(messageId, line.MessageId);
        Assert.AreEqual(NanoGroup, line.Unknown1);
    }

    /// <summary>"NCU error: Better nano program already running." on the nano group; the target line after it stays on 0.</summary>
    [TestMethod]
    public void ABetterNanoRunningRefusalPutsItsNcuLineOnTheNanoGroup()
    {
        using var world = new World();
        Player caster = world.Player(1);

        NanoRuntime.Refuse(caster, NanoCastRefusal.BetterNanoRunning);

        List<FeedbackMessage> lines = world.Session(caster).Sent.OfType<FeedbackMessage>().ToList();
        Assert.AreEqual(2, lines.Count);
        Assert.AreEqual((101968183, NanoGroup), (lines[0].MessageId, lines[0].Unknown1));
        Assert.AreEqual((184471956, 0), (lines[1].MessageId, lines[1].Unknown1));
    }

    /// <summary>Not enough nano no longer sends "Nanoprogram did not activate. Not enough nanoenergy." (90418825).</summary>
    [TestMethod]
    public void NotEnoughNanoNeverSendsTheLineLiveDoesNotUse()
    {
        using var world = new World();
        Player caster = world.Player(1);

        NanoRuntime.Refuse(caster, NanoCastRefusal.NotEnoughNano);

        Assert.IsFalse(world.Session(caster).Sent.OfType<FeedbackMessage>().Any(line => line.MessageId == 90418825));
    }

    /// <summary>Refusals live sends on group 0 stay there.</summary>
    [TestMethod]
    [DataRow(NanoCastRefusal.Recharging)]
    [DataRow(NanoCastRefusal.InvalidTarget)]
    [DataRow(NanoCastRefusal.MustStandStill)]
    public void OtherRefusalsStayOnGroupZero(NanoCastRefusal refusal)
    {
        using var world = new World();
        Player caster = world.Player(1);

        NanoRuntime.Refuse(caster, refusal);

        Assert.IsTrue(world.Session(caster).Sent.OfType<FeedbackMessage>().All(line => line.Unknown1 == 0));
    }

    /// <summary>A landed buff: "Nano program executed successfully." on the nano group, as live sends all 4857 of them.</summary>
    [TestMethod]
    public void ALandedCastSaysExecutedSuccessfullyOnTheNanoGroup()
    {
        NanoSpell buff = TestNanos.Create(BuffId, can: CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf, attackDelay: 100);
        using var world = new World(new StubItemBuilder().Add(buff));
        Player caster = world.Player(1);
        Assert.IsTrue(caster.TryAddUploadedNano(BuffId));

        caster.BeginNanoCast(new PendingNanoCast(buff, caster.Identity, 0, 100, Start));
        NanoRuntime.Tick(caster, Start.AddSeconds(2));

        Assert.AreEqual(1, caster.Buffs.Count, "the buff landed");
        FeedbackMessage line = world.Session(caster).Sent.OfType<FeedbackMessage>()
            .Single(message => message.MessageId == ClientFeedback.NanoExecutedSuccessfully);
        Assert.AreEqual(NanoGroup, line.Unknown1);
    }

    /// <summary>
    /// A monster's hostile nano the player resists: the player hears "You countered %s's attempt to run %s within your
    /// NCU." and not "forces your NCU to run"; nothing lands.
    /// </summary>
    [TestMethod]
    public void APlayerWhoResistsAMonstersNanoIsToldTheyCounteredIt()
    {
        NanoSpell debuff = TestNanos.Create(HostileId, can: CanFlags.ApplyOnHostile, attackDelay: 100, strain: HostileStrain);
        using var world = new World(new StubItemBuilder().Add(debuff));
        Player victim = world.Player(1);
        ResistEverything(victim);
        NpcCharacter caster = world.Npc(2);
        caster.Name = "Baffix";
        caster.Stats.Set(CharacterStat.Side, 3);
        world.Session(victim).Sent.Clear();

        caster.BeginNanoCast(new PendingNanoCast(debuff, victim.Identity, 0, 100, Start));
        NanoRuntime.Tick(caster, Start.AddSeconds(2));

        Assert.IsFalse(victim.Buffs.Any(buff => buff.Id == HostileId), "the debuff was resisted");
        List<string> lines = world.Session(victim).Sent.OfType<FormatFeedbackMessage>().Select(m => m.Message).ToList();
        CollectionAssert.Contains(lines, ClientFeedback.FormatText(ClientFeedback.CounteredAttemptToRun, "Baffix", debuff.Name));
        CollectionAssert.DoesNotContain(lines, ClientFeedback.FormatText(ClientFeedback.ForcesYourNcuToRun, "Baffix", debuff.Name));
    }

    /// <summary>A player's hostile nano a monster resists: "Target resisted." on the nano group.</summary>
    [TestMethod]
    public void ACastAMonsterResistsSaysTargetResistedOnTheNanoGroup()
    {
        NanoSpell debuff = TestNanos.Create(HostileId, can: CanFlags.ApplyOnHostile, attackDelay: 100, strain: HostileStrain);
        using var world = new World(new StubItemBuilder().Add(debuff));
        Player caster = world.Player(1);
        Assert.IsTrue(caster.TryAddUploadedNano(HostileId));
        NpcCharacter monster = world.Npc(2);
        monster.Stats.Set(CharacterStat.Side, 3);
        ResistEverything(monster);
        world.Session(caster).Sent.Clear();

        caster.BeginNanoCast(new PendingNanoCast(debuff, monster.Identity, 0, 100, Start));
        NanoRuntime.Tick(caster, Start.AddSeconds(2));

        Assert.IsFalse(monster.Buffs.Any(buff => buff.Id == HostileId), "the debuff was resisted");
        FeedbackMessage line = world.Session(caster).Sent.OfType<FeedbackMessage>()
            .Single(message => message.MessageId == ClientFeedback.TargetResisted);
        Assert.AreEqual(NanoGroup, line.Unknown1);
        Assert.IsFalse(world.Session(caster).Sent.OfType<FeedbackMessage>()
            .Any(message => message.MessageId == ClientFeedback.NanoExecutedSuccessfully));
    }

    /// <summary>
    /// XP earned with the research slider up and no research goal: live's "You have assigned XP to research, but do not
    /// currently have a research goal." on the research group, and the whole grant is still XP.
    /// </summary>
    [TestMethod]
    public void XpAssignedToResearchWithoutAGoalIsAnnouncedAndKeptAsXp()
    {
        using var world = new World();
        Player player = world.Player(1);
        player.Stats.Set(CharacterStat.Level, 10, StatDetail.Base);
        player.Stats.Set(CharacterStat.XP, 0, StatDetail.Base);
        player.Stats.Set(CharacterStat.PersonalResearchLevel, 50, StatDetail.Base);
        player.Stats.Set(CharacterStat.PersonalResearchGoal, 0, StatDetail.Base);

        player.AwardXp(100, XpSource.Quest);

        FeedbackMessage line = world.Session(player).Sent.OfType<FeedbackMessage>()
            .Single(message => message.MessageId == ClientFeedback.ResearchWithoutGoal);
        Assert.AreEqual(ResearchGroup, line.Unknown1);
        Assert.AreEqual(100, player.Stats.GetOrZero(CharacterStat.XP), "no goal: research takes nothing");
    }

    /// <summary>With the research slider at 0 nothing is assigned to research, so the line is not sent.</summary>
    [TestMethod]
    public void XpWithTheResearchSliderAtZeroSaysNothingAboutResearch()
    {
        using var world = new World();
        Player player = world.Player(1);
        player.Stats.Set(CharacterStat.Level, 10, StatDetail.Base);
        player.Stats.Set(CharacterStat.XP, 0, StatDetail.Base);
        player.Stats.Set(CharacterStat.PersonalResearchLevel, 0, StatDetail.Base);

        player.AwardXp(100, XpSource.Quest);

        Assert.IsFalse(world.Session(player).Sent.OfType<FeedbackMessage>()
            .Any(message => message.MessageId == ClientFeedback.ResearchWithoutGoal));
        Assert.AreEqual(100, player.Stats.GetOrZero(CharacterStat.XP));
    }

    /// <summary>
    /// Ammo dropped on a full gun: "%s is already fully loaded." as FormatFeedback with the gun's name (the plain
    /// Feedback printed a literal "%s"), and the ammo stays where it was.
    /// </summary>
    [TestMethod]
    public void AmmoDroppedOnAFullGunNamesTheGun()
    {
        using var world = new World();
        Player player = world.Player(1);
        Item gun = TestWorld.CreateItem(lowId: 2101, highId: 2101, instanceId: 9101, name: "Bolter Cannon 42mm");
        gun.Definition.Stats[CharacterStat.MaxEnergy] = 40;
        gun.Definition.Stats[CharacterStat.AmmoType] = 2;
        player.SetWeapon(WeaponSlot.MainHand, new CharacterWeapon { Item = gun });
        Item ammo = TestWorld.CreateItem(lowId: 2102, highId: 2102, instanceId: 9102, name: "Bullets", stackCount: 100);
        ammo.Definition.Stats[CharacterStat.AmmoType] = 2;
        ammo.Definition.Stats[CharacterStat.MaxEnergy] = 100;
        int slot = player.Inventory.Inventory.FindFreeSlot();
        Assert.IsTrue(player.Inventory.Inventory.Add(slot, ammo));
        var source = new Identity { Type = IdentityType.Inventory, Instance = player.Inventory.Inventory.Offset + slot };
        world.Session(player).Sent.Clear();

        object?[] args = [player, source, new Identity { Type = IdentityType.WeaponInstance, Instance = gun.InstanceId }, false];
        bool handled = (bool)typeof(GenericCmdMessageHandler)
            .GetMethod("TryReloadFromDrop", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args)!;

        Assert.IsTrue(handled, "the drop is a reload");
        Assert.IsFalse((bool)args[3]!, "nothing was reloaded");
        Assert.IsFalse(world.Session(player).Sent.OfType<FeedbackMessage>().Any(), "no plain Feedback with a literal %s");
        FormatFeedbackMessage line = world.Session(player).Sent.OfType<FormatFeedbackMessage>().Single();
        Assert.AreEqual(ClientFeedback.FormatText(ClientFeedback.AlreadyFullyLoaded, "Bolter Cannon 42mm"), line.Message);
        Assert.AreSame(ammo, player.Inventory.Inventory.Content[slot], "the ammo stays put");
        Assert.AreEqual(100, ammo.StackCount);
    }

    /// <summary>A permanent buff that resists <see cref="HostileStrain"/> every time.</summary>
    static void ResistEverything(Character character)
    {
        NanoSpell resist = TestNanos.Create(ResistId, durationCentiseconds: 600000, ncuCost: 1,
            can: CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf,
            modifiers: [new ItemSpell { FunctionType = (int)FunctionType.ResistNanoStrain, Arguments = [HostileStrain, 100] }]);
        Assert.AreEqual(BuffApplyDecision.Apply, character.TryApplyBuff(resist, character.Identity, Start, out _, out _));
        Assert.AreEqual(100, character.NanoStrainResistPercent(HostileStrain));
    }

    /// <summary>A bare playfield with a dynel registry, locality, item stubs and an XP table: enough for casts and XP.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;
        readonly DynelRegistry _registry = new();
        readonly Dictionary<int, RecordingZoneSession> _sessions = new();

        public Playfield Playfield { get; }

        public World(StubItemBuilder? items = null)
        {
            _services = new ServiceCollection()
                .AddSingleton(_registry)
                .AddSingleton(new PlayfieldLocality(4582, null))
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton<IItemBuilder>(items ?? new StubItemBuilder())
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton(XpTable.Create())
                .BuildServiceProvider();
            Playfield = BarePlayfield.Create(4582, _services);
        }

        public Player Player(int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Playfield = Playfield;
            player.Position = new Vector3(0, 0, 0);
            player.Stats.Set(CharacterStat.Level, 60);
            player.Stats.Set(CharacterStat.Profession, 3);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxNCU, 60);
            player.Stats.Set(CharacterStat.MaxNanoEnergy, 500);
            player.Stats.Set(CharacterStat.CurrentNano, 500);
            player.Stats.Set(CharacterStat.XPModifier, 0);
            var session = new RecordingZoneSession { State = SessionState.InPlay };
            session.BindPlayer(player);
            player.Session = session;
            _sessions[id] = session;
            _registry.Register(player);
            return player;
        }

        public NpcCharacter Npc(int id)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new StubItemBuilder())
            {
                Playfield = Playfield,
                Attackable = true,
                Position = new Vector3(1, 0, 0)
            };
            npc.Stats.Set(CharacterStat.Level, 60);
            npc.Stats.Set(CharacterStat.MaxHealth, 100);
            npc.Stats.Set(CharacterStat.Health, 100);
            npc.Stats.Set(CharacterStat.MaxNCU, 60);
            _registry.Register(npc);
            return npc;
        }

        public RecordingZoneSession Session(Player player) => _sessions[player.Identity.Instance];

        public void Dispose() => _services.Dispose();
    }

    /// <summary>An <see cref="IGameData"/> that answers only the XP table: levels 1-200 at 10,000 XP each.</summary>
    public class XpTable : DispatchProxy
    {
        internal static IGameData Create() => DispatchProxy.Create<IGameData, XpTable>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IGameData.TryGetXpLevel) && args is [int level, _])
            {
                bool known = level is >= 1 and <= 200;
                args[1] = known
                    ? new XpLevelEntry { Level = level, NextLevelXp = 10_000, FloorXp = (level - 1) * 10_000, KillAward = 100 }
                    : null;
                return known;
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
