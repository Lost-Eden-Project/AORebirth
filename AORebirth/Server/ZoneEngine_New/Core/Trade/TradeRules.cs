namespace ZoneEngine_New.Core.Trade
{
    using System;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>
    /// Pure trade arithmetic and eligibility checks. Kept free of packets and playfield state so the
    /// pricing and flag rules can be unit tested directly.
    /// </summary>
    public static class TradeRules
    {
        /// <summary>Most credits a character may hold (Gameplay.json inventory.maxCredits).</summary>
        public static int MaxCash => ZoneEngine_New.Core.Characters.CashLimit.Max;

        public static int ClampCash(long cash) => ZoneEngine_New.Core.Characters.CashLimit.Clamp(cash);

        /// <summary>
        /// A mission key: it is retired with its mission wherever its row is, so nothing that holds items for later (a
        /// player shop, a letter) takes one. What it held would be gone, and storage refusing it disconnects the taker.
        /// </summary>
        public static bool IsMissionKey(Item item)
        {
            ArgumentNullException.ThrowIfNull(item);
            return item.LowId == Quests.Dungeons.QuestDungeonService.KeyLowId;
        }

        /// <summary>
        /// The NoDrop flag, or a temporary item (<see cref="Item.ExpiresAtUtc"/>): neither is sold to a vendor, mailed or
        /// put in a player shop, so a summoned item cannot be turned into credits or outlive its clock somewhere its
        /// expiry is not watched. A trade between players goes by <see cref="HasNoDropFlag"/>.
        /// </summary>
        public static bool IsNoDrop(Item item)
        {
            ArgumentNullException.ThrowIfNull(item);
            return (item.Flags & (int)ItemFlags.NoDrop) != 0 || item.ExpiresAtUtc != null;
        }

        /// <summary>
        /// The item's own NoDrop flag: what a trade between players refuses. A temporary item without it (Security Pass -
        /// Research Dome 1, 251978) changes hands with its clock, which goes on running with its new owner.
        /// </summary>
        public static bool HasNoDropFlag(Item item)
        {
            ArgumentNullException.ThrowIfNull(item);
            return (item.Flags & (int)ItemFlags.NoDrop) != 0;
        }

        public static bool IsUnique(Item item)
        {
            ArgumentNullException.ThrowIfNull(item);
            return (item.Flags & (int)ItemFlags.Unique) != 0;
        }

        /// <summary>
        /// True when <paramref name="receiver"/> already holds an item sharing the incoming item's
        /// template. Only meaningful for unique items.
        /// </summary>
        public static bool WouldDuplicateUnique(Player receiver, int lowId, int highId)
        {
            ArgumentNullException.ThrowIfNull(receiver);
            return UniqueItems.Holds(receiver, lowId, highId);
        }

        /// <summary>
        /// Quality-interpolated shop value. items.dat stores <c>price</c> on the low and high
        /// template of a family; anything between them is what the client shows: the value blended between the
        /// two (Gamecode 100cb909), then scaled quadratically and truncated (100cbb68). A QL 25 Ofab Panther Mk 1
        /// (1 at QL 1, 1948 at QL 99) is worth 117.
        /// </summary>
        public static int ItemValue(IItemTemplateCatalog catalog, int lowId, int highId, int quality)
        {
            ArgumentNullException.ThrowIfNull(catalog);

            bool hasLow = catalog.TryGet(lowId, out ItemTemplate low);
            bool hasHigh = catalog.TryGet(highId, out ItemTemplate high);
            if (!hasLow || !hasHigh)
                return hasLow ? PriceOf(low) : 0;

            int lowValue = PriceOf(low);
            int highValue = PriceOf(high);
            int lowQuality = low.Quality;
            int highQuality = high.Quality;

            if (lowQuality == highQuality || highValue == 0)
                return lowValue;

            int blended = new ItemBuilder.QlSpan(lowQuality, highQuality, quality).Between(lowValue, highValue);
            return Math.Max(0, Quadratic(blended, lowValue, highValue));
        }

        // Stock 100cbb68: with t the blended value's place between the smaller and the larger end, the smaller end
        // plus t squared times their difference, truncated.
        static int Quadratic(int blended, int v1, int v2)
        {
            if (v1 == v2 || blended == v1 || blended == v2)
                return blended;

            float low = Math.Min(v1, v2);
            float range = Math.Max(v1, v2) - low;
            float t = (blended - low) / range;
            return (int)((double)t * t * range + low);
        }

        /// <summary>Computer Literacy above this does not change shop buy/sell prices.</summary>
        public const int MaxPricingComputerLiteracy = 3000;

        /// <summary>Skill discount steps a shopper earns from Computer Literacy.</summary>
        public static int PricingSkillSteps(Player shopper)
        {
            return PricingSkillSteps(shopper, (int)CharacterStat.ComputerLiteracy);
        }

        /// <summary>Skill discount steps a shopper earns from the vendor's configured pricing skill.</summary>
        public static int PricingSkillSteps(Player shopper, int pricingSkill)
        {
            ArgumentNullException.ThrowIfNull(shopper);
            return PricingSkillSteps(shopper.Stats.GetOrZero((CharacterStat)pricingSkill));
        }

        /// <summary>
        /// Value of a stackable item's current count: a minted stack (MintStackCount units) is worth the template
        /// value, and part of one is worth its share, rounded down. Splitting a stack and selling the pieces
        /// therefore never pays more than selling it whole. A non-stackable item cannot be split and is worth the
        /// full value whatever its count (a weapon's MaxEnergy, a stim's charges).
        /// </summary>
        public static int StackValue(Item item, int templateValue)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (!item.Can(CanFlags.Stackable))
                return templateValue;

            int full = Math.Max(1, item.Definition.MintStackCount);
            long value = (long)templateValue * Math.Max(0, item.StackCount) / full;
            return (int)Math.Min(value, int.MaxValue);
        }

        /// <summary>Skill discount steps from a raw Computer Literacy value, clamped to 0-3000.</summary>
        public static int PricingSkillSteps(int computerLiteracy)
        {
            int capped = Math.Clamp(computerLiteracy, 0, MaxPricingComputerLiteracy);
            return capped / 40;
        }

        /// <summary>
        /// What the shopper pays the machine for one stocked item, as the client shows it (Gamecode 10099e9b): the
        /// machine's percentage of the value, truncated, less the skill's percentage of that, truncated.
        /// </summary>
        public static int BuyPrice(int itemValue, int sellModifier, int skillSteps)
        {
            long price = (long)itemValue * sellModifier / 100;
            price -= price * skillSteps / 100;
            return (int)Math.Clamp(price, 0L, int.MaxValue);
        }

        /// <summary>
        /// The highest buy modifier at which a shop charging <paramref name="sellModifier"/> cannot be sold its own stock at
        /// a profit, at any pricing skill: the skill lowers what it charges and raises what it pays.
        /// </summary>
        public static int MaxBuyModifier(int sellModifier)
        {
            int steps = PricingSkillSteps(MaxPricingComputerLiteracy);
            return (int)Math.Max(0, (long)sellModifier * (100 - steps) / (100 + steps));
        }

        /// <summary>What the machine pays the shopper for one offered item.</summary>
        public static int SellPrice(int itemValue, int buyModifier, int skillSteps)
            => Math.Max(0, (int)Math.Floor(itemValue * (double)buyModifier * (100 + skillSteps) / 10000.0d));

        // items.dat stat 74 ("price") is CharacterStat.Value in the messaging enum.
        static int PriceOf(ItemTemplate template)
            => template != null && template.Stats.TryGetValue(CharacterStat.Value, out int price)
                ? Math.Max(0, price)
                : 0;
    }
}
