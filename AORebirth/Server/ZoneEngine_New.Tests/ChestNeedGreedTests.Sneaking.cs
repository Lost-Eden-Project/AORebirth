namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Movement;
using ZoneEngine_New.Core.NpcScripts;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Quests.Dungeons;

using MovementAction = ZoneEngine_New.Core.Movement.MovementAction;

/// <summary>
/// A sneaker who uses, picks or takes something in the world is given away: a dungeon's chests could be looted past its
/// monsters unseen. Sneaking again with the loot still open, or while a use winds up, does not get around it.
/// </summary>
public sealed partial class ChestNeedGreedTests
{
    const int WorldObjectId = 52190077;

    [TestMethod]
    public void OpeningAChestGivesASneakerAway()
    {
        using var rig = new Rig();
        rig.Stock(0, 51510001);
        Sneak(rig);

        Use(rig, rig.Chest.Identity);

        Assert.IsTrue(rig.Chest.IsOpen, "the chest opens");
        AssertGivenAway(rig);
    }

    [TestMethod]
    public void OpeningACorpseGivesASneakerAway()
    {
        using var rig = new Rig();
        Corpse corpse = rig.AddCorpse();
        corpse.Playfield = rig.Playfield;
        corpse.Position = rig.Leader.Position;
        Sneak(rig);

        Use(rig, corpse.Identity);

        Assert.IsTrue(corpse.IsOpen, "the corpse opens");
        AssertGivenAway(rig);
    }

    [TestMethod]
    public void ARefusedUseLeavesTheSneakerHidden()
    {
        using var rig = new Rig(lockDifficulty: 50);
        Sneak(rig);

        Use(rig, rig.Chest.Identity);

        Assert.IsFalse(rig.Chest.IsOpen, "locked");
        Assert.AreEqual(MovementState.Sneak, rig.Leader.Motor.State, "nothing happened, so nothing gave the player away");
    }

    [TestMethod]
    public void ClosingTheirOwnLootLeavesTheSneakerHidden()
    {
        using var rig = new Rig();
        rig.Stock(0, 51510001);
        Use(rig, rig.Chest.Identity);
        Sneak(rig);

        Use(rig, rig.Chest.Identity);

        Assert.IsFalse(rig.Chest.IsOpen, "the second use closes it");
        Assert.AreEqual(MovementState.Sneak, rig.Leader.Motor.State);
    }

