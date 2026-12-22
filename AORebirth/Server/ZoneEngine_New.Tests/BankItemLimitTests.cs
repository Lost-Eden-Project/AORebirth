namespace ZoneEngine_New.Tests
{
    using System.Linq;
    using AORebirth.Enums;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>
    /// The stock client's bank holds 102 items and shows the count as n/102. The server let a bank take 104, so a
    /// player's 103rd deposit went in and the client showed 103/102. Deposits stop at 102; a bank already over it from
    /// the old limit keeps and shows every item, gives them back, and takes nothing new until it is under 102 again.
    /// </summary>
    [TestClass]
    public sealed class BankItemLimitTests
    {
        const int PlayerId = 111;

        [TestMethod]
        public void DepositStopsAtTheClientsBankLimitAndTheItemStaysInTheInventory()
        {
            using var w = new InventoryBagDeleteGuardTests.World();
            Container bank = Bank(w, items: PlayerInventory.BankCapacity - 1);
            var moves = new InventoryMoveService(new StubLogger(), w.Flush, w.Actions);

            Item first = w.Add(5001, 1, slot: 64);
            Deposit(w, moves, 64);
            Assert.AreEqual(PlayerInventory.BankCapacity, bank.Content.Count);
            Assert.IsTrue(bank.Content.Values.Contains(first));
            Assert.IsFalse(w.Player.Inventory.Inventory.Content.ContainsKey(64));
            w.Player.Inventory.TakeDirty();

            Item second = w.Add(5002, 1, slot: 65);
            Deposit(w, moves, 65);
            Assert.AreEqual(PlayerInventory.BankCapacity, bank.Content.Count, "the 103rd item must not go in");
            Assert.AreSame(second, w.Player.Inventory.Inventory.Content[65]);
            Assert.IsFalse(w.Player.Inventory.HasDirtyEntries);
        }

        [TestMethod]
        public void BankOverTheLimitFromTheOldCapKeepsEveryItemAndTakesNothingUntilItIsUnder()
        {
            using var w = new InventoryBagDeleteGuardTests.World();
            // 103 items in slots 0..102, as the old 104 limit allowed; hydration places each row with Bank.Add.
            Container bank = Bank(w, items: PlayerInventory.BankCapacity + 1);
            Assert.AreEqual(PlayerInventory.BankCapacity + 1, bank.Content.Count);
            Assert.IsTrue(bank.Content.ContainsKey(PlayerInventory.BankCapacity), "an item in slot 102 must still load");
            Assert.AreEqual(PlayerInventory.BankCapacity + 1,
                w.Player.Inventory.BuildBankMessage(w.Player.Identity).BankSlots.Length, "every held item is shown");

            var moves = new InventoryMoveService(new StubLogger(), w.Flush, w.Actions);
            Item bag = w.Add(21, 1, slot: 70);
            bag.Identity = new Identity { Type = IdentityType.Container, Instance = bag.InstanceId };
            Container backpack = w.Player.Inventory.GetOrCreateBackpackPage(bag, bag.Identity,
                new Identity { Type = IdentityType.Inventory, Instance = 70 });
            backpack.IsHydrated = true;

            Item deposit = w.Add(5001, 1, slot: 64);
            Deposit(w, moves, 64);
            Assert.AreSame(deposit, w.Player.Inventory.Inventory.Content[64]);

            // The item in the old extra slot comes out like any other.
            Withdraw(w, moves, bank, PlayerInventory.BankCapacity, bag);
            Assert.AreEqual(PlayerInventory.BankCapacity, bank.Content.Count);
            Deposit(w, moves, 64);
            Assert.AreSame(deposit, w.Player.Inventory.Inventory.Content[64], "still at the limit");

            Withdraw(w, moves, bank, 0, bag);
            Deposit(w, moves, 64);
            Assert.AreEqual(PlayerInventory.BankCapacity, bank.Content.Count);
            Assert.IsTrue(bank.Content.Values.Contains(deposit));
            Assert.AreEqual(2, backpack.Content.Count);
        }

        static Container Bank(InventoryBagDeleteGuardTests.World w, int items)
        {
            Container bank = w.Player.Inventory.Bank;
            bank.IsHydrated = true;
            BankAccess.Open(w.Player, terminal: null);
            for (int slot = 0; slot < items; slot++)
            {
                Item stored = TestWorld.CreateItem(instanceId: 10000 + slot);
                Assert.IsTrue(bank.Add(slot, stored));
                w.Persistence.Rows[stored.InstanceId] = stored.ToRecord(bank.Identity, slot, 1);
            }

            return bank;
        }

        static void Deposit(InventoryBagDeleteGuardTests.World w, InventoryMoveService moves, int inventorySlot) =>
            moves.Handle(w.Player, new ClientContainerAddItem
            {
                Source = new Identity { Type = IdentityType.Inventory, Instance = inventorySlot },
                Target = new Identity { Type = IdentityType.BankByRef, Instance = PlayerId }
            });

        static void Withdraw(InventoryBagDeleteGuardTests.World w, InventoryMoveService moves, Container bank, int bankSlot,
            Item bag)
        {
            Item held = bank.Content[bankSlot];
            moves.Handle(w.Player, new ClientContainerAddItem
            {
                Source = new Identity { Type = IdentityType.BankByRef, Instance = bankSlot }, Target = bag.Identity
            });
            Assert.IsFalse(bank.Content.ContainsKey(bankSlot));
            Assert.IsFalse(bank.Content.Values.Contains(held));
        }
    }
}
