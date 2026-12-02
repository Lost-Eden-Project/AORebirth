namespace ZoneEngine_New.Core.Trade
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics.CodeAnalysis;
    using System.Linq;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>One purchasable line in a vending machine's generated stock.</summary>
    public readonly struct ShopStockSlot
    {
        public ShopStockSlot(int lowId, int highId, int quality, string itemHash = "", int pricePercent = 100)
        {
            LowId = lowId;
            HighId = highId;
            Quality = quality;
            ItemHash = itemHash ?? string.Empty;
            PricePercent = pricePercent > 0 ? pricePercent : 100;
        }

        /// <summary>The line's price as a percentage of the item's normal shop price (vending machine stock entry; 100 = normal).</summary>
        public int PricePercent { get; }

        public int LowId { get; }

        public int HighId { get; }

        public int Quality { get; }

        /// <summary>The exact item-pair correlation used by DAO-backed stock, when uniquely available.</summary>
        public string ItemHash { get; }
    }

    internal readonly struct ShopStockRange
    {
        public ShopStockRange(string itemHash, int lowId, int highId, int minimumQuality, int maximumQuality)
        {
            ItemHash = itemHash;
            LowId = lowId;
            HighId = highId;
            MinimumQuality = minimumQuality;
            MaximumQuality = maximumQuality;
        }

        public string ItemHash { get; }
        public int LowId { get; }
        public int HighId { get; }
        public int MinimumQuality { get; }
        public int MaximumQuality { get; }
    }

    /// <summary>
    /// A vending machine's rolled inventory. Stock is shared by every concurrent shopper, so the
    /// pane they all see stays consistent, and it is only re-rolled after the machine has been idle
    /// (no open trade) for <see cref="IdleRefreshMinutes"/>.
    /// </summary>
    public sealed class ShopStock
    {
        public const int IdleRefreshMinutes = 10;

        /// <summary>
        /// Upper bound on slots rolled from an items.dat ShopInventory list. The ShopUpdate packet carries 12 bytes per
        /// slot under a 16-bit packet size, so an uncapped category (Basic Augmentations' IMAN line has 5914 pre-built
        /// implant children) overflows it and drops the client. The largest retail lists captured are 849 slots (Basic
        /// ICC Weapon Supplies) and 851 slots, both in the 2026-11-18 ICC shop capture; the cap sits just above them.
        /// </summary>
        public const int MaxShopInventorySlots = 1024;

        readonly List<ShopStockSlot> _slots = new();
        bool _sorted;
        ShopStockRange[]? _configuredRanges;
        int _openTrades;
        long _idleSinceMs = Environment.TickCount64;

        public IReadOnlyList<ShopStockSlot> Slots => _slots.AsReadOnly();

        public bool IsGenerated { get; private set; }
        internal bool IsConfiguredSnapshot { get; private set; }
        internal string? ConfigurationUnavailableReason { get; private set; }

        /// <summary>An exact accepted vendor adapter installs its entire frozen stock once.</summary>
        internal void SetConfiguredSnapshot(IReadOnlyList<ShopStockSlot> slots)
        {
            ArgumentNullException.ThrowIfNull(slots);
            if (IsGenerated || _openTrades != 0 || slots.Count == 0)
                throw new InvalidOperationException("An accepted shop snapshot must be nonempty and installed before opening.");
            var copy = new List<ShopStockSlot>(slots.Count);
            foreach (var slot in slots)
            {
                if (slot.LowId <= 0 || slot.HighId <= 0 || slot.Quality <= 0)
                    throw new InvalidOperationException("An accepted shop snapshot contains an incomplete item identity.");
                copy.Add(slot);
            }
            _slots.Clear(); _slots.AddRange(copy);
            _sorted = false;
            IsGenerated = true; IsConfiguredSnapshot = true; ConfigurationUnavailableReason = null;
        }

        /// <summary>Installs the complete DAO row set and rolls one slot per row.</summary>
        internal void SetConfiguredRanges(IReadOnlyList<ShopStockRange> ranges, Random random)
        {
            ArgumentNullException.ThrowIfNull(ranges);
            ArgumentNullException.ThrowIfNull(random);
            if (IsGenerated || _openTrades != 0 || ranges.Count == 0)
                throw new InvalidOperationException("An accepted shop definition must be nonempty and installed before opening.");

            var copy = new ShopStockRange[ranges.Count];
            for (int i = 0; i < ranges.Count; i++)
            {
                ShopStockRange range = ranges[i];
                if (range.LowId <= 0
                    || range.HighId <= 0
                    || range.MinimumQuality <= 0
                    || range.MaximumQuality < range.MinimumQuality)
                    throw new InvalidOperationException("An accepted shop definition contains an incomplete stock row.");
                copy[i] = range;
            }

            _configuredRanges = copy;
            IsConfiguredSnapshot = true;
            ConfigurationUnavailableReason = null;
            GenerateConfigured(random);
        }

        /// <summary>
        /// TEMP (remove with <c>Commands/ClearShopStockCommand</c> once shops are fixed): drops a database-configured
        /// stock so the next open rolls from the shop template's own ShopInventory. Refused while a shopper is trading.
        /// </summary>
        internal bool TryClearConfiguredStock()
        {
            if (_openTrades != 0)
                return false;

            _slots.Clear();
            _sorted = false;
            _configuredRanges = null;
            IsGenerated = false;
            IsConfiguredSnapshot = false;
            ConfigurationUnavailableReason = null;
            return true;
        }

        internal void SetConfigurationUnavailable(string reason)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            if (IsGenerated || _openTrades != 0)
                throw new InvalidOperationException("Shop stock availability must be set before opening or generating stock.");
            _slots.Clear();
            ConfigurationUnavailableReason = reason;
        }

        internal void EnsureConfiguredFresh(Random random)
        {
            ArgumentNullException.ThrowIfNull(random);
            if (_configuredRanges == null || (IsGenerated && !IsIdleExpired()))
                return;

            GenerateConfigured(random);
        }

        /// <summary>Shoppers currently holding this machine's trade window open.</summary>
        public int OpenTrades => _openTrades;

        /// <summary>
        /// Rolls a fresh stock list when the machine has never been opened, or when nobody has been
        /// trading with it for <see cref="IdleRefreshMinutes"/>. A machine with a live shopper keeps
        /// its list so concurrent panes cannot disagree.
        /// </summary>
        public void EnsureFresh(
            VendingMachineDefinition definition,
            HashItemMinter minter,
            Random random,
            Func<int, int, bool>? hasTemplate = null)
        {
            ArgumentNullException.ThrowIfNull(definition);
            ArgumentNullException.ThrowIfNull(minter);
            ArgumentNullException.ThrowIfNull(random);

            if (IsConfiguredSnapshot || (IsGenerated && !IsIdleExpired()))
                return;

            Generate(definition, minter, random, hasTemplate);
        }

        /// <summary>
        /// Stock from the shop item's own list (items.dat ShopInventory), as the stock engine expands it: each line's
        /// hash fans out one level (a leaf hash is its own single child), and each child is rolled
        /// <see cref="Inventory.ShopInventoryEntry.Amount"/> times. A roll is kept when random(0, 100) &lt;
        /// <see cref="Inventory.ShopInventoryEntry.Chance"/>, and picks a QL inside the child's own QL span intersected with the
        /// line's band, then a leaf under the child made at it. A child whose span meets none of its hash's bands stocks once
        /// at its nearest QL (retail Neutral City Buildings, 2CS6 QL 300-300, sold the QL 1-200 Tax Refund Office at 200 and
        /// the QL 1 AO Logo Sculpture at 1); a child that meets some bands is skipped by the lines whose band misses it
        /// (retail Superior ICC Architecture Supplies, capture 2026-11-18: the QL 250-300 Conductor of Focus Program got
        /// rows for 4XJ9's 250-269, 270-274 and 275 bands only). Retail Specialist Commerce (KWJH QL 1-200, Amount 1) lists 48 of KWJH's 49 children,
        /// every one of them inside the band, so its missing child is not a band drop. A roll identical to one
        /// already stocked adds no row. Items <paramref name="hasTemplate"/> rejects (no server template for the low/high
        /// ids) are skipped. Lines stay in list order (retail sent Tsunayoshi Smith's shop (164104) with 213 slots), up to
        /// <see cref="MaxShopInventorySlots"/>: a round with more children than the remaining room visits them in a random
        /// order, so an oversized category stocks a different random subset on each refresh.
        /// </summary>
        public void EnsureFreshFromShopInventory(
            IReadOnlyList<Inventory.ShopInventoryEntry> lines,
            HashItemMinter minter,
            Random random,
            Func<int, int, bool>? hasTemplate = null)
        {
            ArgumentNullException.ThrowIfNull(lines);
            ArgumentNullException.ThrowIfNull(minter);
            ArgumentNullException.ThrowIfNull(random);

            if (IsConfiguredSnapshot || (IsGenerated && !IsIdleExpired()))
                return;

            _slots.Clear();
            _sorted = false;
            List<HashInstance> leaves = new();
            List<HashInstance> usable = new();
            HashSet<(int LowId, int HighId, int Quality)> stocked = new();
            int[]? order = null;

            // Every band each hash is listed with, so a child can tell whether any line of its hash reaches it.
            var hashBands = new Dictionary<string, List<(int Min, int Max)>>(StringComparer.Ordinal);
            foreach (Inventory.ShopInventoryEntry line in lines)
            {
                if (string.IsNullOrEmpty(line.Hash))
                    continue;
                if (!hashBands.TryGetValue(line.Hash, out List<(int Min, int Max)>? bands))
                    hashBands[line.Hash] = bands = new List<(int Min, int Max)>();
                bands.Add((Math.Max(1, Math.Min(line.MinQl, line.MaxQl)), Math.Max(1, Math.Max(line.MinQl, line.MaxQl))));
            }

            foreach (Inventory.ShopInventoryEntry line in lines)
            {
                if (_slots.Count >= MaxShopInventorySlots)
                    break;

                if (string.IsNullOrEmpty(line.Hash))
                    continue;

                int minQuality = Math.Max(1, Math.Min(line.MinQl, line.MaxQl));
                int maxQuality = Math.Max(1, Math.Max(line.MinQl, line.MaxQl));
                List<(int Min, int Max)> ownBands = hashBands[line.Hash];
                int chance = (int)Math.Min(line.Chance, 100u);
                IReadOnlyList<string> groups = minter.TryGetChildHashes(line.Hash, out IReadOnlyList<string> children)
                    ? children
                    : new[] { line.Hash };

                // Count rounds over every child, as retail lists them (all children, then all children again).
                for (int round = 0; round < line.Amount && _slots.Count < MaxShopInventorySlots; round++)
                {
                    // More children than room left: visit them in a lazily shuffled order (one Fisher-Yates step per
                    // visit) so the capped stock is a random subset rather than the alphabetically first children.
                    bool shuffle = groups.Count > MaxShopInventorySlots - _slots.Count;
                    if (shuffle)
                    {
                        if (order == null || order.Length < groups.Count)
                            order = new int[groups.Count];
                        for (int i = 0; i < groups.Count; i++)
                            order[i] = i;
                    }

                    for (int step = 0; step < groups.Count && _slots.Count < MaxShopInventorySlots; step++)
                    {
                        int g = step;
                        if (shuffle)
                        {
                            int pick = random.Next(step, groups.Count);
                            (order![step], order[pick]) = (order[pick], order[step]);
                            g = order[step];
                        }

                        if (random.Next(100) >= chance)
                            continue;

                        leaves.Clear();
                        minter.CollectLeafInstances(groups[g], leaves);
                        bool nearestIfMissed = !MeetsAnyBand(minter, leaves, ownBands);
                        if (!TryPickShopLeaf(minter, leaves, minQuality, maxQuality, nearestIfMissed, random, usable, out HashInstance? leaf, out int quality))
                            continue;

                        // A roll matching one already stocked adds no row: retail Antonio Stacklund (GMUE, Count 5,
                        // fixed-QL items) lists each item once, while a QL band yields one row per distinct QL.
                        if (minter.TryRollShopIds(leaf, quality, out int lowId, out int highId, out int rolledQuality)
                            && (hasTemplate == null || hasTemplate(lowId, highId))
                            && stocked.Add((lowId, highId, rolledQuality)))
                            _slots.Add(new ShopStockSlot(lowId, highId, rolledQuality));
                    }
                }
            }

            IsGenerated = true;
            _idleSinceMs = Environment.TickCount64;
        }

        /// <summary>
        /// One ShopInventory roll for a child's leaf families: a QL inside the child's QL span (the union of its families'
        /// ranges) intersected with the line's band <paramref name="bandMin"/>..<paramref name="bandMax"/>, and a family made
        /// at it. A QL that falls between two families' ranges goes to the nearest one, clamped into its range. When no
        /// family reaches the band and <paramref name="nearestIfMissed"/> holds (no band of the child's hash reaches it), the
        /// family nearest the band stocks at its edge QL closest to the band (a 300-300 line sells a QL 1-200 item at 200
        /// and a QL 1 item at 1; a 0-0 line sells a QL 10 item at 10). False when the child has no usable family, or when
        /// the band misses it and another band of its hash reaches it.
        /// </summary>
        static bool TryPickShopLeaf(
            HashItemMinter minter,
            List<HashInstance> leaves,
            int bandMin,
            int bandMax,
            bool nearestIfMissed,
            Random random,
            List<HashInstance> usable,
            [NotNullWhen(true)] out HashInstance? leaf,
            out int quality)
        {
            leaf = null;
            quality = 0;
            usable.Clear();

            int low = int.MaxValue;
            int high = int.MinValue;
            for (int i = 0; i < leaves.Count; i++)
            {
                if (!minter.TryGetLeafQualitySpan(leaves[i], out int min, out int max, out _))
                    continue;
                int lo = Math.Max(bandMin, min);
                int hi = Math.Min(bandMax, max);
                if (lo > hi)
                    continue;
                low = Math.Min(low, lo);
                high = Math.Max(high, hi);
            }

            if (low > high)
            {
                if (!nearestIfMissed)
                    return false;

                // No family reaches the band: the child stocks at its nearest QL, as retail does (Neutral City Buildings
                // 2CS6, band 300-300, sold the QL 1-200 Tax Refund Office at 200 and the QL 1 AO Logo Sculpture at 1;
                // Social City Buildings 7UC2, band 300-300, sold its QL 1 statues and benches at 1). The families with the
                // smallest gap to the band are the candidates; the roll is the band clamped into the chosen family.
                int nearestGap = int.MaxValue;
                for (int i = 0; i < leaves.Count; i++)
                {
                    if (!minter.TryGetLeafQualitySpan(leaves[i], out int min, out int max, out _))
                        continue;

                    int gap = min > bandMax ? min - bandMax : bandMin - max;
                    if (gap > nearestGap)
                        continue;
                    if (gap < nearestGap)
                    {
                        nearestGap = gap;
                        usable.Clear();
                    }

                    usable.Add(leaves[i]);
                }

                if (usable.Count == 0)
                    return false;
                leaf = usable[random.Next(usable.Count)];
                quality = random.Next(bandMin, bandMax + 1);
                if (minter.TryGetLeafQualitySpan(leaf, out int edgeMin, out int edgeMax, out _))
                    quality = Math.Clamp(quality, edgeMin, edgeMax);
                return true;
            }

            quality = random.Next(low, high + 1);
            int nearest = int.MaxValue;
            for (int i = 0; i < leaves.Count; i++)
            {
                if (!minter.TryGetLeafQualitySpan(leaves[i], out int min, out int max, out _))
                    continue;
                int lo = Math.Max(bandMin, min);
                int hi = Math.Min(bandMax, max);
                if (lo > hi)
                    continue;

                int distance = quality < lo ? lo - quality : quality > hi ? quality - hi : 0;
                if (distance > nearest)
                    continue;
                if (distance < nearest)
                {
                    nearest = distance;
                    usable.Clear();
                }

                usable.Add(leaves[i]);
            }

            leaf = usable[random.Next(usable.Count)];
            if (nearest > 0 && minter.TryGetLeafQualitySpan(leaf, out int leafMin, out int leafMax, out _))
                quality = Math.Clamp(quality, Math.Max(bandMin, leafMin), Math.Min(bandMax, leafMax));
            return true;
        }

        /// <summary>Whether any of <paramref name="bands"/> overlaps the QL span of any usable family in <paramref name="leaves"/>.</summary>
        static bool MeetsAnyBand(HashItemMinter minter, List<HashInstance> leaves, List<(int Min, int Max)> bands)
        {
            for (int i = 0; i < leaves.Count; i++)
            {
                if (!minter.TryGetLeafQualitySpan(leaves[i], out int min, out int max, out _))
                    continue;
                for (int b = 0; b < bands.Count; b++)
                {
                    if (Math.Max(bands[b].Min, min) <= Math.Min(bands[b].Max, max))
                        return true;
                }
            }

            return false;
        }

        public bool IsIdleExpired()
        {
            if (_openTrades > 0)
                return false;

            long idleMs = Environment.TickCount64 - _idleSinceMs;
            return idleMs >= IdleRefreshMinutes * 60L * 1000L;
        }

        public void OpenTrade()
        {
            _openTrades++;
        }

        public void CloseTrade()
        {
            if (_openTrades > 0)
                _openTrades--;

            if (_openTrades == 0)
                _idleSinceMs = Environment.TickCount64;
        }

        /// <summary>Cancels every outstanding open trade count (vendor death, machine despawn).</summary>
        public void Reset()
        {
            _openTrades = 0;
            _idleSinceMs = Environment.TickCount64;
        }

        /// <summary>
        /// Orders the stock by item name, then QL (then template ids): Item 1 QL5, Item 1 QL10, Item 2 QL5. The name
        /// order is ordinal (case-sensitive), as retail lists it: capture 2026-11-18, 65 of 65 shops put
        /// "Crystal Reflection Pattern - PSI" before "- Protection" and "MG / SMG Cluster" before "Martial Arts Cluster".
        /// Once per generated list, and never while a shopper holds the window open: their picks are indices into
        /// this list.
        /// </summary>
        internal void EnsureSorted(Func<ShopStockSlot, string> nameOf)
        {
            ArgumentNullException.ThrowIfNull(nameOf);
            if (_sorted || _openTrades != 0)
                return;

            List<ShopStockSlot> ordered = _slots
                .OrderBy(slot => nameOf(slot) ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(slot => slot.Quality)
                .ThenBy(slot => slot.LowId)
                .ThenBy(slot => slot.HighId)
                .ToList();
            _slots.Clear();
            _slots.AddRange(ordered);
            _sorted = true;
        }

        public bool TryGetSlot(int index, out ShopStockSlot slot)
        {
            if (index < 0 || index >= _slots.Count)
            {
                slot = default;
                return false;
            }

            slot = _slots[index];
            return true;
        }

        public ShopUpdateMessage BuildShopUpdate(Identity shopIdentity)
        {
            var slots = new VendingMachineSlot[_slots.Count];
            for (int i = 0; i < _slots.Count; i++)
            {
                ShopStockSlot stock = _slots[i];
                slots[i] = new VendingMachineSlot
                {
                    ItemLowId = stock.LowId,
                    ItemHighId = stock.HighId,
                    Quality = stock.Quality
                };
            }

            return new ShopUpdateMessage
            {
                Identity = shopIdentity,
                Unknown = 1,
                VendingMachineSlots = slots
            };
        }

        void Generate(VendingMachineDefinition definition, HashItemMinter minter, Random random, Func<int, int, bool>? hasTemplate)
        {
            _slots.Clear();
            _sorted = false;
            List<HashInstance> leaves = new();

            foreach (VendingMachineStockEntry entry in definition.UsableEntries())
            {
                if (_slots.Count >= VendingMachineDefinition.MaxSlots)
                    break;

                (int minQuality, int maxQuality) = VendingMachineDefinition.QualityBand(entry);

                if (entry.Expansion == StockExpansion.ExpandAll)
                {
                    leaves.Clear();
                    minter.CollectLeafInstances(entry.Hash, leaves);
                    for (int i = 0; i < leaves.Count; i++)
                    {
                        if (_slots.Count >= VendingMachineDefinition.MaxSlots)
                            break;

                        AddLeafSlot(minter, leaves[i], random.Next(minQuality, maxQuality + 1), entry.PricePercent, hasTemplate);
                    }

                    continue;
                }

                for (int repeat = 0; repeat < entry.Repeats; repeat++)
                {
                    if (_slots.Count >= VendingMachineDefinition.MaxSlots)
                        break;

                    if (entry.Chance < 100 && random.Next(100) >= entry.Chance)
                        continue;

                    int quality = random.Next(minQuality, maxQuality + 1);
                    if (minter.TryRollIds(entry.Hash, quality, out int lowId, out int highId, out int rolledQuality)
                        && (hasTemplate == null || hasTemplate(lowId, highId)))
                        _slots.Add(new ShopStockSlot(lowId, highId, rolledQuality, pricePercent: entry.PricePercent));
                }
            }

            IsGenerated = true;
            _idleSinceMs = Environment.TickCount64;
        }

        void GenerateConfigured(Random random)
        {
            ShopStockRange[] ranges = _configuredRanges
                ?? throw new InvalidOperationException("Configured shop ranges are unavailable.");
            _slots.Clear();
            _sorted = false;
            foreach (ShopStockRange range in ranges)
            {
                int quality = random.Next(range.MinimumQuality, range.MaximumQuality + 1);
                _slots.Add(new ShopStockSlot(range.LowId, range.HighId, quality, range.ItemHash));
            }
            IsGenerated = true;
            _idleSinceMs = Environment.TickCount64;
        }

        void AddLeafSlot(HashItemMinter minter, HashInstance leaf, int desiredQuality, int pricePercent, Func<int, int, bool>? hasTemplate)
        {
            if (minter.TryRollShopIds(leaf, desiredQuality, out int lowId, out int highId, out int quality)
                && (hasTemplate == null || hasTemplate(lowId, highId)))
                _slots.Add(new ShopStockSlot(lowId, highId, quality, pricePercent: pricePercent));
        }
    }
}
