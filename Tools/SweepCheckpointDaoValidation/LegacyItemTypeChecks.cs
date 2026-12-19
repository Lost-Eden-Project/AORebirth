namespace AORebirth.Tools.SweepCheckpointDaoValidation
{
    using System;
    using System.Globalization;
    using AORebirth.Database.Domain.Characters;
    using AORebirth.Interfaces.Persistence.Characters;
    using MySqlConnector;
    using SmokeLounge.AOtomation.Messaging.GameData;

    internal static partial class Program
    {
        // Seen live on 2026-12-18 (team request 176): rows copied from the legacy items table were stored with ItemType 0,
        // the server resolves their type from the template, and every guarded transfer of such an item (shop take back,
        // shop buy, mail) was refused, disconnecting the character each time.
        private const int LegacyOwner = ArtifactOwner;
        private const int LegacyShop = 122315515;
        private const int LegacyResolvedType = 51005;
        private const int LegacyLowId = 291082;
        private const int LegacySource = 0;

        private static void ValidateLegacyItemTypeTransfers(string connectionString)
        {
            var dao = new MySqlCharacterPersistenceDao(() => Open(connectionString));

            // A legacy row (ItemType 0) taken back from the shop: it moves, and is stored with its resolved type.
            SeedShopItem(connectionString, 960001, 0, 0);
            dao.CommitInventoryMutation(TakeBack(960001, 0, 30));
            Require(ItemRow(connectionString, 960001) == (int)IdentityType.Inventory + "/" + LegacyOwner + "/30/" + LegacyResolvedType,
                "legacy-type-0-row-moves-and-gets-its-resolved-type");

            // The next guarded transfer of the same item matches on its stored type.
            dao.CommitInventoryMutation(new CharacterInventoryMutationData
            {
                CharacterId = LegacyOwner,
                ExpectedSources = { Row(960001, (int)IdentityType.Inventory, LegacyOwner, 30) },
                Locations = { Location(960001, 31) }
            });
            Require(ItemRow(connectionString, 960001) == (int)IdentityType.Inventory + "/" + LegacyOwner + "/31/" + LegacyResolvedType,
                "healed-row-matches-its-stored-type-afterwards");

            // A row already stored with its type is unchanged by the tolerance.
            SeedShopItem(connectionString, 960002, 1, LegacyResolvedType);
            dao.CommitInventoryMutation(TakeBack(960002, 1, 32));
            Require(ItemRow(connectionString, 960002) == (int)IdentityType.Inventory + "/" + LegacyOwner + "/32/" + LegacyResolvedType,
                "typed-row-moves-as-before");

            // A row stored with a different, non-zero type is still refused and left alone.
            SeedShopItem(connectionString, 960003, 2, LegacyResolvedType + 1);
            Expect<InvalidOperationException>(() => dao.CommitInventoryMutation(TakeBack(960003, 2, 33)),
                "row-with-another-type-is-still-refused");
            Require(ItemRow(connectionString, 960003) == (int)IdentityType.PlayerShopInventory + "/" + LegacyShop + "/2/" + (LegacyResolvedType + 1),
                "refused-row-is-unchanged");

            // A legacy row that moved since memory saw it is still refused, and its type is not written (the transaction rolled back).
            SeedShopItem(connectionString, 960004, 3, 0);
            Expect<InvalidOperationException>(() => dao.CommitInventoryMutation(TakeBack(960004, 4, 34)),
                "moved-legacy-row-is-still-refused");
            Require(ItemRow(connectionString, 960004) == (int)IdentityType.PlayerShopInventory + "/" + LegacyShop + "/3/0",
                "refused-legacy-row-keeps-type-0-and-its-place");

            // A batch whose first source (lower id, checked and given its type first) is a legacy row and whose second moved:
            // nothing of the batch is stored, the first row's type included.
            SeedShopItem(connectionString, 960000, 5, 0);
            CharacterInventoryMutationData both = TakeBack(960000, 5, 35);
            both.ExpectedSources.Add(Row(960004, (int)IdentityType.PlayerShopInventory, LegacyShop, 4));
            both.Locations.Add(Location(960004, 36));
            Expect<InvalidOperationException>(() => dao.CommitInventoryMutation(both), "batch-with-a-moved-row-is-refused");
            Require(ItemRow(connectionString, 960000) == (int)IdentityType.PlayerShopInventory + "/" + LegacyShop + "/5/0",
                "refused-batch-stores-nothing-not-even-the-type");
        }

        private static CharacterInventoryMutationData TakeBack(int instanceId, int shopSlot, int inventorySlot)
            => new CharacterInventoryMutationData
            {
                CharacterId = LegacyOwner,
                ExpectedSources = { Row(instanceId, (int)IdentityType.PlayerShopInventory, LegacyShop, shopSlot) },
                Locations = { Location(instanceId, inventorySlot) }
            };

        /// <summary>The expected source the engine sends: the item's resolved type, never the stored 0.</summary>
        private static PersistedItemData Row(int instanceId, int containerType, int containerInstance, int slot)
            => new PersistedItemData
            {
                InstanceId = instanceId, ContainerType = containerType, ContainerInstance = containerInstance, ContainerPlacement = slot,
                ItemType = LegacyResolvedType, LowId = LegacyLowId, HighId = LegacyLowId, Quality = 1, StackCount = 1, Source = LegacySource
            };

        private static ItemLocationData Location(int instanceId, int inventorySlot)
            => new ItemLocationData
            {
                InstanceId = instanceId, ContainerType = (int)IdentityType.Inventory, ContainerInstance = LegacyOwner, ContainerPlacement = inventorySlot
            };

        private static void SeedShopItem(string connectionString, int instanceId, int slot, int storedType)
        {
            using (MySqlConnection connection = Open(connectionString))
                Execute(connection, "INSERT INTO item_instances (InstanceId,ContainerType,ContainerInstance,ContainerPlacement,ItemType,LowId,HighId,Quality,StackCount,Source) VALUES ("
                    + instanceId + "," + (int)IdentityType.PlayerShopInventory + "," + LegacyShop + "," + slot + "," + storedType + ","
                    + LegacyLowId + "," + LegacyLowId + ",1,1," + LegacySource + ")");
        }

        private static string ItemRow(string connectionString, int instanceId)
        {
            using (MySqlConnection connection = Open(connectionString))
            using (var command = new MySqlCommand("SELECT CONCAT(ContainerType,'/',ContainerInstance,'/',ContainerPlacement,'/',ItemType) FROM item_instances WHERE InstanceId="
                + instanceId.ToString(CultureInfo.InvariantCulture), connection))
                return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }
}
