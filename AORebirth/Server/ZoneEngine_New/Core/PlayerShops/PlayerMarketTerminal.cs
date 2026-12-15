namespace ZoneEngine_New.Core.PlayerShops
{
    using System;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>
    /// A Market Terminal: a Dynels.dat static whose template is one of Gameplay.json playerShops.marketTerminalItems
    /// (Market Terminal, 257705). Using it opens the market search (<see cref="PlayerShopService.OpenMarket"/>), from
    /// which a player within reach searches every shop and goes to the market copy that holds one.
    /// </summary>
    public sealed class PlayerMarketTerminal : StaticDynel
    {
        public PlayerMarketTerminal(Identity identity, ItemTemplate template)
            : base(identity, template)
        {
        }

        /// <summary>Opening the search window is immediate.</summary>
        protected override bool DelaysUse => false;

        protected override bool OnUse(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (Playfield?.GetService<PlayerShopService>() is not PlayerShopService shops)
                return false;
            shops.OpenMarket(player, this);
            return true;
        }
    }

    /// <summary>One item for sale as a market search sees it, with its item's name and class (stat 76) to filter on.</summary>
    internal sealed record PlayerMarketListing(int ShopId, string ShopName, string OwnerName, int LowId, int HighId, int Quality, int Count,
        int Price, string ItemName, int ItemClass);
}
