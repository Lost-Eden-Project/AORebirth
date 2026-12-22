namespace AORebirth.Tools.SweepCheckpointDaoValidation
{
    using System;
    using System.Linq;
    using AORebirth.Database.Domain.Characters;
    using AORebirth.Database.Domain.Quests;
    using AORebirth.Interfaces.Persistence.Characters;
    using MySqlConnector;

    internal static partial class Program
    {
        private const int PlayerShopContainer = 0x790;

        /// <summary>
        /// A mission key a player shop had for sale when its mission ended: its price goes with it. One retired before
        /// that rule left its price behind, which must neither lock the shop at load nor keep it from being given up; the
        /// price of an item that is truly missing is still reported.
        /// </summary>
        private static void ValidateRetiredShopKeys(string connectionString)
        {
            const int Shop = 990001, Sword = 990010, OldKey = 990011, Missing = 990012;
            var shops = new MySqlCharacterPersistenceDao(() => new MySqlConnection(connectionString));
            var quests = new MySqlCharacterQuestDao(() => new MySqlConnection(connectionString));
            Run(connectionString, "INSERT INTO player_shops (ShopId,PlayfieldId,TerminalInstance,OwnerId,Name,Balance,RentedAtUtc) VALUES ("
                + Shop + ",NULL,NULL," + ArtifactOwner + ",'Shop',0,UTC_TIMESTAMP(6))");
            Run(connectionString, "INSERT INTO item_instances (InstanceId,ContainerType,ContainerInstance,ContainerPlacement,ItemType,LowId,HighId,Quality,StackCount,Source) "
                + "VALUES (" + Sword + "," + PlayerShopContainer + "," + Shop + ",0,1,1000,1000,1,1,1),(" + OldKey + ",0,0," + OldKey + ",1,28577,28577,1,1,1)");

            const int Rented = 990002;
            Run(connectionString, "INSERT INTO player_shops (ShopId,PlayfieldId,TerminalInstance,OwnerId,Name,Balance,PaidUntil,RentedAtUtc) VALUES ("
                + Rented + ",5000,7," + ArtifactOtherCharacter + ",'Rented',100,1000,UTC_TIMESTAMP(6))");
            var lapse = new PlayerShopRentMutationData
            {
                Kind = PlayerShopRentMutationKind.Lapse, ShopId = Rented, PlayfieldId = 5000, TerminalInstance = 7, PaidUntil = 999
            };
            Expect<InvalidOperationException>(() => shops.WritePlayerShopRent(lapse), "shop-whose-rent-was-paid-on-since-does-not-lapse");
            lapse.PaidUntil = 1000;
            shops.WritePlayerShopRent(lapse);
            Require(Scalar(connectionString, "SELECT COUNT(*) FROM player_shops WHERE PlayfieldId IS NULL AND Balance=100 AND ShopId=" + Rented) == 1,
                "unpaid-shop-lapses-and-keeps-its-whole-balance");
            Expect<InvalidOperationException>(() => shops.WritePlayerShopRent(lapse), "a-shop-lapses-once");

            ArtifactCase quest = SeedArtifactQuest(quests, connectionString, 8, 0, 0);
            Run(connectionString, "UPDATE item_instances SET ContainerType=" + PlayerShopContainer + ",ContainerInstance=" + Shop
                + ",ContainerPlacement=1 WHERE InstanceId=" + quest.KeyInstanceId);
            Run(connectionString, "INSERT INTO player_shop_items (ItemInstanceId,ShopId,Price) VALUES (" + Sword + "," + Shop + ",5),("
                + quest.KeyInstanceId + "," + Shop + ",5),(" + OldKey + "," + Shop + ",5),(" + Missing + "," + Shop + ",5)");

            quests.EndQuestKeys(quest.QuestId);
            Require(ArtifactLocation(connectionString, quest.KeyInstanceId) == "0/0"
                && Scalar(connectionString, "SELECT COUNT(*) FROM player_shop_items WHERE ItemInstanceId=" + quest.KeyInstanceId) == 0,
                "key-for-sale-is-retired-with-its-price");

            int[] priced = shops.LoadPlayerShopPrices().Select(price => price.ItemInstanceId).OrderBy(id => id).ToArray();
            Require(priced.SequenceEqual(new[] { Sword, Missing }), "price-of-a-retired-item-is-not-loaded-but-of-a-missing-one-is");

            var abandon = new CharacterInventoryMutationData
            {
                CharacterId = ArtifactOwner,
                PlayerShop = new PlayerShopMutationData { Kind = PlayerShopMutationKind.Abandon, ShopId = Shop, OwnerId = ArtifactOwner }
            };
            Expect<InvalidOperationException>(() => shops.CommitInventoryMutation(abandon), "shop-with-an-item-is-not-given-up");
            Run(connectionString, "DELETE FROM player_shop_items WHERE ItemInstanceId IN (" + Sword + "," + Missing + ")");
            Run(connectionString, "UPDATE item_instances SET ContainerType=104,ContainerInstance=" + ArtifactOwner + ",ContainerPlacement=90 WHERE InstanceId=" + Sword);
            shops.CommitInventoryMutation(abandon);
            Require(Scalar(connectionString, "SELECT COUNT(*) FROM player_shops WHERE ShopId=" + Shop) == 0
                && Scalar(connectionString, "SELECT COUNT(*) FROM player_shop_items WHERE ShopId=" + Shop) == 0,
                "shop-with-only-a-retired-key-price-is-given-up");
        }
    }
}
