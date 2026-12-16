namespace ZoneEngine_New.Core.PlayerShops
{
    using System;
    using System.Text.RegularExpressions;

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

        /// <summary>
        /// The search item type for implant NanoClusters. The item data gives a cluster no ItemClass (stat 76), the same as
        /// any Misc item; a listing named "&lt;skill&gt; Cluster - Faded|Bright|Shiny (&lt;slot&gt;)" searches under this type
        /// instead of Misc. Implants and symbiants share ItemClass Implant and search together.
        /// </summary>
        public const int ClusterSearchClass = 100;

        static readonly Regex ClusterName = new(@" Cluster - (Faded|Bright|Shiny) \(", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>The search item type of an item: its ItemClass, or <see cref="ClusterSearchClass"/> for an implant cluster.</summary>
        internal static int SearchClass(int itemClass, string itemName) =>
            itemClass == (int)AORebirth.Enums.ItemClass.Misc && ClusterName.IsMatch(itemName) ? ClusterSearchClass : itemClass;
    }

    /// <summary>One item for sale as a market search sees it, with its item's name and search item type (stat 76, or
    /// <see cref="PlayerMarketTerminal.ClusterSearchClass"/>) to filter on, and for the text match its item, shop and owner
    /// names lowercased and joined by newlines (<see cref="PlayerMarketText.Names"/>) and their words
    /// (<see cref="PlayerMarketText.Split"/>).</summary>
    internal sealed record PlayerMarketListing(int ShopId, string ShopName, string OwnerName, int LowId, int HighId, int Quality, int Count,
        int Price, string ItemName, int ItemClass, string Names, PlayerMarketWord[] Words);
}
