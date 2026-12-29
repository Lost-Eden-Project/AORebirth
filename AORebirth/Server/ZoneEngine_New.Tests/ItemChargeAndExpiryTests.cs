#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Trade;

using Vector3 = AORebirth.Core.Vector.Vector3;

namespace ZoneEngine_New.Tests;

/// <summary>
/// rubi-ka.org bug #1011: Battle Prepared Treatment Kit (204270) and Nano Recharge Kit (204267) keep their uses as energy
/// (MaxEnergy 50, flags HasEnergy | UseEmptyDestruct, Can 521 without Consume) and were never used up, so every use was
/// free and the kits stayed tradeable at full count. Bug #1036 / #973: a SpawnItem's TimeExist (seconds) was ignored for
/// an item spawned into an inventory, so the Inner Sanctum Pass (from 207107, "will only exist for one minute"), F-Grid's
/// Data Receptacle, summoned weapons and grid armor never went away. Both are driven through the engine's item use.
/// </summary>
[TestClass]
public sealed class ItemChargeAndExpiryTests
{
    const int CharacterId = 7411;
    const int Placement = 64;
    const int KitId = 204270;
    const int SealedPassId = 207107;
    const int PassId = 207108;
    const int KitFlags = (int)(ItemFlags.HasEnergy | ItemFlags.UseEmptyDestruct);

    [TestMethod]
    public void UsingAnEnergyKitSpendsOneUseOfItsFifty()
    {
        using var rig = new Rig();
        Item kit = rig.AddKit(stackCount: 50, flags: KitFlags);

        Assert.AreEqual(ItemUseStart.Executed, rig.UseSlot(), rig.Log.Problems);

        Assert.AreEqual(49, kit.StackCount, "one use is spent");
        Assert.AreSame(kit, rig.Player.Inventory.Inventory.Content[Placement]);
        Assert.IsTrue(rig.Player.Inventory.HasDirtyEntries, "the spent use is stored, so a relog does not refill it");
        Assert.IsTrue(kit.DestroysOnUse, "a kit that spends uses is not usable from a wear slot");
    }

    [TestMethod]
    public void TheLastUseOfAnEnergyKitDestroysItAndItCannotBeUsedAgain()
    {
        using var rig = new Rig();
        rig.AddKit(stackCount: 1, flags: KitFlags);

        Assert.AreEqual(ItemUseStart.Executed, rig.UseSlot(), rig.Log.Problems);

        Assert.IsFalse(rig.Player.Inventory.Inventory.Content.ContainsKey(Placement), "the empty kit is destroyed");
        Assert.IsTrue(rig.Session.Bodies.OfType<CharacterActionMessage>()
            .Any(action => action.Action == CharacterActionType.DeleteItem && action.Target.Instance == Placement));
        Assert.IsNull(rig.UseSlot(), "nothing is left to use");
    }

    /// <summary>
    /// Team request 222: Weak Coil of Health 218351 and the like (MaxEnergy above 0, no Consume or UseEmptyDestruct flag)
    /// never ran down on the server, while the client counted the slot down on every use.
    /// </summary>
    [TestMethod]
    [DataRow(0, DisplayName = "no energy flag")]
    [DataRow((int)ItemFlags.HasEnergy, DisplayName = "HasEnergy without UseEmptyDestruct")]
    public void AnItemWithMaxEnergySpendsAUseWhateverItsFlagsAndTheClientIsNotToldUntilTheLast(int flags)
    {
        using var rig = new Rig();
        Item coil = rig.AddKit(stackCount: 2, flags);

        Assert.AreEqual(ItemUseStart.Executed, rig.UseSlot(), rig.Log.Problems);
        Assert.AreEqual(1, coil.StackCount);
        Assert.IsTrue(rig.Player.Inventory.HasDirtyEntries, "the spent use is stored, so a relog does not refill it");
        Assert.IsFalse(Deletes(rig), "the client counted that use down itself");

        Assert.AreEqual(ItemUseStart.Executed, rig.UseSlot(), rig.Log.Problems);
        Assert.IsFalse(rig.Player.Inventory.Inventory.Content.ContainsKey(Placement), "the last use takes the item");
        Assert.IsTrue(Deletes(rig));
        Assert.IsNull(rig.UseSlot());

        static bool Deletes(Rig rig) => rig.Session.Bodies.OfType<CharacterActionMessage>()
            .Any(action => action.Action == CharacterActionType.DeleteItem);
    }

    [TestMethod]
    [DataRow((int)ItemClass.Weapon, 50, DisplayName = "a weapon's clip is not its uses")]
    [DataRow(0, 0, DisplayName = "no MaxEnergy")]
    public void AnItemWithoutUsesToSpendKeepsItsCount(int itemClass, int maxEnergy)
    {
        using var rig = new Rig();
        Item item = rig.AddKit(stackCount: 5, flags: (int)ItemFlags.HasEnergy);
        item.Definition.Stats[CharacterStat.ItemClass] = itemClass;
        item.Definition.Stats[CharacterStat.MaxEnergy] = maxEnergy;

        Assert.AreEqual(ItemUseStart.Executed, rig.UseSlot(), rig.Log.Problems);

        Assert.AreEqual(5, item.StackCount);
    }

