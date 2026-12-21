namespace ZoneEngine_New.Core.Inventory
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;

    using AORebirth.Enums;

    using ZoneEngine_New.Core.GameData;

    /// <summary>
    /// Shared hash-to-item mint for loot, vendors, and other hash catalogs.
    /// </summary>
    public sealed class HashItemMinter
    {
        readonly IGameData _gameData;
        readonly IItemTemplateCatalog _catalog;
        readonly IItemBuilder _items;
        readonly ConcurrentDictionary<string, QualitySpan[]> _qualitySpans = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<string, LeafRange[]> _leafRanges = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<HashInstance, FamilySpan> _familySpans = new(ReferenceEqualityComparer.Instance);
        readonly ConcurrentDictionary<string, int[]> _ladderTiers = new(StringComparer.Ordinal);

        // One loot roll used to allocate a list, a closure and a visit set per table row; a corpse's roll runs on the
        // playfield tick, and the production zone minted several thousand rolls a minute. The pick predicate is one
        // delegate per minter reading the calling thread's window, and the instance list is per thread.
        readonly Func<string, string, bool> _canPickInWindow;

        [ThreadStatic]
        static PickWindow _pickWindow;

        [ThreadStatic]
        static List<HashInstance>? _rollScratch;

        public HashItemMinter(IGameData gameData, IItemTemplateCatalog catalog, IItemBuilder items)
        {
            ArgumentNullException.ThrowIfNull(gameData);
            ArgumentNullException.ThrowIfNull(catalog);
            ArgumentNullException.ThrowIfNull(items);
            _gameData = gameData;
            _catalog = catalog;
            _items = items;
            _canPickInWindow = CanPickInWindow;
        }

        struct PickWindow
        {
            public int Min;
            public int Max;
            public bool IgnoreLevel;
        }

        /// <summary>
        /// Drops every per-hash cache. Called after ItemTemplates.json is reloaded: the caches hold leaf ranges, ladder
        /// tiers and QL spans of the old catalog, so a SpawnItem would otherwise keep minting from the old hash tree.
        /// </summary>
        public void ClearCaches()
        {
            _qualitySpans.Clear();
            _leafRanges.Clear();
            _familySpans.Clear();
            _ladderTiers.Clear();
        }

        /// <summary>
        /// Rolls <paramref name="hash"/> into an item carrying a freshly allocated instance id.
        /// </summary>
        public bool TryMint(string hash, int desiredQuality, ItemSource source, out Item item)
        {
            item = null!;
            if (!TryRollIds(hash, desiredQuality, out int lowId, out int highId, out int quality))
                return false;

            item = _items.CreateWithNewInstance(lowId, highId, quality, source);
            return true;
        }

        /// <summary>
        /// SpawnItem's mint for the row's QL window <paramref name="minQuality"/>..<paramref name="maxQuality"/> (the max
        /// scales with the casting item's QL). A hash not flagged SpawnAll mints one item by
        /// <see cref="TryRollSpawnItemIds"/>: a category gives any of its families the window allows, not only the ones
        /// reaching the top of it (the Grid Armor Mk I disc 4P3X at QL 60 under INDI, asked at QL 80 by Personal Safe 156695);
        /// a leaf family gives its highest QL at or below the max. When no family is in the window, the hash's only template
        /// at its own QL (<see cref="TryMintOnlyTemplate"/>: the Tuning Units ask QL 1 of a QL 200 unit). A SpawnAll category
        /// mints one item per leaf family reachable from it, each at its highest QL at or below <paramref name="maxQuality"/>;
        /// a leaf starting above the request mints at its lowest QL (Soldier Nanoprogram Container 248265 asks QL 1 for its
        /// QL 1-7 crystals). Appends to <paramref name="into"/>.
        /// <para>
        /// With <paramref name="belowPercent"/> 0 or more (the row belongs to a container with a QL range, whose row QL
        /// follows its own: Soul Capsule 236635/238946, Personal Safe 156696/156695), a hash that is not SpawnAll rolls in
        /// the window from that percent below <paramref name="maxQuality"/> up to it, never above, at a QL rolled in it: a
        /// QL 250 capsule at 25 gives spirits of QL 187-250, not the QL 1 ones its row's min QL 0 allows. When no family is
        /// in that window, the row's own window applies. Team request #154.
        /// </para>
        /// </summary>
        public void MintSpawnItem(
            string hash,
            int minQuality,
            int maxQuality,
            ItemSource source,
            List<Item> into,
            int belowPercent = -1)
        {
            ArgumentNullException.ThrowIfNull(into);
            if (string.IsNullOrEmpty(hash))
                return;

            int wanted = maxQuality < 1 ? 1 : maxQuality;
            if (!_gameData.IsSpawnAllItemHash(hash))
            {
                int lowId;
                int highId;
                int quality;
                if (belowPercent >= 0)
                {
                    int min = Math.Max(1, wanted * (100 - Math.Min(100, belowPercent)) / 100);
                    if (TryRollSpawnItemIds(hash, min, wanted, out lowId, out highId, out quality, Random.Shared.Next(min, wanted + 1)))
                    {
                        into.Add(_items.CreateWithNewInstance(lowId, highId, quality, source));
                        return;
                    }
                }

                if (TryRollSpawnItemIds(hash, Math.Clamp(minQuality, 1, wanted), wanted, out lowId, out highId, out quality))
                    into.Add(_items.CreateWithNewInstance(lowId, highId, quality, source));
                else if (TryMintOnlyTemplate(hash, source, out Item one))
                    into.Add(one);
                return;
            }

            LeafRange[] leaves = _leafRanges.GetOrAdd(hash, BuildLeafRanges);
            for (int i = 0; i < leaves.Length; i++)
            {
                LeafRange leaf = leaves[i];
                int reached = leaf.Min > wanted ? leaf.Min : Math.Min(wanted, leaf.Max);
                if (HashItemCatalog.TrySelectIds(leaf.Instance, reached, CatalogQuality, out int lowId, out int highId))
                    into.Add(_items.CreateWithNewInstance(lowId, highId, reached, source));
            }
        }

        /// <summary>
        /// The ids and QL of the one item a SpawnItem row gives for a hash that is not SpawnAll: one leaf family under
        /// <paramref name="hash"/>, picked level by level equally among the children holding a family whose QL range overlaps
        /// <paramref name="minQuality"/>..<paramref name="maxQuality"/>, at <paramref name="rolledQuality"/> (default
        /// <paramref name="maxQuality"/>) clamped into that range. The window binds Special families too: the row names its
        /// QLs, unlike a mob's level, so a fixed-QL item above the window never comes out of it. False when no family under
        /// the hash is in the window.
        /// </summary>
        public bool TryRollSpawnItemIds(
            string hash,
            int minQuality,
            int maxQuality,
            out int lowId,
            out int highId,
            out int quality,
            int rolledQuality = 0)
        {
            lowId = 0;
            highId = 0;
            quality = 0;
            if (string.IsNullOrEmpty(hash))
                return false;

            int min = Math.Max(1, minQuality);
            int max = Math.Max(min, maxQuality);
            int roll = rolledQuality > 0 ? Math.Clamp(rolledQuality, min, max) : max;
            var instances = new List<HashInstance>();
            _gameData.CollectHashSpawns(hash, instances, (_, child) => HasFamilyInWindow(child, min, max));
            for (int i = 0; i < instances.Count; i++)
            {
                // A leaf hash is not filtered by the pick above; one row gives one item whatever the walk collected.
                FamilySpan span = GetFamilySpan(instances[i]);
                if (span.Min > span.Max || span.Max < min || span.Min > max)
                    continue;

                int reached = Math.Clamp(roll, span.Min, span.Max);
                if (HashItemCatalog.TrySelectIds(instances[i], reached, CatalogQuality, out lowId, out highId))
                {
                    quality = reached;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// True when an item of ids <paramref name="lowId"/>/<paramref name="highId"/> has a QL range (its two templates
        /// differ in QL), so the QLs its functions ask interpolate with its own: Soul Capsule 236635/238946 (QL 1/300). A
        /// one-id container such as the Bronze Chest of the Collector 286438 asks a constant QL.
        /// </summary>
        public bool SpansQualities(int lowId, int highId)
            => lowId > 0 && highId > 0 && lowId != highId && CatalogQuality(lowId) != CatalogQuality(highId);

        /// <summary>Some leaf family under <paramref name="hash"/> has a QL range overlapping <paramref name="min"/>..<paramref name="max"/>.</summary>
        bool HasFamilyInWindow(string hash, int min, int max)
        {
            LeafRange[] leaves = _leafRanges.GetOrAdd(hash, BuildLeafRanges);
            for (int i = 0; i < leaves.Length; i++)
            {
                if (leaves[i].Max >= min && leaves[i].Min <= max)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The one template <paramref name="hash"/> holds, at its own QL, for a SpawnItem asking below it: the inactive
        /// Tuning Units (Sigma 284434) ask QL 1 of their QL 200 activated unit. Only a hash with exactly one template; a
        /// low/high pair or a QL ladder (the Clan Merits boards' CLMR) still mints nothing below its range, since its
        /// lowest entry may be a different item than the one asked for.
        /// </summary>
        bool TryMintOnlyTemplate(string hash, ItemSource source, out Item item)
        {
            item = null!;
            int only = 0;
            foreach (LeafRange leaf in _leafRanges.GetOrAdd(hash, BuildLeafRanges))
            {
                foreach (int id in leaf.Instance.TemplateIds)
                {
                    if (id <= 0 || id == only)
                        continue;
                    if (only != 0)
                        return false;
                    only = id;
                }
            }

            if (only == 0)
                return false;

            item = _items.CreateWithNewInstance(only, only, CatalogQuality(only), source);
            return true;
        }

        /// <summary>
        /// Of every leaf family reachable from <paramref name="hash"/>, the one that reaches the highest QL at or below
        /// <paramref name="desiredQuality"/>, random among families tied at that QL. A QL-range family reaches the request
        /// itself when it spans it, else its top QL. False when every family starts above the request. Equipment loot's
        /// fallback when no family is in its window (<see cref="TryRollInWindow"/>).
        /// </summary>
        public bool TryRollHighestUpTo(string hash, int desiredQuality, out int lowId, out int highId, out int quality)
        {
            lowId = 0;
            highId = 0;
            quality = 0;
            if (string.IsNullOrEmpty(hash))
                return false;

            int wanted = desiredQuality < 1 ? 1 : desiredQuality;
            LeafRange[] leaves = _leafRanges.GetOrAdd(hash, BuildLeafRanges);
            int best = 0;
            int ties = 0;
            HashInstance? picked = null;
            for (int i = 0; i < leaves.Length; i++)
            {
                LeafRange leaf = leaves[i];
                if (leaf.Min > wanted)
                    continue;

                int reached = Math.Min(wanted, leaf.Max);
                if (reached > best)
                {
                    best = reached;
                    ties = 1;
                    picked = leaf.Instance;
                }
                else if (reached == best && Random.Shared.Next(++ties) == 0)
                {
                    picked = leaf.Instance;
                }
            }

            if (picked == null || !HashItemCatalog.TrySelectIds(picked, best, CatalogQuality, out lowId, out highId))
                return false;

            quality = best;
            return true;
        }

        /// <summary>
        /// Equipment loot's pick: one leaf family under <paramref name="hash"/>, equally likely among every family whose QL
        /// range overlaps <paramref name="minQuality"/>..<paramref name="maxQuality"/>, at <paramref name="rolledQuality"/>
        /// clamped into its range. When no family overlaps the window, the family reaching the highest QL at or below the
        /// roll (<see cref="TryRollHighestUpTo"/>).
        /// </summary>
        public bool TryRollInWindow(
            string hash,
            int minQuality,
            int maxQuality,
            int rolledQuality,
            out int lowId,
            out int highId,
            out int quality)
        {
            lowId = 0;
            highId = 0;
            quality = 0;
            if (string.IsNullOrEmpty(hash))
                return false;

            int min = Math.Max(1, minQuality);
            int max = Math.Max(min, maxQuality);
            int roll = Math.Clamp(rolledQuality, min, max);
            LeafRange[] leaves = _leafRanges.GetOrAdd(hash, BuildLeafRanges);
            int inWindow = 0;
            LeafRange picked = default;
            for (int i = 0; i < leaves.Length; i++)
            {
                LeafRange leaf = leaves[i];
                if (leaf.Max < min || leaf.Min > max)
                    continue;

                if (Random.Shared.Next(++inWindow) == 0)
                    picked = leaf;
            }

            if (inWindow == 0)
                return TryRollHighestUpTo(hash, roll, out lowId, out highId, out quality);

            int reached = Math.Clamp(roll, picked.Min, picked.Max);
            if (!HashItemCatalog.TrySelectIds(picked.Instance, reached, CatalogQuality, out lowId, out highId))
                return false;

            quality = reached;
            return true;
        }

        LeafRange[] BuildLeafRanges(string hash)
        {
            var instances = new List<HashInstance>();
            _gameData.CollectHashLeafInstances(hash, instances);
            var ranges = new List<LeafRange>(instances.Count);
            foreach (HashInstance instance in instances)
            {
                int min = int.MaxValue;
                int max = int.MinValue;
                foreach (int id in instance.TemplateIds)
                {
                    if (id <= 0)
                        continue;

                    int ql = CatalogQuality(id);
                    min = Math.Min(min, ql);
                    max = Math.Max(max, ql);
                }

                if (min <= max)
                    ranges.Add(new LeafRange(instance, min, max));
            }

            return ranges.ToArray();
        }

        /// <summary>
        /// Resolves a hash to a low/high template pair and the clamped quality without creating an
        /// <see cref="Item"/>. Shops stock unminted ids and only build items at trade close.
        /// </summary>
        public bool TryRollIds(string hash, int desiredQuality, out int lowId, out int highId, out int quality)
        {
            lowId = 0;
            highId = 0;
            quality = 0;
            if (!_gameData.TryResolveHashInstance(hash, out HashInstance instance))
                return false;

            return TryRollIdsFor(instance, desiredQuality, out lowId, out highId, out quality);
        }

        /// <summary>
        /// Same as <see cref="TryRollIds"/> for an already-resolved leaf, skipping the category descent.
        /// </summary>
        public bool TryRollIdsFor(
            HashInstance instance,
            int desiredQuality,
            out int lowId,
            out int highId,
            out int quality)
        {
            ArgumentNullException.ThrowIfNull(instance);

            quality = HashItemCatalog.ClampQuality(instance, desiredQuality);
            return HashItemCatalog.TrySelectIds(instance, quality, CatalogQuality, out lowId, out highId);
        }

        /// <summary>
        /// <see cref="TryRollIdsFor"/> as a shop lists the row: when the rolled QL is exactly one template's own QL, the
        /// row names that template alone. Retail ShopUpdate (capture 2026-11-18, Basic ICC Chemical Supplies) listed
        /// Receptive Bots as 154265/154265 at QL 1 but 154265/154266 at QL 22-98, and Superior ICC Chemical Supplies
        /// listed every QL 1-200 family at QL 200 as its high template alone (Semi-Finished First-Aid Kit 206734/206734
        /// at QL 250 beside 206733/206734 at 210 and 234). A loot spawn keeps the pair: retail SIFU rolls at QL 1 report
        /// low/high, so this is for shop rows only.
        /// </summary>
        public bool TryRollShopIds(
            HashInstance instance,
            int desiredQuality,
            out int lowId,
            out int highId,
            out int quality)
        {
            if (!TryRollIdsFor(instance, desiredQuality, out lowId, out highId, out quality))
                return false;

            if (lowId != highId)
            {
                if (CatalogQuality(highId) == quality)
                    lowId = highId;
                else if (CatalogQuality(lowId) == quality)
                    highId = lowId;
            }

            return true;
        }

        /// <summary>
        /// Mints every item one loot roll or world spawn of <paramref name="hash"/> should create.
        /// Appends to <paramref name="into"/>. A SpawnAll parent mints every branch; any other hash mints one.
        /// </summary>
        public void MintSpawns(string hash, int desiredQuality, ItemSource source, List<Item> into)
        {
            ArgumentNullException.ThrowIfNull(into);
            var rolled = new List<(int LowId, int HighId, int Quality)>();
            RollSpawnIds(hash, desiredQuality, rolled);
            foreach ((int lowId, int highId, int quality) in rolled)
                into.Add(_items.CreateWithNewInstance(lowId, highId, quality, source));
        }

        /// <summary>
        /// The template ids and quality of every item one roll of <paramref name="hash"/> spawns, without building
        /// items (see <see cref="MintSpawns"/>). Appends to <paramref name="into"/>.
        /// </summary>
        public void RollSpawnIds(string hash, int desiredQuality, List<(int LowId, int HighId, int Quality)> into)
            => RollSpawnIds(hash, desiredQuality, desiredQuality, desiredQuality, into);

        /// <summary>
        /// One loot roll of <paramref name="hash"/> for the QL window <paramref name="minQuality"/>..<paramref name="maxQuality"/>
        /// (the mob's level ± the table row's LevelMod), rolled at <paramref name="rolledQuality"/>. An ordinary family drops
        /// only when its QL range overlaps the window, at the roll clamped into its range. A Special family
        /// (<see cref="ItemFlags.Special"/>) ignores the window: below its range it drops at its lowest QL, above at its
        /// highest. A QL ladder (spirits, symbiants: see <see cref="GetLadderTiers"/>) does not: it picks only its tiers
        /// in the window, or the tier just below it. With <paramref name="ignoreLevel"/> (a loot row's IgnoreLevel) every
        /// family drops like a Special one: any pick under the hash, at the roll clamped into its range.
        /// Appends to <paramref name="into"/>.
        /// </summary>
        public void RollSpawnIds(
            string hash,
            int minQuality,
            int maxQuality,
            int rolledQuality,
            List<(int LowId, int HighId, int Quality)> into,
            bool ignoreLevel = false)
        {
            ArgumentNullException.ThrowIfNull(into);
            if (string.IsNullOrEmpty(hash))
                return;

            int min = Math.Max(1, minQuality);
            int max = Math.Max(min, maxQuality);
            int roll = Math.Clamp(rolledQuality, min, max);

            // A random category pick only lands on families the window can drop.
            List<HashInstance> instances = _rollScratch ??= new List<HashInstance>();
            instances.Clear();
            PickWindow outer = _pickWindow;
            _pickWindow = new PickWindow { Min = min, Max = max, IgnoreLevel = ignoreLevel };
            try
            {
                _gameData.CollectHashSpawns(hash, instances, _canPickInWindow);
            }
            finally
            {
                _pickWindow = outer;
            }

            for (int i = 0; i < instances.Count; i++)
            {
                // A leaf listed directly is not filtered by the pick above.
                FamilySpan span = GetFamilySpan(instances[i]);
                if (span.Min > span.Max || (!span.Special && !ignoreLevel && (span.Max < min || span.Min > max)))
                    continue;

                if (TryRollIdsFor(instances[i], Math.Clamp(roll, span.Min, span.Max), out int lowId, out int highId, out int quality))
                    into.Add((lowId, highId, quality));
            }

            instances.Clear();
        }

        bool CanPickInWindow(string parent, string child)
        {
            PickWindow window = _pickWindow;
            return window.IgnoreLevel || CanPick(parent, child, window.Min, window.Max);
        }

        /// <summary>
        /// A random pick under <paramref name="parent"/> may land on <paramref name="child"/> for the QL window. In a QL ladder
        /// only the tiers from the one just below the window up to its top count (the lowest tier when the whole ladder is
        /// above it); mob windows skip tiers, so without the tier below some would never drop.
        /// </summary>
        bool CanPick(string parent, string child, int min, int max)
        {
            int[] tiers = _ladderTiers.GetOrAdd(parent, GetLadderTiers);
            if (tiers.Length == 0)
                return CoversWindow(child, min, max);
            if (!_gameData.TryGetHashInstance(child, out HashInstance leaf))
                return false;

            int low = tiers[0] > max ? tiers[0] : min;
            for (int i = 0; i < tiers.Length && tiers[i] < min; i++)
                low = tiers[i];
            int high = Math.Max(low, max);
            int quality = GetFamilySpan(leaf).Min;
            return low <= quality && quality <= high;
        }

        /// <summary>
        /// The distinct tier QLs (ascending) of a QL ladder category, or none. A ladder is a category whose every child is
        /// a fixed-QL Special item, at three or more QLs: the spirit and symbiant tables, where one item comes in a tier per
        /// QL. Named Special drops sit beside scaling families or at one QL, so they keep dropping at any level.
        /// </summary>
        int[] GetLadderTiers(string parent)
        {
            if (!_gameData.TryGetHashTemplate(parent, out IReadOnlyList<string> children) || children.Count < 3)
                return Array.Empty<int>();

            var tiers = new SortedSet<int>();
            for (int i = 0; i < children.Count; i++)
            {
                string child = children[i];
                if (string.IsNullOrEmpty(child)
                    || (_gameData.TryGetHashTemplate(child, out IReadOnlyList<string> grandchildren) && grandchildren.Count > 0)
                    || !_gameData.TryGetHashInstance(child, out HashInstance leaf))
                    return Array.Empty<int>();

                FamilySpan span = GetFamilySpan(leaf);
                if (!span.Special || span.Min != span.Max)
                    return Array.Empty<int>();
                tiers.Add(span.Min);
            }

            return tiers.Count >= 3 ? [.. tiers] : Array.Empty<int>();
        }

        /// <summary>A leaf family's QL range, and whether any of its templates is Special.</summary>
        FamilySpan GetFamilySpan(HashInstance instance)
            => _familySpans.GetOrAdd(instance, BuildFamilySpan);

        FamilySpan BuildFamilySpan(HashInstance instance)
        {
            int min = int.MaxValue;
            int max = int.MinValue;
            bool special = false;
            int[] ids = instance.TemplateIds;
            for (int i = 0; i < ids.Length; i++)
            {
                if (ids[i] <= 0)
                    continue;

                int ql = CatalogQuality(ids[i]);
                min = Math.Min(min, ql);
                max = Math.Max(max, ql);
                special |= _catalog.TryGet(ids[i], out ItemTemplate template)
                    && ((ItemFlags)template.Flags & ItemFlags.Special) != 0;
            }

            return new FamilySpan(min, max, special);
        }

        /// <summary>Every leaf item family reachable from <paramref name="hash"/>.</summary>
        public void CollectLeafInstances(string hash, List<HashInstance> into)
            => _gameData.CollectHashLeafInstances(hash, into);

        /// <summary>The hashes one level under a category hash; false for a leaf or an unknown hash.</summary>
        public bool TryGetChildHashes(string hash, out IReadOnlyList<string> children)
        {
            if (!string.IsNullOrEmpty(hash) && _gameData.TryGetHashTemplate(hash, out children) && children.Count > 0)
                return true;
            children = Array.Empty<string>();
            return false;
        }

        /// <summary>
        /// A leaf family's QL range (its lowest..highest template QL) and whether any of its templates is Special;
        /// false when the family has no usable template id.
        /// </summary>
        public bool TryGetLeafQualitySpan(HashInstance leaf, out int min, out int max, out bool special)
        {
            ArgumentNullException.ThrowIfNull(leaf);
            FamilySpan family = GetFamilySpan(leaf);
            min = family.Min;
            max = family.Max;
            special = family.Special;
            return family.Min <= family.Max;
        }

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source)
            => _items.CreateWithNewInstance(lowId, highId, quality, source);

        public Item Create(int lowId, int highId, int quality, ItemSource source)
            => _items.Create(lowId, highId, quality, source);

        /// <summary>
        /// True when some leaf family reachable from <paramref name="hash"/> can drop for the QL window
        /// <paramref name="min"/>..<paramref name="max"/>: its QL range overlaps the window, or it is Special.
        /// </summary>
        bool CoversWindow(string hash, int min, int max)
        {
            if (!_qualitySpans.TryGetValue(hash, out QualitySpan[]? spans))
                spans = GetQualitySpans(hash, new HashSet<string>(StringComparer.Ordinal));

            for (int i = 0; i < spans.Length; i++)
            {
                if (spans[i].Min <= max && spans[i].Max >= min)
                    return true;
            }

            return false;
        }

        QualitySpan[] GetQualitySpans(string hash, HashSet<string> visiting)
        {
            if (_qualitySpans.TryGetValue(hash, out QualitySpan[]? cached))
                return cached;
            if (!visiting.Add(hash))
                return Array.Empty<QualitySpan>();

            QualitySpan[] spans;
            if (_gameData.TryGetHashInstance(hash, out HashInstance instance))
            {
                FamilySpan family = GetFamilySpan(instance);
                spans = family.Min > family.Max
                    ? Array.Empty<QualitySpan>()
                    : new[] { family.Special ? new QualitySpan(int.MinValue, int.MaxValue) : new QualitySpan(family.Min, family.Max) };
            }
            else if (_gameData.TryGetHashTemplate(hash, out IReadOnlyList<string> children))
            {
                var all = new List<QualitySpan>();
                for (int i = 0; i < children.Count; i++)
                {
                    if (!string.IsNullOrEmpty(children[i]))
                        all.AddRange(GetQualitySpans(children[i], visiting));
                }

                spans = Merge(all);
            }
            else
            {
                spans = Array.Empty<QualitySpan>();
            }

            visiting.Remove(hash);
            _qualitySpans.TryAdd(hash, spans);
            return spans;
        }

        static QualitySpan[] Merge(List<QualitySpan> spans)
        {
            if (spans.Count == 0)
                return Array.Empty<QualitySpan>();

            spans.Sort((a, b) => a.Min.CompareTo(b.Min));
            var merged = new List<QualitySpan> { spans[0] };
            for (int i = 1; i < spans.Count; i++)
            {
                QualitySpan last = merged[^1];
                if (spans[i].Min <= last.Max || (last.Max != int.MaxValue && spans[i].Min == last.Max + 1))
                    merged[^1] = new QualitySpan(last.Min, Math.Max(last.Max, spans[i].Max));
                else
                    merged.Add(spans[i]);
            }

            return merged.ToArray();
        }

        readonly record struct QualitySpan(int Min, int Max);

        readonly record struct FamilySpan(int Min, int Max, bool Special);

        readonly record struct LeafRange(HashInstance Instance, int Min, int Max);

        int CatalogQuality(int aoid)
        {
            if (_catalog.TryGet(aoid, out ItemTemplate template) && template.Quality > 0)
                return template.Quality;

            return 1;
        }
    }
}
