namespace ZoneEngine_New.Core.Data
{
    using System.Collections.Generic;
    using System.Linq;
    using AORebirth.Interfaces.Persistence.Characters;
    using ZoneEngine_New.Core.Logging;
    using static SharedCharacterPersistence;

    /// <summary>
    /// Reads player_shops, player_shop_items and the shops' item rows. A read that fails throws: without its shops the
    /// zone would offer rented terminals for rent again and hide what they hold, so startup stops instead.
    /// </summary>
    public sealed class MySqlPlayerShopRepository : IPlayerShopRepository
    {
        readonly ICharacterPersistenceDao _persistence;
        readonly IZoneLogger? _logger;

        public MySqlPlayerShopRepository(IZoneLogger? logger = null, ICharacterPersistenceDao? persistence = null)
        {
            _logger = logger;
            _persistence = persistence ?? Create();
        }

        public PlayerShopSnapshot LoadAll() => Run(() =>
        {
            PlayerShopRecord[] shops = _persistence.LoadPlayerShops()
                .Select(v => new PlayerShopRecord(v.ShopId, v.PlayfieldId, v.TerminalInstance, v.OwnerId, v.OwnerName ?? string.Empty,
                    v.Name ?? string.Empty, v.Balance, v.PaidUntil, v.Account ?? string.Empty))
                .ToArray();
            var prices = new Dictionary<int, int>();
            var shopByItem = new Dictionary<int, int>();
            foreach (PersistedPlayerShopPriceData price in _persistence.LoadPlayerShopPrices())
            {
                prices[price.ItemInstanceId] = price.Price;
                shopByItem[price.ItemInstanceId] = price.ShopId;
            }
            ItemInstanceRecord[] items = _persistence.LoadPlayerShopItems().Select(Map).ToArray();
            PlayerShopSaleRecord[] sales = Sales.LoadPlayerShopSales(0).Select(MapSale).ToArray();
            return new PlayerShopSnapshot(shops, items, prices, shopByItem, sales);
        }, _logger);

        public IReadOnlyList<PlayerShopSaleRecord> ClaimUnnotifiedSales(int shopId, int limit) => Run(()
            => (IReadOnlyList<PlayerShopSaleRecord>)Sales.ClaimUnnotifiedPlayerShopSales(shopId, limit).Select(MapSale).ToArray(), _logger);

        IPlayerShopSalesPersistenceDao Sales => (IPlayerShopSalesPersistenceDao)_persistence;

        static PlayerShopSaleRecord MapSale(PlayerShopSaleData v) => new(v.ShopId, v.OwnerId, v.BuyerId, v.BuyerName ?? string.Empty,
            v.LowId, v.HighId, v.Quality, v.StackCount, v.Price, v.SoldAt);

        public void WriteRent(PlayerShopRentWrite write) => Run(() =>
        {
            _persistence.WritePlayerShopRent(new PlayerShopRentMutationData
            {
                Kind = (PlayerShopRentMutationKind)(int)write.Kind, ShopId = write.ShopId, PlayfieldId = write.PlayfieldId,
                TerminalInstance = write.TerminalInstance, Rent = write.Rent, PeriodSeconds = write.PeriodSeconds, PaidUntil = write.PaidUntil
            });
        }, _logger);
    }
}