    /// <summary>
    /// Team request 221: the client was never told how long a temporary item lasts. It gets the item's own update with the
    /// time left (stat 8, hundredths of a second) instead of AddTemplate: adding both would show the pass twice.
    /// </summary>
    [TestMethod]
    public void ATemporaryItemIsGivenWithItsTimeLeft()
    {
        using var rig = new Rig();
        rig.AddSealedPass(timeExist: 60, spawned: IdentityType.Terminal);

        Assert.AreEqual(ItemUseStart.Executed, rig.UseSlot(), rig.Log.Problems);

        Item pass = rig.Carried().Single(item => item.LowId == PassId);
        SimpleItemFullUpdateMessage update = rig.Session.Bodies.OfType<SimpleItemFullUpdateMessage>().Single();
        Assert.AreEqual(pass.Identity, update.Identity);
        Assert.AreEqual(rig.Player.Identity.Instance, update.OwnerInstance);
        Assert.AreEqual((short)0x016F, update.Unknown2, "the client's own first free inventory slot");
        CollectionAssert.AreEqual(new[] { 0, 23, 701, 702, 703, 412, 8 }, update.Stats.Select(stat => (int)stat.Value1).ToArray());
        Assert.IsTrue(TimeLeft(update.Stats) is > 5800 and <= 6000, "sixty seconds in hundredths: " + TimeLeft(update.Stats));
        Assert.IsFalse(rig.Session.Bodies.OfType<AddTemplateMessage>().Any(), "not added a second time");
    }

    [TestMethod]
    public void ALastingItemIsStillGivenWithAddTemplate()
    {
        using var rig = new Rig();
        rig.AddSealedPass(timeExist: 0, spawned: IdentityType.Terminal);

        Assert.AreEqual(ItemUseStart.Executed, rig.UseSlot(), rig.Log.Problems);

        Assert.AreEqual(1, rig.Session.Bodies.OfType<AddTemplateMessage>().Count());
        Assert.IsFalse(rig.Session.Bodies.OfType<SimpleItemFullUpdateMessage>().Any());
    }

    [TestMethod]
    public void ATemporaryItemLandingInOverflowComesWithItsTimeAndIsShownOnce()
    {
        using var rig = new Rig();
        rig.AddSealedPass(timeExist: 60, spawned: IdentityType.Terminal);
        rig.FillInventory();

        Assert.AreEqual(ItemUseStart.Executed, rig.UseSlot(), rig.Log.Problems);

        Item pass = rig.Player.Inventory.Overflow.Content.Values.Single();
        List<MessageBody> sent = rig.Session.Bodies;
        SimpleItemFullUpdateMessage update = sent.OfType<SimpleItemFullUpdateMessage>().Single();
        Assert.AreEqual((short)0x716F, update.Unknown2, "retail's overflow bytes");
        InventoryUpdateMessage window = sent.OfType<InventoryUpdateMessage>().Single();
        Assert.IsTrue(sent.IndexOf(update) < sent.IndexOf(window), "the window's slot names an item the client then holds");
        Assert.AreEqual(pass.Identity, window.Items.Single().Identity);
        Assert.AreEqual(0x02, window.Items.Single().Flags & 0x03, "bound to that item");
        Assert.IsFalse(sent.OfType<TemplateActionMessage>().Any(message => message.Action == TemplateActionType.Overflow));
    }

    /// <summary>The window is sent again by /overflow and by anything else landing there; a repeated weapon crashed the client.</summary>
    [TestMethod]
    public void ATemporaryWeaponInOverflowIsAnnouncedOncePerWorldEntry()
    {
        using var rig = new Rig();
        rig.Temporary(rig.Player.Inventory.Overflow, 0, 650406, IdentityType.WeaponInstance, weapon: true, TimeSpan.FromHours(2));
        int Weapons() => rig.Session.Bodies.OfType<WeaponItemFullUpdateMessage>().Count();

        OverflowGrants.SendWindow(rig.Player);
        OverflowGrants.SendWindow(rig.Player);
        Assert.AreEqual(1, Weapons());
        Assert.AreEqual(2, rig.Session.Bodies.OfType<InventoryUpdateMessage>().Count());

        TemporaryItems.SendBeforeFullCharacter(rig.Player);
        Assert.AreEqual(1, Weapons(), "the overflow window brings its own");
        OverflowGrants.SendWindow(rig.Player);
        Assert.AreEqual(2, Weapons(), "a client that zoned holds none of them");
    }

    [TestMethod]
    public void EnteringAPlayfieldTellsEachTemporaryItemsSlotAndTheTimeLeftThen()
    {
        using var rig = new Rig();
        Item pass = rig.Temporary(rig.Player.Inventory.Inventory, 0x57, 650401, IdentityType.Terminal, weapon: false, TimeSpan.FromSeconds(16));
        Item armor = rig.Temporary(rig.Player.Inventory.Armor, 0x12, 650402, (IdentityType)0xC74E, weapon: false, TimeSpan.FromHours(6));
        Item staff = rig.Temporary(rig.Player.Inventory.Inventory, 0x58, 650403, IdentityType.WeaponInstance, weapon: true, TimeSpan.FromHours(2));
        Item lasting = rig.Temporary(rig.Player.Inventory.Inventory, 0x59, 650404, IdentityType.Terminal, weapon: false, null);

        TemporaryItems.SendBeforeFullCharacter(rig.Player);

        SimpleItemFullUpdateMessage[] items = rig.Session.Bodies.OfType<SimpleItemFullUpdateMessage>().ToArray();
        Assert.AreEqual(2, items.Length, "the lasting item is not announced");
        SimpleItemFullUpdateMessage passUpdate = items.Single(update => update.Identity == pass.Identity);
        Assert.AreEqual((short)0x0157, passUpdate.Unknown2);
        Assert.IsTrue(TimeLeft(passUpdate.Stats) is > 1400 and <= 1600);
        Assert.AreEqual((short)0x0112, items.Single(update => update.Identity == armor.Identity).Unknown2);
        WeaponItemFullUpdateMessage weapon = rig.Session.Bodies.OfType<WeaponItemFullUpdateMessage>().Single();
        Assert.AreEqual(staff.Identity, weapon.Identity);
        Assert.AreEqual(0x58, weapon.CurrBodyLocation);
        Assert.IsTrue(TimeLeft(weapon.Stats) is > 719000 and <= 720000);

        // FullCharacter names each under the identity it was announced by, bound to it; the lasting item as before.
        InventorySlot[] slots = rig.Player.Inventory.BuildInventorySlots().ToArray();
        foreach (Item item in new[] { pass, armor, staff })
            Assert.AreEqual(0x02, slots.Single(slot => slot.Identity == item.Identity).Flags & 0x03);
        Assert.AreEqual(0, slots.Single(slot => slot.Identity == lasting.Identity).Flags & 0x02);
    }

