namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;

using CharacterStat = ZoneEngine_New.Core.Characters.CharacterStat;
using EquipSlot = ZoneEngine_New.Core.Inventory.EquipSlot;

/// <summary>
/// Bugs 694, 1296 and 1297: an NPC that turned a hand-in down gave the parts back, but the weapon was gone from the
/// player's inventory until the next zone. The client knows a weapon equipped since zoning in only by the object identity
/// it was sent, and deletes a window slot that no entry of KnuBotRejectedItems matches (Gamecode 10128719).
/// Runs against the runtime GameData (AO_REBIRTH_GAMEDATA_PATH) for the item hashes.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class KnubotRefusedWeaponTests
{
    const int WornBlade = 218403;
    const int PowerSupply = 248307;
    const int FirstSlot = 0x40;

    // Takes a Power Supply, a Compression Chamber and a Worn Blade; the tests never bring the chamber.
    const string Script = """
        {
          "Npcs": [ "UIRC" ],
          "Openers": [ { "Say": "hello" } ],
          "Lines": {
            "hello": { "Text": "Hand them over. {opentrade}" },
            "taken": { "Text": "There you go." },
            "refused": { "Text": "This isn't all I need." }
          },
          "Trades": {
            "weapon": {
              "Items": [ { "Hash": "PRSY" }, { "Hash": "CMCM" }, { "Hash": "KESW" } ],
              "Goto": "taken"
            }
          },
          "TradeRefused": "refused"
        }
        """;

    [TestMethod]
    [DataRow(false, DisplayName = "never equipped since zoning in")]
    [DataRow(true, DisplayName = "equipped and taken off since zoning in")]
    public void ARefusedWeaponComesBackOnTheClient(bool equipped)
    {
        using var run = new Run();
        Item part = run.Carry(FirstSlot, PowerSupply, 910001, IdentityType.None);
        Item blade = run.Carry(FirstSlot + 1, WornBlade, 910002, IdentityType.WeaponInstance);
        if (equipped)
            run.EquipAndTakeOff(blade, FirstSlot + 1);

        run.HandIn(FirstSlot, FirstSlot + 1);

        Assert.AreEqual(2, run.Rig.Player.Inventory.Inventory.Content.Count, "The server gives both back.");
        CollectionAssert.AreEquivalent(new[] { part, blade }, run.ClientReturned(part, blade), "The client keeps both.");
        Assert.AreEqual(string.Empty, run.Rig.Log.Problems);
    }

    /// <summary>Two blades of one kind, one of them equipped before: each window slot finds its own entry.</summary>
    [TestMethod]
    public void TwoWeaponsOfOneKindBothComeBack()
    {
        using var run = new Run();
        Item worn = run.Carry(FirstSlot, WornBlade, 910003, IdentityType.WeaponInstance);
        Item spare = run.Carry(FirstSlot + 1, WornBlade, 910004, IdentityType.WeaponInstance);
        run.EquipAndTakeOff(worn, FirstSlot);

        run.HandIn(FirstSlot, FirstSlot + 1);

        Assert.AreEqual(2, run.Rig.Player.Inventory.Inventory.Content.Count);
        CollectionAssert.AreEquivalent(new[] { worn, spare }, run.ClientReturned(worn, spare));
    }

    /// <summary>
    /// The client's list of slots was sent again (a bag opened again, a zone change), so it knows the weapon by template
    /// once more while the server still remembers the object it sent.
    /// </summary>
    [TestMethod]
    public void AWeaponTheClientKnowsByTemplateAgainComesBack()
    {
        using var run = new Run();
        Item blade = run.Carry(FirstSlot, WornBlade, 910005, IdentityType.WeaponInstance);
        run.EquipAndTakeOff(blade, FirstSlot);
        run.ClientObjects.Clear();

        run.HandIn(FirstSlot);

        CollectionAssert.AreEquivalent(new[] { blade }, run.ClientReturned(blade));
    }

    /// <summary>Temporary and mission items are sent as objects under their own identity, at world entry too.</summary>
    [TestMethod]
    [DataRow(IdentityType.WeaponInstance, false, DisplayName = "a temporary weapon")]
    [DataRow(IdentityType.WeaponInstance, true, DisplayName = "a temporary weapon equipped, then sent again by a zone change")]
    [DataRow(IdentityType.Terminal, false, DisplayName = "a mission item")]
    public void AnItemSentUnderItsOwnIdentityComesBack(IdentityType type, bool equipped)
    {
        using var run = new Run();
        Item item = run.Carry(FirstSlot, WornBlade, 910009, type);
        if (equipped)
            run.EquipAndTakeOff(item, FirstSlot);
        run.ClientObjects[item] = item.Identity;

        run.HandIn(FirstSlot);

        CollectionAssert.AreEquivalent(new[] { item }, run.ClientReturned(item));
    }

    /// <summary>A hand-in the NPC takes lists nothing, so an equipped weapon given away is not kept on the client.</summary>
    [TestMethod]
    public void AWeaponTheNpcTakesIsNotReturned()
    {
        using var run = new Run();
        run.Carry(FirstSlot, PowerSupply, 910006, IdentityType.None);
        run.Carry(FirstSlot + 1, 248334, 910007, IdentityType.None);
        Item blade = run.Carry(FirstSlot + 2, WornBlade, 910008, IdentityType.WeaponInstance);
        run.EquipAndTakeOff(blade, FirstSlot + 2);

        run.HandIn(FirstSlot, FirstSlot + 1, FirstSlot + 2);

        Assert.AreEqual(0, run.Rig.Player.Inventory.Inventory.Content.Count, "The NPC kept all three.");
        Assert.AreEqual(0, run.ClientReturned(blade).Length);
    }

    sealed class Run : IDisposable
    {
        readonly string _folder = Path.Combine(Path.GetTempPath(), "aorebirth-refused-" + Guid.NewGuid().ToString("N"));
        internal readonly KnubotDungeonQuestGateTests.Rig Rig;

        /// <summary>Slots the client knows by object identity only (flags 0x02), by the item in them.</summary>
        internal readonly Dictionary<Item, Identity> ClientObjects = new(ReferenceEqualityComparer.Instance);

        internal Run()
        {
            Directory.CreateDirectory(_folder);
            File.WriteAllText(Path.Combine(_folder, "Refuser.json"), Script);
            Rig = new KnubotDungeonQuestGateTests.Rig(dungeons: false, knubotRoot: _folder);
        }

        internal Item Carry(int slot, int id, int instanceId, IdentityType type)
        {
            var stats = new Dictionary<CharacterStat, int>();
            if (type == IdentityType.WeaponInstance)
            {
                stats[CharacterStat.ItemClass] = (int)ItemClass.Weapon;
                stats[CharacterStat.WeaponMesh] = 9013;
            }

            var item = new Item
            {
                LowId = id, HighId = id, Quality = 1, InstanceId = instanceId, IsPersisted = true,
                Identity = type == IdentityType.None ? Identity.None : new Identity { Type = type, Instance = instanceId },
                Definition = new ItemTemplate { Id = id, Quality = 1, Stats = stats }
            };
            Assert.IsTrue(Rig.Player.Inventory.Inventory.Add(slot, item));
            return item;
        }

        /// <summary>The weapon goes into the right hand, where the owner's client is sent it as an object, and back.</summary>
        internal void EquipAndTakeOff(Item item, int slot)
        {
            Player player = Rig.Player;
            const int hand = (int)WeaponSlots.Righthand;
            int sent = Rig.Session.Sent.Count;
            Rig.OnTick(() =>
            {
                Assert.AreSame(item, player.Inventory.Inventory.Remove(slot));
                Assert.IsTrue(player.Inventory.Equipment.Add(hand, item));
                player.OnEquipmentChanged(new EquipSlot(IdentityType.WeaponPage, hand));
                Assert.AreSame(item, player.Inventory.Equipment.Remove(hand));
                Assert.IsTrue(player.Inventory.Inventory.Add(slot, item));
            });
            ClientObjects[item] = Rig.Session.Sent.Skip(sent).OfType<WeaponItemFullUpdateMessage>().Single().Identity;
        }

        internal void HandIn(params int[] slots)
        {
            Rig.OnTick(() => Assert.IsTrue(Rig.Knubot.TryOpen(Rig.Session, Rig.Npc.Identity)));
            Rig.Settle();
            Rig.OnTick(() =>
            {
                foreach (int slot in slots)
                    Assert.IsTrue(Rig.Knubot.TryTrade(Rig.Session, new KnuBotTradeMessage
                    {
                        Identity = Rig.Player.Identity, Target = Rig.Npc.Identity, Unknown2 = (int)KnuBotTradeAction.Add,
                        Container = new Identity { Type = IdentityType.Inventory, Instance = slot }
                    }));
                Assert.AreEqual(0, Rig.Player.Inventory.Inventory.Content.Count, "Everything is in the window.");
                Assert.IsTrue(Rig.Knubot.TryFinishTrade(Rig.Session, Rig.Npc.Identity, decline: false, credits: 0));
            });
        }

        /// <summary>
        /// What the client takes back out of a window holding <paramref name="window"/>, by its own rules: an object slot
        /// needs an entry with QL -1 and its identity, a template slot one with its ids and QL; an entry serves one slot.
        /// </summary>
        internal Item[] ClientReturned(params Item[] window)
        {
            List<KnuBotRejectedItem> entries = [.. Rig.Session.Sent.OfType<KnuBotRejectedItemsMessage>().Single().Items];
            return window.Where(item =>
            {
                int found = ClientObjects.TryGetValue(item, out Identity known)
                    ? entries.FindIndex(x => x.Quality == -1 && x.LowId == (int)known.Type && x.HighId == known.Instance)
                    : entries.FindIndex(x => x.Quality != -1 && x.LowId == item.LowId && x.HighId == item.HighId && x.Quality == item.Quality);
                if (found >= 0)
                    entries.RemoveAt(found);
                return found >= 0;
            }).ToArray();
        }

        public void Dispose()
        {
            Rig.Dispose();
            Directory.Delete(_folder, true);
        }
    }
}
