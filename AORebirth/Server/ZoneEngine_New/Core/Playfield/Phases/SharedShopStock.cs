namespace ZoneEngine_New.Core.Playfield.Phases
{
    using System;
    using System.Collections.Generic;
    using System.Threading;

    using ZoneEngine_New.Core.Trade;

    /// <summary>
    /// What the shops of split playfields have in stock, the same in every phase. A shop rolls new stock once nobody has
    /// used it for a while (<see cref="ShopStock.IdleRefreshMinutes"/>); without this a player could look at one roll per
    /// phase instead. Called from the ticks of all phases.
    /// </summary>
    internal sealed class SharedShopStock
    {
        sealed class Roll(ShopStockSlot[] slots)
        {
            internal readonly ShopStockSlot[] Slots = slots;

            /// <summary>The same shop in each phase that has had this stock.</summary>
            internal readonly HashSet<ShopStock> In = new(ReferenceEqualityComparer.Instance);
        }

        readonly Lock _sync = new();
        readonly Dictionary<(int Place, string Shop), Roll> _rolls = new();

        /// <summary>
        /// The stock the shop has in the phases, while somebody has it open in any of them or had not long ago. EXPLOIT guard:
        /// asked of the shops themselves, so a window held open in one phase keeps the others from rolling too.
        /// </summary>
        internal ShopStockSlot[]? Current(int place, string shop)
        {
            lock (_sync)
            {
                if (!_rolls.TryGetValue((place, shop), out Roll? roll))
                    return null;
                foreach (ShopStock stock in roll.In)
                    if (!stock.IsIdleExpired())
                        return roll.Slots;
                _rolls.Remove((place, shop));
                return null;
            }
        }

        /// <summary>The shop is about to be opened in one of the phases, with this in stock.</summary>
        internal void Used(int place, string shop, ShopStock stock)
        {
            lock (_sync)
            {
                if (!_rolls.TryGetValue((place, shop), out Roll? roll) || roll.Slots.Length != stock.Slots.Count || !Same(roll.Slots, stock.Slots))
                    _rolls[(place, shop)] = roll = new Roll([.. stock.Slots]);
                roll.In.Add(stock);
            }
        }

        static bool Same(ShopStockSlot[] a, IReadOnlyList<ShopStockSlot> b)
        {
            for (int i = 0; i < a.Length; i++)
                if (a[i].LowId != b[i].LowId || a[i].HighId != b[i].HighId || a[i].Quality != b[i].Quality)
                    return false;
            return true;
        }
    }
}