    [TestMethod]
    public void AWornTemporaryWeaponCarriesItsTimeAndIsAnnouncedOnce()
    {
        using var rig = new Rig();
        Item staff = rig.Temporary(rig.Player.Inventory.Equipment, (int)WeaponSlots.Righthand, 650405, IdentityType.WeaponInstance,
            weapon: true, TimeSpan.FromHours(2));

        TemporaryItems.SendBeforeFullCharacter(rig.Player);
        Assert.IsFalse(rig.Session.Bodies.OfType<WeaponItemFullUpdateMessage>().Any(), "the hand weapon has its own message");

        WeaponItemFullUpdateMessage worn = rig.Player.BuildWeaponInstanceMessages().Single();
        Assert.AreEqual(staff.Identity, worn.Identity);
        Assert.IsTrue(TimeLeft(worn.Stats) is > 719000 and <= 720000);
        Assert.AreEqual(0x02, rig.Player.Inventory.BuildInventorySlots().Single(slot => slot.Identity == staff.Identity).Flags & 0x03);
    }

    static int TimeLeft(GameTuple<Stat, int>[] stats) => stats.Single(stat => (int)stat.Value1 == 8).Value2;

    [TestMethod]
    public void BreakingTheSealGivesAPassThatLastsOneMinute()
    {
        using var rig = new Rig();
        rig.AddSealedPass(timeExist: 60);
        DateTime before = DateTime.UtcNow;

        Assert.AreEqual(ItemUseStart.Executed, rig.UseSlot(), rig.Log.Problems);

        Item pass = rig.Carried().Single(item => item.LowId == PassId);
        Assert.IsNotNull(pass.ExpiresAtUtc, "the pass is temporary");
        Assert.IsTrue(pass.ExpiresAtUtc >= before.AddSeconds(60) && pass.ExpiresAtUtc <= DateTime.UtcNow.AddSeconds(60));
        Assert.IsTrue(TradeRules.IsNoDrop(pass), "a temporary item is not sold, mailed or put in a shop");
        Assert.IsFalse(TradeRules.HasNoDropFlag(pass), "another player may take it");
        Assert.AreEqual(pass.ExpiresAtUtc!.Value.Ticks, pass.ToRecord(rig.Player.Inventory.Inventory.Identity, 65, 1).ExpiresAtUtcTicks,
            "the clock is stored with the row");
    }

    [TestMethod]
    public void ASpawnWithoutTimeExistIsALastingItem()
    {
        using var rig = new Rig();
        rig.AddSealedPass(timeExist: 0);

        Assert.AreEqual(ItemUseStart.Executed, rig.UseSlot(), rig.Log.Problems);

        Item pass = rig.Carried().Single(item => item.LowId == PassId);
        Assert.IsNull(pass.ExpiresAtUtc);
        Assert.IsFalse(TradeRules.IsNoDrop(pass));
    }

