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
    /// when the shop's rows are not what the server's memory says they are: among them that the shop still belongs to
    /// <paramref name="Account"/> (the login account's username) and the acting character is on it. An empty account
    /// is a shop from before accounts, run only by <paramref name="OwnerId"/>, the character that rented it.
    /// </summary>
    public sealed record PlayerShopWrite(PlayerShopWriteKind Kind, int ShopId, int OwnerId, string Account)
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
        /// <summary>Sale: the sale's row for its owner's notice and the shop's history; null stores none.</summary>
        public PlayerShopSaleRecord? Sale { get; init; }
        /// <summary>Sale: how many of the shop's newest sale rows storage keeps.</summary>
        public int SalesKept { get; init; }
    }

    /// <summary>
    /// One stored sale of a shop (player_shop_sales): the item by value (it is the buyer's now), the buyer's name at the
    /// sale, the credits the balance took and when (Unix seconds).
    /// </summary>
    public sealed record PlayerShopSaleRecord(int ShopId, int OwnerId, int BuyerId, string BuyerName, int LowId, int HighId,
        int Quality, int StackCount, int Price, long SoldAt);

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

    /// <summary>
    /// A shop as stored. PlayfieldId and TerminalInstance are 0 when it lapsed and holds no booth. Account is the login
    /// account's username the shop belongs to; empty for a character-only shop from before accounts (AccountId NULL).
    /// </summary>
    public sealed record PlayerShopRecord(int ShopId, int PlayfieldId, int TerminalInstance, int OwnerId, string OwnerName,
        string Name, long Balance, long PaidUntil = 0, string Account = "");

    /// <summary>
    /// Every rented shop, its items' rows (item_instances, container 0x790), their asking prices and the shops' kept
    /// sales (oldest first; none when the store keeps no history).
    /// </summary>
    public sealed record PlayerShopSnapshot(IReadOnlyList<PlayerShopRecord> Shops, IReadOnlyList<ItemInstanceRecord> Items,
        IReadOnlyDictionary<int, int> PricesByItem, IReadOnlyDictionary<int, int> ShopByItem,
        IReadOnlyList<PlayerShopSaleRecord>? Sales = null)
    {
        public IReadOnlyList<PlayerShopSaleRecord> KeptSales => Sales ?? [];
    }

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
        /// Up to <paramref name="limit"/> of the shop's sales nobody has told its owner of yet, oldest first, marked told
        /// in the same transaction: whichever zone instance claims them, each sale is announced once. Off the tick.
        /// </summary>
        IReadOnlyList<PlayerShopSaleRecord> ClaimUnnotifiedSales(int shopId, int limit);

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
            var sales = new List<PlayerShopSaleRecord>();
            foreach (PlayerShopSaleRecord sale in all.KeptSales)
                if (sale.ShopId == shopId)
                    sales.Add(sale);
            return new PlayerShopSnapshot(shops, items, prices, shopByItem, sales);
        }
    }
}