    [TestMethod]
    public void TakingFromAChestOpenedBeforeSneakingGivesTheSneakerAway()
    {
        using var rig = new Rig();
        Item item = rig.Stock(0, 51510001);
        Use(rig, rig.Chest.Identity);
        Sneak(rig);

        Assert.IsTrue(rig.TryTake(rig.Leader, 0), "the item is taken");

        AssertGivenAway(rig);
        rig.Flush.HardFlush(rig.Leader);
        rig.AssertStorageMatchesMemory(item);
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void DeletingFromAChestOpenedBeforeSneakingGivesTheSneakerAway()
    {
        using var rig = new Rig();
        Item item = rig.Stock(0, 51510001);
        Use(rig, rig.Chest.Identity);
        Sneak(rig);

        rig.Delete(rig.Leader, rig.Chest, 0, item);

        Assert.AreEqual(0, rig.Chest.Loot.Content.Count, "the item is deleted");
        AssertGivenAway(rig);
    }

    [TestMethod]
    [DataRow(1000, true)]
    [DataRow(0, false)]
    public void PickingALockGivesASneakerAwayWhetherItOpensOrNot(int skill, bool opens)
    {
        using var rig = new Rig(lockDifficulty: 500);
        Item pick = rig.Transient(51510002);
        pick.Definition.Stats[CharacterStat.Can] = (int)CanFlags.BreakAndEnter;
        int slot = rig.Leader.Inventory.Inventory.FindFreeSlot();
        Assert.IsTrue(rig.Leader.Inventory.Inventory.Add(slot, pick));
        rig.Leader.Stats.Set(CharacterStat.BreakingEntry, skill);
        Sneak(rig);

        Send(rig, GenericCmdAction.UseItemOnItem, rig.Chest.Identity, new Identity { Type = IdentityType.Inventory, Instance = slot });

        if (opens)
            Assert.IsFalse(rig.Chest.IsLocked, "the lock opens");
        AssertGivenAway(rig);
    }

    [TestMethod]
    public void PickingUpAWorldItemGivesASneakerAway()
    {
        using var rig = new Rig();
        WorldItem rock = WorldObject(rig, CanFlags.Carry, delay: 0);
        Sneak(rig);

        // The despawn of the taken item needs the spawn system, which the rig's bare playfield does not run.
        try
        {
            WorldItemTransfers.TryPickup(rig.Leader, rock, rig.Actions, rig.Service<IItemBuilder>(), null);
        }
        catch (Exception exception) when (exception is NullReferenceException or InvalidOperationException)
        {
        }

        Assert.IsTrue(rig.Leader.Inventory.Inventory.Content.Values.Any(item => item.LowId == rock.LowId), "the rock is taken");
        AssertGivenAway(rig);
    }

    [TestMethod]
    public void UsingAWorldObjectGivesASneakerAwayAsItsUseStarts()
    {
        using var rig = new Rig();
        WorldItem terminal = WorldObject(rig, CanFlags.Use, delay: 300);
        Sneak(rig);

        Use(rig, terminal.Identity);

        Assert.IsTrue(rig.Service<ItemUseService>().HasPending(LeaderId), "the use winds up");
        AssertGivenAway(rig);
    }

    [TestMethod]
    public void SneakingWhileAUseWindsUpEndsWhenItGoesOff()
    {
        using var rig = new Rig();
        WorldItem terminal = WorldObject(rig, CanFlags.Use, delay: 300);
        Use(rig, terminal.Identity);
        ItemUseService uses = rig.Service<ItemUseService>();
        Assert.IsTrue(uses.HasPending(LeaderId), "the use winds up");
        Sneak(rig);

        uses.Tick(1);
        Assert.AreEqual(MovementState.Sneak, rig.Leader.Motor.State, "still winding up");
        uses.Tick(3);

        Assert.IsFalse(uses.HasPending(LeaderId), "the use went off");
        AssertGivenAway(rig);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void UsingAnNpcWhoseScriptAnswersGivesASneakerAway(bool answers)
    {
        using var rig = new Rig();
        var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 52190078 }, rig.Service<IItemBuilder>())
        {
            Name = "Lever", Playfield = rig.Playfield, Position = rig.Leader.Position
        };
        npc.Stats.Set(CharacterStat.MaxHealth, 100);
        npc.Stats.Set(CharacterStat.Health, 100);
        NpcScriptTrigger trigger = answers ? NpcScriptTrigger.Used : NpcScriptTrigger.Death;
        npc.AttachScript(new NpcScriptRunner(new NpcScriptProgram("Lever", "Lever.json", [],
            [new ScriptHandler(trigger, 0, 0, 0, 1, false, 0, 100, false, 0)], [new ScriptOp(ScriptOpCode.End)], [], [], [], []),
            ScriptArgs.Empty, npc));
        rig.Registry.Register(npc);
        Sneak(rig);

        Use(rig, npc.Identity);

        if (answers)
            AssertGivenAway(rig);
        else
            Assert.AreEqual(MovementState.Sneak, rig.Leader.Motor.State, "nothing answered the use");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void TakingOrFindingAMissionItemGivesASneakerAway(bool bySelecting)
    {
        using var rig = new Rig();
        var dungeon = (QuestDungeonPlayfield)RuntimeHelpers.GetUninitializedObject(typeof(QuestDungeonPlayfield));
        foreach (string field in new[] { "_serviceProvider", "_dynelRegistry", "_lifecycleSync", "<Identity>k__BackingField", "_logger" })
        {
            FieldInfo info = typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!;
            info.SetValue(dungeon, info.GetValue(rig.Playfield));
        }
        typeof(QuestDungeonPlayfield).GetField("<QuestId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(dungeon, "Q");
        var item = new MissionObjectiveItem(new MissionItemObjectiveBinding
        {
            QuestId = "Q", OwnerId = LeaderId, IdentityType = (int)IdentityType.Terminal, Instance = WorldObjectId,
            LowId = 5400, HighId = 5400, Quality = 1, MissionType = (int)MissionRollType.FindItem
        }, new ItemTemplate { Id = 5400, Quality = 1 }, (_, _) => true) { Playfield = dungeon, Position = rig.Leader.Position };
        rig.Registry.Register(item);
        Sneak(rig);
        rig.Leader.Playfield = dungeon;

        Assert.IsTrue(bySelecting ? item.TryFindByTarget(rig.Leader, (_, _) => true) : item.TryPickup(rig.Leader));

        AssertGivenAway(rig);
    }

    static void Sneak(Rig rig)
    {
        rig.Leader.Stats.Set(CharacterStat.Concealment, 300);
        rig.Leader.Motor.RefreshFromStats();
        Assert.IsTrue(rig.Leader.Motor.ApplyAction(MovementAction.SwitchToSneak));
        Assert.AreEqual(MovementState.Sneak, rig.Leader.Motor.State);
        rig.LeaderSession.Sent.Clear();
    }

    static void AssertGivenAway(Rig rig)
    {
        Assert.AreNotEqual(MovementState.Sneak, rig.Leader.Motor.State, "the sneaker is given away");
        Assert.IsTrue(rig.Leader.SkillLocks.IsLocked((int)CharacterStat.Concealment, DateTime.UtcNow), "and cannot hide again at once");
    }

    static void Use(Rig rig, Identity target) => Send(rig, GenericCmdAction.Use, target, null);

    static void Send(Rig rig, GenericCmdAction action, Identity target, Identity? source)
        => new GenericCmdMessageHandler((IInventoryRepository)RuntimeHelpers.GetUninitializedObject(typeof(MySqlInventoryRepository)),
            rig.Service<IItemBuilder>()).Handle(
            new GenericCmdMessage
            {
                Identity = rig.Leader.Identity, User = rig.Leader.Identity, Action = action, Count = 1, Source = source, Target = target
            }, rig.LeaderSession);

    static WorldItem WorldObject(Rig rig, CanFlags can, int delay)
    {
        var item = new WorldItem(new Identity { Type = IdentityType.Terminal, Instance = WorldObjectId }, new ItemTemplate
        {
            Id = 5300,
            Name = "World object",
            Quality = 1,
            Stats = new Dictionary<CharacterStat, int> { [CharacterStat.Can] = (int)can, [CharacterStat.AttackDelay] = delay },
            SpellList = new Dictionary<EventType, List<ItemSpell>>()
        }, 5300, 5300, 1) { Playfield = rig.Playfield, Position = rig.Leader.Position };
        rig.Registry.Register(item);
        // World object uses read the state machine catalog from the GameData root; an empty one has no machines.
        typeof(GameDataStore).GetField("<RootPath>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(
            rig.Service<IGameData>(), Path.Combine(Path.GetTempPath(), "aorebirth-no-gamedata"));
        return item;
    }
}