    [TestMethod]
    public void ThePassGoesWhenItsMinuteIsUpAndItsRowIsRetired()
    {
        using var rig = new Rig();
        rig.AddSealedPass(timeExist: 60);
        Assert.AreEqual(ItemUseStart.Executed, rig.UseSlot(), rig.Log.Problems);
        rig.Flush.HardFlush(rig.Player);
        Item pass = rig.Carried().Single(item => item.LowId == PassId);
        int slot = rig.Player.Inventory.Inventory.Content.Single(entry => ReferenceEquals(entry.Value, pass)).Key;
        Assert.IsTrue(pass.IsPersisted, "fixture: the pass's row is stored");
        rig.Session.Bodies.Clear();

        Assert.AreEqual(0, TemporaryItems.ExpireDue(rig.Player, rig.Actions, DateTime.UtcNow.AddSeconds(30)),
            "half way through its minute the pass stays");
        Assert.AreSame(pass, rig.Player.Inventory.Inventory.Content[slot]);

        rig.Player.NextTemporaryItemCheckUtc = DateTime.MinValue;
        Assert.AreEqual(1, TemporaryItems.ExpireDue(rig.Player, rig.Actions, pass.ExpiresAtUtc!.Value));

        Assert.IsFalse(rig.Player.Inventory.Inventory.Content.ContainsKey(slot), "the pass is gone");
        Assert.IsTrue(rig.Session.Bodies.OfType<CharacterActionMessage>()
            .Any(action => action.Action == CharacterActionType.DeleteItem && action.Target.Instance == slot),
            "the client drops the slot");
        rig.Flush.HardFlush(rig.Player);
        Assert.AreEqual((int)IdentityType.None, rig.Persistence.Rows[pass.InstanceId].ContainerType,
            "the row is retired, so a relog cannot bring the pass back");
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined);
    }

    [TestMethod]
    public void AnExpiredItemIsCheckedAtMostOnceASecond()
    {
        using var rig = new Rig();
        Item kit = rig.AddKit(stackCount: 1, flags: 0);
        kit.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(1);
        DateTime now = DateTime.UtcNow;
        Assert.AreEqual(0, TemporaryItems.ExpireDue(rig.Player, rig.Actions, now));

        kit.ExpiresAtUtc = now;
        Assert.AreEqual(0, TemporaryItems.ExpireDue(rig.Player, rig.Actions, now.AddMilliseconds(500)), "inside the second");
        Assert.AreEqual(1, TemporaryItems.ExpireDue(rig.Player, rig.Actions, now.AddSeconds(1)));
    }

    [TestMethod]
    public void ATemporaryItemNeverJoinsALastingStack()
    {
        var lasting = new Item { LowId = PassId, HighId = PassId, Quality = 1, Definition = new ItemTemplate { Id = PassId } };
        var temporary = new Item
        {
            LowId = PassId, HighId = PassId, Quality = 1, Definition = new ItemTemplate { Id = PassId },
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(1)
        };

        Assert.IsFalse(InventoryStacking.SameStack(lasting, temporary), "joined, it would stop expiring");
        Assert.IsFalse(InventoryStacking.SameStack(temporary, lasting), "joined, the lasting ones would vanish with it");
        Assert.IsTrue(InventoryStacking.SameStack(lasting, new Item { LowId = PassId, HighId = PassId, Quality = 1 }));
    }

    [TestMethod]
    public void TheClockSurvivesARelog()
    {
        var builder = new ItemBuilder(new Templates([(PassId, 1)]), new Logger());
        DateTime expires = new(2026, 12, 13, 20, 0, 0, DateTimeKind.Utc);
        var row = new ItemInstanceRecord
        {
            InstanceId = 9101, ContainerType = (int)IdentityType.Inventory, ContainerInstance = CharacterId, ContainerPlacement = 64,
            LowId = PassId, HighId = PassId, Quality = 1, StackCount = 1, ExpiresAtUtcTicks = expires.Ticks
        };

        Assert.IsTrue(builder.TryFromInstanceRecord(row, out Item loaded));
        Assert.AreEqual(expires, loaded.ExpiresAtUtc);
        Assert.AreEqual(DateTimeKind.Utc, loaded.ExpiresAtUtc!.Value.Kind);

        Assert.IsTrue(builder.TryFromInstanceRecord(new ItemInstanceRecord
        {
            InstanceId = 9102, LowId = PassId, HighId = PassId, Quality = 1, StackCount = 1
        }, out Item lasting));
        Assert.IsNull(lasting.ExpiresAtUtc);
    }

    [TestMethod]
    public void TheClockStopsWhileTheCharacterIsOffline()
    {
        using var rig = new Rig();
        rig.AddSealedPass(timeExist: 60);
        Assert.AreEqual(ItemUseStart.Executed, rig.UseSlot(), rig.Log.Problems);
        rig.Flush.HardFlush(rig.Player);
        Item pass = rig.Carried().Single(item => item.LowId == PassId);
        DateTime deadline = pass.ExpiresAtUtc!.Value;
        Assert.AreEqual(deadline.Ticks, rig.Persistence.Rows[pass.InstanceId].ExpiresAtUtcTicks,
            "while online the row holds the deadline, so a crash never gives time back (and the pass is not stored as lasting)");

        // 20 of its 60 seconds played, then a logout: SpawnService.DespawnPlayer pauses, then makes the final flush.
        TemporaryItems.PauseForLogout(rig.Player, deadline.AddSeconds(-40));
        rig.Flush.HardFlush(rig.Player);
        ItemInstanceRecord row = rig.Persistence.Rows[pass.InstanceId];
        Assert.AreEqual(TimeSpan.FromSeconds(40).Ticks, row.ExpiresAtUtcTicks, "the row stores the 40 seconds the pass has left");
        Assert.AreEqual((int)IdentityType.Inventory, row.ContainerType, "the pass stays where it was");
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined, rig.Log.Problems);

        // However long the character stays away, the next login gives the pass its 40 seconds.
        DateTime before = DateTime.UtcNow;
        Assert.IsTrue(new ItemBuilder(new Templates([(PassId, 1)]), new Logger()).TryFromInstanceRecord(row, out Item loaded));
        Assert.IsTrue(loaded.ExpiresAtUtc >= before.AddSeconds(40) && loaded.ExpiresAtUtc <= DateTime.UtcNow.AddSeconds(40),
            "the clock runs again from the login");
        Assert.IsTrue(loaded.ExpiryResumedFromPause);
    }

    [TestMethod]
    public void ALoginStoresTheNewDeadlineSoAZoneChangeOrCrashGivesNoTimeBack()
    {
        using var rig = new Rig();
        var row = new ItemInstanceRecord
        {
            InstanceId = 9103, ContainerType = (int)IdentityType.Inventory, ContainerInstance = CharacterId, ContainerPlacement = Placement,
            LowId = PassId, HighId = PassId, Quality = 1, StackCount = 1, ExpiresAtUtcTicks = TemporaryItems.StoredPaused(TimeSpan.FromSeconds(40))
        };
        Assert.IsTrue(new ItemBuilder(new Templates([(PassId, 1)]), new Logger()).TryFromInstanceRecord(row, out Item pass));
        Assert.IsTrue(rig.Player.Inventory.Inventory.Add(Placement, pass));
        rig.Persistence.Rows[row.InstanceId] = row;

        Assert.AreEqual(0, TemporaryItems.ExpireDue(rig.Player, rig.Actions, DateTime.UtcNow), "40 seconds left: it stays");
        rig.Flush.HardFlush(rig.Player);

        Assert.AreEqual(pass.ExpiresAtUtc!.Value.Ticks, rig.Persistence.Rows[row.InstanceId].ExpiresAtUtcTicks,
            "the row holds this login's deadline: loading it again does not restart the 40 seconds");
        Assert.IsFalse(pass.ExpiryResumedFromPause, "written once");
        Assert.IsTrue(new ItemBuilder(new Templates([(PassId, 1)]), new Logger())
            .TryFromInstanceRecord(rig.Persistence.Rows[row.InstanceId], out Item reloaded));
        Assert.AreEqual(pass.ExpiresAtUtc, reloaded.ExpiresAtUtc);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined, rig.Log.Problems);
    }

    [TestMethod]
    public void AnItemWhoseTimeRanOutBeforeTheLogoutGoesOnTheFirstCheckAfterLogin()
    {
        using var rig = new Rig();
        Item kit = rig.AddKit(stackCount: 1, flags: 0);
        kit.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-5);

        TemporaryItems.PauseForLogout(rig.Player, DateTime.UtcNow);
        rig.Flush.HardFlush(rig.Player);
        ItemInstanceRecord row = rig.Persistence.Rows[kit.InstanceId];
        Assert.AreEqual(1L, row.ExpiresAtUtcTicks, "no time left is stored as the least there is, never as lasting");

        Assert.IsTrue(new ItemBuilder(new Templates([(KitId, 46)]), new Logger()).TryFromInstanceRecord(row, out Item loaded));
        Assert.IsTrue(loaded.HasExpired(DateTime.UtcNow.AddSeconds(1)));
    }

    [TestMethod]
    public void TheTimeLeftAtLogoutRidesOnAQueuedInsert()
    {
        var items = new Items();
        var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = CharacterId }, new Logger(), items);
        player.Inventory.Apply(new CharacterHydrationResult(), CharacterId, items);
        var pass = new Item
        {
            LowId = PassId, HighId = PassId, Quality = 1, Definition = new ItemTemplate { Id = PassId },
            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(60)
        };
        pass.AssignInstanceId(9104);
        Assert.IsTrue(player.Inventory.Inventory.Add(Placement, pass));

        // A queued transaction inserts the pass with its deadline; the logout happens before that transaction runs.
        var set = new InventoryWriteSet();
        set.Place(pass, hadRow: false, player.Inventory.Inventory.Identity, Placement, 1, planSequence: 0);
        pass.IsPersisted = true;
        TemporaryItems.PauseForLogout(player, pass.ExpiresAtUtc!.Value.AddSeconds(-25));
        set.Fold(player.Inventory.TakeDirty(), []);

        ItemInstanceRecord insert = set.Inserts.Single();
        Assert.AreEqual(TimeSpan.FromSeconds(25).Ticks, insert.ExpiresAtUtcTicks, "the insert stores the time left, not the deadline");
        Assert.AreEqual(Placement, insert.ContainerPlacement);
    }

    /// <summary>
    /// EXPLOIT: equipping armor out of a bag over a worn temporary item swapped the temporary one into the bag, where its
    /// time never ran out. A bag takes no temporary item, whichever way it would get there.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ASwapDoesNotPutAWornTemporaryItemIntoABag(bool temporary)
    {
        using var rig = new Rig();
        Container bag = rig.Bag();
        int slot = rig.Player.Inventory.Armor.Offset;
        Item worn = rig.Armor(rig.Player.Inventory.Armor, slot, 650301);
        Item bagged = rig.Armor(bag, 0, 650302);
        if (temporary)
            worn.ExpiresAtUtc = DateTime.UtcNow.AddDays(7);

        rig.Move(rig.InBag(0), slot);
        rig.Moves.Tick(rig.Player.Playfield!, 5);
        rig.Flush.HardFlush(rig.Player);

        Assert.AreSame(temporary ? worn : bagged, rig.Player.Inventory.Armor.Content[slot]);
        Assert.AreSame(temporary ? bagged : worn, bag.Content[0], "an ordinary worn item still swaps into the bag");
        Assert.IsFalse(worn.Locked || bagged.Locked);
        Assert.AreEqual((int)(temporary ? IdentityType.ArmorPage : IdentityType.Container), rig.Persistence.Rows[worn.InstanceId].ContainerType);
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined, rig.Log.Problems);
    }

    /// <summary>One swapped into a bag before that was refused runs out where it is, and cannot be used past its time.</summary>
    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public void ATemporaryItemAlreadyInABagRunsOutThere(bool opened, bool banked)
    {
        using var rig = new Rig();
        Container bag = rig.Bag(hydrated: false);
        rig.StoredInBag = [new ItemInstanceRecord
        {
            InstanceId = 650401, ContainerType = (int)IdentityType.Container, ContainerInstance = bag.Identity.Instance, ContainerPlacement = 3,
            LowId = PassId, HighId = PassId, Quality = 1, StackCount = 1, ExpiresAtUtcTicks = DateTime.UtcNow.AddMinutes(-1).Ticks
        }];
        rig.Persistence.Rows[650401] = rig.StoredInBag[0];
        rig.Player.Inventory.HydrateBackpack(bag, rig.Repository, new ItemBuilder(new Templates([(PassId, 1)]), new Logger()));
        Assert.IsTrue(bag.Content.ContainsKey(3), "fixture: the row loaded");

        Assert.IsFalse(rig.Player.Inventory.TryGetUseItem(rig.InBag(3), out _), "it cannot be used past its time");
        if (!opened)
        {
            // Zoned since: the client has not opened it here.
            bag.InventoryHandle = 0;
            bag.IsOpen = false;
        }
        if (banked)
        {
            Item stored = rig.Player.Inventory.Inventory.Content[Placement];
            rig.Player.Inventory.Inventory.Content.Remove(Placement);
            rig.Player.Inventory.Bank.IsHydrated = true;
            Assert.IsTrue(rig.Player.Inventory.Bank.Add(0, stored));
            rig.Persistence.Rows[stored.InstanceId] = stored.ToRecord(rig.Player.Inventory.Bank.Identity, 0, 1);
        }
        Assert.AreEqual(1, TemporaryItems.ExpireDue(rig.Player, rig.Actions, DateTime.UtcNow));

        Assert.IsFalse(bag.Content.ContainsKey(3));
        rig.Flush.HardFlush(rig.Player);
        Assert.AreEqual((int)IdentityType.None, rig.Persistence.Rows[650401].ContainerType, "and a relog does not bring it back");
        Assert.IsFalse(rig.Player.IsPersistenceQuarantined, rig.Log.Problems);
    }

    /// <summary>
    /// A bag that had held a temporary item changes hands: the giver stops watching it. Its page is the receiver's now, and
    /// looking into it from the giver's tick or logout while the receiver's changes it would throw and lose the giver's save.
    /// </summary>
    [TestMethod]
    public void ABagGivenAwayIsNoLongerWatchedForTemporaryItems()
    {
        using var rig = new Rig();
        Container bag = rig.Bag(hydrated: false);
        rig.StoredInBag = [new ItemInstanceRecord
        {
            InstanceId = 650402, ContainerType = (int)IdentityType.Container, ContainerInstance = bag.Identity.Instance, ContainerPlacement = 3,
            LowId = PassId, HighId = PassId, Quality = 1, StackCount = 1, ExpiresAtUtcTicks = DateTime.UtcNow.AddMinutes(-1).Ticks
        }];
        rig.Persistence.Rows[650402] = rig.StoredInBag[0];
        rig.Player.Inventory.HydrateBackpack(bag, rig.Repository, new ItemBuilder(new Templates([(PassId, 1)]), new Logger()));
        Assert.AreEqual(1, TemporaryItems.ExpireDue(rig.Player, rig.Actions, DateTime.UtcNow));
        Assert.AreEqual(1, rig.Player.Inventory.BagsLoadedWithTemporaryItems.Count, "fixture: the bag is watched");

        using var receiver = new Rig();
        rig.Player.Inventory.HandOverBackpackPage(bag.Identity, receiver.Player.Inventory, bag.LinkedItem!, Slot);

        Assert.AreEqual(0, rig.Player.Inventory.BagsLoadedWithTemporaryItems.Count);
        Assert.IsTrue(receiver.Player.Inventory.TryGetBackpackPage(bag.Identity, out Container held));
        Assert.AreSame(bag, held);
    }

    static Identity Slot => new() { Type = IdentityType.Inventory, Instance = Placement };

    sealed class Rig : IDisposable
    {
        internal readonly Player Player;
        internal readonly Logger Log = new();
        internal readonly Session Session = new();
        internal readonly Persistence Persistence = new();
        internal readonly ItemUseService Uses;
        internal readonly InventoryFlushService Flush;
        internal readonly InventoryActionService Actions;
        internal readonly InventoryMoveService Moves;
        internal ItemInstanceRecord[] StoredInBag = [];
        internal readonly IInventoryRepository Repository;
        const int BagHandle = 5;

        /// <summary>A carried bag the client knows by <see cref="BagHandle"/>.</summary>
        internal Container Bag(bool hydrated = true)
        {
            var identity = new Identity { Type = IdentityType.Container, Instance = 650300 };
            var bag = new Item
            {
                LowId = 99228, HighId = 99228, Quality = 1, StackCount = 1, InstanceId = 650300, Identity = identity, IsPersisted = true,
                Definition = new ItemTemplate { Id = 99228 }
            };
            Assert.IsTrue(Player.Inventory.Inventory.Add(Placement, bag));
            Persistence.Rows[650300] = bag.ToRecord(Player.Inventory.Inventory.Identity, Placement, 1);
            Container page = Player.Inventory.GetOrCreateBackpackPage(bag, identity, Slot);
            page.IsHydrated = hydrated;
            page.IsOpen = true;
            page.InventoryHandle = BagHandle;
            Player.Inventory.RegisterBackpackHandle(BagHandle, identity);
            return page;
        }

        internal Identity InBag(int slot) => new() { Type = IdentityType.Backpack, Instance = BagHandle << 16 | slot };

        internal Item Armor(Container page, int slot, int instanceId)
        {
            var item = new Item
            {
                LowId = instanceId, HighId = instanceId, Quality = 1, StackCount = 1,
                Definition = new ItemTemplate
                {
                    Id = instanceId, Quality = 1,
                    Stats = new Dictionary<CharacterStat, int>
                    {
                        [CharacterStat.ItemClass] = (int)ItemClass.Armor, [CharacterStat.Slot] = 1 << 1, [CharacterStat.EquipDelay] = 50
                    }
                }
            };
            item.AssignInstanceId(instanceId);
            item.IsPersisted = true;
            Assert.IsTrue(page.Add(slot, item));
            Persistence.Rows[instanceId] = item.ToRecord(page.Identity, slot, 1);
            return item;
        }

        internal void Move(Identity source, int slot)
            => Moves.Handle(Player, new ClientMoveItemToInventory { Identity = Player.Identity, SourceContainer = source, Slot = slot });

        readonly Playfield _world = Blank<Playfield>();
        readonly ServiceProvider _services;
        readonly Items _items = new();

        /// <summary>Every inventory slot taken but none new to fill.</summary>
        internal void FillInventory()
        {
            for (int slot; (slot = Player.Inventory.Inventory.FindFreeSlot()) >= 0;)
                Assert.IsTrue(Player.Inventory.Inventory.Add(slot, new Item
                {
                    LowId = 990000 + slot, HighId = 990000 + slot, Quality = 1, StackCount = 1, Definition = new ItemTemplate { Id = 990000 + slot }
                }));
        }

        /// <summary>An item in <paramref name="slot"/> that lasts <paramref name="left"/> more, or for good when null.</summary>
        internal Item Temporary(Container page, int slot, int instanceId, IdentityType type, bool weapon, TimeSpan? left)
        {
            var item = new Item
            {
                LowId = instanceId, HighId = instanceId, Quality = 1, StackCount = 1,
                Definition = new ItemTemplate
                {
                    Id = instanceId, Quality = 1, DynelType = (int)type,
                    Stats = new Dictionary<CharacterStat, int>
                    {
                        [CharacterStat.ItemClass] = weapon ? (int)ItemClass.Weapon : 0, [CharacterStat.WeaponMesh] = weapon ? 5 : 0
                    }
                }
            };
            item.AssignInstanceId(instanceId);
            item.ExpiresAtUtc = left is TimeSpan time ? DateTime.UtcNow + time : null;
            Assert.IsTrue(page.Add(slot, item));
            return item;
        }

        internal Rig()
        {
            Items items = _items;
            var catalog = new Templates([(PassId, 1)]);
            IGameData data = HashData(HashItemCatalog.Parse("""{ "IEST": { "Templates": [207108] } }"""));

            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = CharacterId }, Log, items) { FirstName = "Temp" };
            Player.Inventory.Apply(new CharacterHydrationResult(), CharacterId, items);
            Player.Stats.Set(CharacterStat.Level, 200);
            Player.Stats.Set(CharacterStat.Health, 100);
            Player.Stats.Set(CharacterStat.MaxHealth, 100);
            Player.EnterOnline(Session);

            var registry = new DynelRegistry();
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 4582 });
            Set(_world, "_tickSync", new Lock());
            Set(_world, "_lifecycleSync", new Lock());
            Set(_world, "_dynelRegistry", registry);
            Set(_world, "_logger", Log);
            Player.Playfield = _world;
            Player.Position = new Vector3(100f, 10f, 100f);
            registry.Register(Player);

            Flush = new InventoryFlushService(id => id == CharacterId ? Player : null, () => [Player], Persistence, Log);
            Actions = new InventoryActionService(Persistence, Flush, new Ids(), Log);
            var moves = Moves = new InventoryMoveService(Log, Flush, Actions);
            Repository = Fake<IInventoryRepository>((method, _) => method.Name == nameof(IInventoryRepository.GetContainerItems)
                ? (IReadOnlyList<ItemInstanceRecord>)StoredInBag : throw new AssertFailedException("Unexpected call " + method.Name));
            Uses = new ItemUseService(_world, Log, moves, Fake<IInventoryRepository>(), items);
            _services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton(new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(4582, null))
                .AddSingleton(Flush)
                .AddSingleton(Actions)
                .AddSingleton(moves)
                .AddSingleton(Uses)
                .AddSingleton(data)
                .AddSingleton<IItemTemplateCatalog>(catalog)
                .AddSingleton(new HashItemMinter(data, catalog, items))
                .BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);
        }

        /// <summary>A kit as items.dat has 204270: Can Carry | Use | Stackable (no Consume), its uses as its count, OnUse a harmless SetFlag.</summary>
        internal Item AddKit(int stackCount, int flags)
        {
            var template = new ItemTemplate
            {
                Id = KitId,
                Name = "Battle Prepared Treatment Kit",
                Quality = 46,
                Flags = flags,
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.Can] = (int)(CanFlags.Carry | CanFlags.Use | CanFlags.Stackable),
                    [CharacterStat.Flags] = flags,
                    [CharacterStat.MaxEnergy] = 50
                },
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnUse] =
                    [
                        new ItemSpell
                        {
                            FunctionType = (int)FunctionType.SetFlag, Target = (int)ItemTarget.User,
                            Arguments = [(int)(CharacterStat)80, 0]
                        }
                    ]
                }
            };
            return Place(new Item { LowId = KitId, HighId = KitId, Quality = 46, StackCount = stackCount, Definition = template }, 650101);
        }

        /// <summary>Sealed Inner Sanctum Pass 207107: OnUse SpawnItem IEST, QL 1, min 0, TimeExist, Flags 1 (into the inventory), then DestroyItem.</summary>
        internal Item AddSealedPass(int timeExist, IdentityType spawned = IdentityType.None)
        {
            _items.DynelType = (int)spawned;
            var template = new ItemTemplate
            {
                Id = SealedPassId,
                Name = "Sealed Inner Sanctum Pass",
                Quality = 1,
                Stats = new Dictionary<CharacterStat, int> { [CharacterStat.Can] = (int)(CanFlags.Carry | CanFlags.Use) },
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnUse] =
                    [
                        new ItemSpell
                        {
                            FunctionType = (int)FunctionType.SpawnItem, Target = (int)ItemTarget.User,
                            Arguments = ["IEST", 1, 0, timeExist, 1, 0, 0, 0]
                        },
                        new ItemSpell { FunctionType = (int)FunctionType.DestroyItem, Target = (int)ItemTarget.User, Arguments = [] }
                    ]
                }
            };
            return Place(new Item { LowId = SealedPassId, HighId = SealedPassId, Quality = 1, StackCount = 1, Definition = template }, 650201);
        }

        Item Place(Item item, int instanceId)
        {
            item.AssignInstanceId(instanceId);
            item.IsPersisted = true;
            Assert.IsTrue(Player.Inventory.Inventory.Add(Placement, item));
            Persistence.Rows[instanceId] = item.ToRecord(Player.Inventory.Inventory.Identity, Placement, item.StackCount);
            return item;
        }

        /// <summary>A client Use on the slot, looked up there first as GenericCmdMessageHandler does; null when the slot is empty.</summary>
        internal ItemUseStart? UseSlot()
            => Player.Inventory.TryGetUseItem(Slot, out Item item) ? Uses.TryBegin(Player, Slot, item) : null;

        internal IEnumerable<Item> Carried()
            => Player.Inventory.Inventory.Content.Values.Concat(Player.Inventory.Overflow.Content.Values);

        public void Dispose()
        {
            Flush.Dispose();
            _services.Dispose();
        }
    }

    /// <summary>The hash part of <see cref="IGameData"/>, served from <paramref name="catalog"/>; anything else fails the test.</summary>
    static IGameData HashData(HashItemCatalog catalog) => Fake<IGameData>((method, args) =>
    {
        switch (method.Name)
        {
            case nameof(IGameData.IsSpawnAllItemHash):
            case nameof(IGameData.TryGetXpLevel):
                return false;
            case nameof(IGameData.CanResolveItemHash):
                return catalog.CanResolveItem((string)args![0]!);
            case nameof(IGameData.CollectHashLeafInstances):
                catalog.CollectLeafInstances((string)args![0]!, (List<HashInstance>)args[1]!);
                return null;
            case nameof(IGameData.CollectHashSpawns):
                catalog.CollectSpawns((string)args![0]!, (List<HashInstance>)args[1]!);
                return null;
            case nameof(IGameData.TryResolveHashInstance):
            {
                bool found = catalog.TryResolveInstance((string)args![0]!, out HashInstance instance);
                args[1] = instance;
                return found;
            }
            default:
                throw new AssertFailedException("Unexpected IGameData call " + method.Name);
        }
    });

    internal sealed class Logger : IZoneLogger
    {
        readonly object _sync = new();
        string _problems = string.Empty;

        internal string Problems { get { lock (_sync) return _problems; } }

        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { lock (_sync) _problems += "WARN " + message + Environment.NewLine; }
        public void Error(string message) { lock (_sync) _problems += "ERROR " + message + Environment.NewLine; }
        public void Error(Exception exception, string message) { lock (_sync) _problems += "ERROR " + message + " " + exception + Environment.NewLine; }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    internal sealed class Session : IZoneSession
    {
        internal readonly List<MessageBody> Bodies = new();
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Bodies.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Bodies.Add(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    /// <summary>Item rows as storage holds them, written by the flush and by queued inventory transactions.</summary>
    internal sealed class Persistence : ICharacterCoalesceCommit, IInventoryMutationPersistence
    {
        internal readonly Dictionary<int, ItemInstanceRecord> Rows = new();

        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks)
        {
            foreach (ItemInstanceRecord row in inserts)
                Rows[row.InstanceId] = row;
            foreach (ItemLocationUpdate update in updates)
                Move(update.InstanceId, update.ContainerType, update.ContainerInstance, update.ContainerPlacement, update.StackCount,
                    update.ExpiresAtUtcTicks);
        }

        public void Persist(InventoryMutationBatch batch)
        {
            foreach (ItemInstanceRecord row in batch.Inserts)
                Rows[row.InstanceId] = row;
            foreach (ItemLocationUpdate location in batch.Locations)
                Move(location.InstanceId, location.ContainerType, location.ContainerInstance, location.ContainerPlacement, null,
                    location.ExpiresAtUtcTicks);
            foreach (var stack in batch.Stacks)
            {
                ItemInstanceRecord row = Rows[stack.InstanceId];
                Move(stack.InstanceId, row.ContainerType, row.ContainerInstance, row.ContainerPlacement, stack.FinalCount);
            }
        }

        void Move(int id, int type, int owner, int placement, int? count, long? expires = null)
        {
            ItemInstanceRecord row = Rows[id];
            Rows[id] = new ItemInstanceRecord
            {
                InstanceId = id, ContainerType = type, ContainerInstance = owner, ContainerPlacement = placement,
                ItemType = row.ItemType, LowId = row.LowId, HighId = row.HighId, Quality = row.Quality,
                StackCount = count ?? row.StackCount, Source = row.Source, ExpiresAtUtcTicks = expires ?? row.ExpiresAtUtcTicks
            };
        }
    }

    sealed class Items : IItemBuilder
    {
        int _next = 700000;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(++_next);
            return item;
        }

        internal int DynelType;

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality, DynelType = DynelType };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Templates((int Id, int Quality)[] templates) : IItemTemplateCatalog
    {
        readonly Dictionary<int, ItemTemplate> _byId = templates.ToDictionary(t => t.Id, t => new ItemTemplate { Id = t.Id, Quality = t.Quality });

        public bool TryGet(int aoid, out ItemTemplate template) => _byId.TryGetValue(aoid, out template!);

        public ItemTemplate Require(int aoid) => _byId[aoid];
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 800000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }

    /// <summary>An interface stub: every call goes to <see cref="Handler"/>, or fails the test when there is none.</summary>
    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler != null ? Handler(targetMethod!, args) : throw new AssertFailedException("Unexpected call " + targetMethod!.Name);
    }

    static T Fake<T>(Func<MethodInfo, object?[]?, object?>? handler = null) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

    static FieldInfo Field(Type type, string name)
    {
        for (Type? at = type; at != null; at = at.BaseType)
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is FieldInfo field)
                return field;
        throw new MissingFieldException(type.Name, name);
    }
}
