namespace ZoneEngine_New.Core.Data
{
    using System.Collections.Generic;

    /// <summary>What a <see cref="PlayerShopWrite"/> does to a player shop's rows (player_shops, player_shop_items).</summary>
    public enum PlayerShopWriteKind
    {
        Rent = 1,
        Rename = 2,
        Abandon = 3,
        Stock = 4,
        Price = 5,
        Unstock = 6,
        Sale = 7,
        Withdraw = 8,
        Reopen = 9,
        PayRent = 10
    }

    /// <summary>
    /// One player shop change, stored in the same transaction as the acting character's item rows and stats
    /// (<see cref="InventoryMutationBatch.PlayerShop"/>). The database refuses it, rolling the whole transaction back,
    /// when the shop's rows are not what the server's memory says they are.
    /// </summary>
    public sealed record PlayerShopWrite(PlayerShopWriteKind Kind, int ShopId, int OwnerId)
    {
        public int PlayfieldId { get; init; }
        public int TerminalInstance { get; init; }
        public string Name { get; init; } = string.Empty;
        public int ItemInstanceId { get; init; }
        public int Price { get; init; }
        public int ExpectedPrice { get; init; }
        public long Amount { get; init; }
        public int MaxItems { get; init; }
        public long MaxBalance { get; init; }
        /// <summary>Rent, Reopen: when the rent paid runs out (Unix seconds).</summary>
        public long PaidUntil { get; init; }
        /// <summary>PayRent: how far the rent paid moves on (seconds).</summary>
        public int PeriodSeconds { get; init; }
    }

    /// <summary>What a <see cref="PlayerShopRentWrite"/> does.</summary>
    public enum PlayerShopRentWriteKind
    {
        /// <summary>Takes the rent from the balance and moves the rent paid on by one period.</summary>
        Charge = 1,

        /// <summary>Frees the booth of a shop whose balance cannot pay its rent; its items and balance stay stored.</summary>
        Lapse = 2
    }

    /// <summary>
    /// The server's own rent change of a shop, stored with no character's lane (the player shop service's rent
    /// writer). Refused by storage unless the shop still holds the booth and, for a lapse, still owes the rent.
    /// </summary>
    public sealed record PlayerShopRentWrite(PlayerShopRentWriteKind Kind, int ShopId, int PlayfieldId, int TerminalInstance,
        long Rent, int PeriodSeconds, long PaidUntil);

    /// <summary>A shop as stored. PlayfieldId and TerminalInstance are 0 when it lapsed and holds no booth.</summary>
    public sealed record PlayerShopRecord(int ShopId, int PlayfieldId, int TerminalInstance, int OwnerId, string OwnerName,
        string Name, long Balance, long PaidUntil = 0);

    /// <summary>Every rented shop, its items' rows (item_instances, container 0x790) and their asking prices.</summary>
    public sealed record PlayerShopSnapshot(IReadOnlyList<PlayerShopRecord> Shops, IReadOnlyList<ItemInstanceRecord> Items,
        IReadOnlyDictionary<int, int> PricesByItem, IReadOnlyDictionary<int, int> ShopByItem);

    /// <summary>
    /// Reads every player shop at startup. A character's changes go through their lane, never through here; only the
    /// server's rent changes (<see cref="WriteRent"/>) do.
    /// </summary>
    public interface IPlayerShopRepository
    {
        PlayerShopSnapshot LoadAll();

        /// <summary>Stores a rent change; throws when storage refuses it (the shop's row is not what memory says).</summary>
        void WriteRent(PlayerShopRentWrite write);

        /// <summary>
        /// One shop as stored (its row, if any, its item rows and their prices), for a shop whose memory can no longer
        /// be trusted. Reads everything and keeps the shop's part unless the store does better.
        /// </summary>
        PlayerShopSnapshot LoadShop(int shopId)
        {
            PlayerShopSnapshot all = LoadAll();
            var prices = new Dictionary<int, int>();
            var shopByItem = new Dictionary<int, int>();
            foreach (KeyValuePair<int, int> pair in all.ShopByItem)
            {
                if (pair.Value != shopId)
                    continue;
                shopByItem[pair.Key] = pair.Value;
                if (all.PricesByItem.TryGetValue(pair.Key, out int price))
                    prices[pair.Key] = price;
            }
            var shops = new List<PlayerShopRecord>();
            foreach (PlayerShopRecord shop in all.Shops)
                if (shop.ShopId == shopId)
                    shops.Add(shop);
            var items = new List<ItemInstanceRecord>();
            foreach (ItemInstanceRecord item in all.Items)
                if (item.ContainerInstance == shopId)
                    items.Add(item);
            return new PlayerShopSnapshot(shops, items, prices, shopByItem);
        }
    }
}
