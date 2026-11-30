namespace ZoneEngine_New.Core.Commands
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    using AORebirth.Core.GameData;
    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Mobs;

    /// <summary>
    /// The GM loot views shared by <c>.npc loot</c> and <c>.chest</c>: an item table's rows with every item each row can
    /// drop, and a loot roll simulation's drops per item.
    /// </summary>
    public sealed class LootTableReport
    {
        const string Gold = "#FFD700";
        const string Grey = "#A0A0A0";
        const string Green = "#66FF66";
        const string White = "#FFFFFF";

        readonly IGameData _gameData;
        readonly IItemTemplateCatalog _items;
        readonly HashItemMinter _minter;

        public LootTableReport(IGameData gameData, IItemTemplateCatalog items, HashItemMinter minter)
        {
            ArgumentNullException.ThrowIfNull(gameData);
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(minter);
            _gameData = gameData;
            _items = items;
            _minter = minter;
        }

        /// <summary>
        /// Appends one block per item table row (hash, chance, repeats, level mod, the flags it sets) followed by every
        /// item its hash can drop, by name; returns how many item names were listed.
        /// </summary>
        public int AppendTableRows(List<string> rows, IReadOnlyList<MobItemTableEntry>? itemTable)
        {
            ArgumentNullException.ThrowIfNull(rows);
            int itemCount = 0;
            var instances = new List<HashInstance>();
            foreach (MobItemTableEntry entry in itemTable ?? [])
            {
                if (entry == null || string.IsNullOrEmpty(entry.Hash))
                    continue;

                if (rows.Count > 0)
                    rows.Add(string.Empty);
                rows.Add(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "{0} Chance {1}% x{2} levelMod={3}{4}{5}",
                        entry.Hash.Replace('"', '\''),
                        entry.Chance,
                        entry.Repeats,
                        entry.LevelMod,
                        entry.IgnoreLevel ? " ignoreLevel" : string.Empty,
                        entry.QualityPercent != 100
                            ? " qualityPercent=" + entry.QualityPercent.ToString(CultureInfo.InvariantCulture)
                            : string.Empty));

                instances.Clear();
                _gameData.CollectHashLeafInstances(entry.Hash, instances);
                var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < instances.Count; i++)
                    names.Add(LootItemName(instances[i]));

                if (names.Count == 0)
                {
                    rows.Add("  (nothing resolvable)");
                    continue;
                }

                foreach (string name in names)
                    rows.Add("  " + name);
                itemCount += names.Count;
            }

            return itemCount;
        }

        /// <summary>
        /// A loot roll simulation's result: <paramref name="heading"/> and the totals, then one row per item name with the
        /// quality range it dropped at, its drop count and its drops per <paramref name="unit"/> (corpse, chest).
        /// </summary>
        public IReadOnlyList<string> RollLinks(
            string title,
            string heading,
            string unit,
            int rolls,
            int emptyUnits,
            int totalItems,
            IReadOnlyDictionary<(int LowId, int HighId, int Quality), int> drops)
        {
            ArgumentNullException.ThrowIfNull(drops);
            var rows = new List<string>
            {
                heading,
                Font(Grey, string.Format(
                    CultureInfo.InvariantCulture,
                    "Items: {0} ({1:0.##} per {2})   Empty: {3} ({4:0.#}%)",
                    totalItems,
                    (double)totalItems / rolls,
                    unit,
                    emptyUnits,
                    100.0 * emptyUnits / rolls)),
                string.Empty
            };

            if (drops.Count == 0)
                rows.Add(Font(Grey, "Nothing dropped."));

            // One row per item name: the quality range it dropped at, its drop count and effective rate.
            var byName = new Dictionary<string, (int MinQl, int MaxQl, int Drops)>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<(int LowId, int HighId, int Quality), int> drop in drops)
            {
                string name = LootDropName(drop.Key.LowId, drop.Key.HighId, drop.Key.Quality);
                int quality = drop.Key.Quality;
                byName[name] = byName.TryGetValue(name, out var seen)
                    ? (Math.Min(seen.MinQl, quality), Math.Max(seen.MaxQl, quality), seen.Drops + drop.Value)
                    : (quality, quality, drop.Value);
            }

            foreach (KeyValuePair<string, (int MinQl, int MaxQl, int Drops)> item in byName
                         .OrderByDescending(d => d.Value.Drops)
                         .ThenBy(d => d.Key, StringComparer.OrdinalIgnoreCase))
            {
                (int minQl, int maxQl, int count) = item.Value;
                string quality = minQl == maxQl
                    ? minQl.ToString(CultureInfo.InvariantCulture)
                    : string.Format(CultureInfo.InvariantCulture, "{0}-{1}", minQl, maxQl);
                rows.Add(
                    Font(Gold, "QL " + quality) + "  "
                    + Font(White, item.Key) + "  "
                    + Font(Grey, string.Format(
                        CultureInfo.InvariantCulture, "{0} {1}", count, count == 1 ? "drop" : "drops")) + "  "
                    + Font(Green, string.Format(CultureInfo.InvariantCulture, "{0:0.##}%", 100.0 * count / rolls)));
            }

            return Links(rows, string.Format(CultureInfo.InvariantCulture, "{0} ({1} items)", title, byName.Count));
        }

        /// <summary><paramref name="rows"/> as one popup link, or several numbered ones when they do not fit one.</summary>
        public static IReadOnlyList<string> Links(IReadOnlyList<string> rows, string title)
        {
            ArgumentNullException.ThrowIfNull(rows);
            IReadOnlyList<string> chunks = GetStatsAomlBuilder.ChunkRows(rows, GetStatsAomlBuilder.DefaultMaxBodyLength);
            var lines = new List<string>(chunks.Count);
            for (int i = 0; i < chunks.Count; i++)
            {
                string label = chunks.Count == 1
                    ? title
                    : string.Format(CultureInfo.InvariantCulture, "{0} ({1}/{2})", title, i + 1, chunks.Count);
                lines.Add(GetStatsAomlBuilder.BuildLink(chunks[i], label.Replace('"', '\'')));
            }

            return lines;
        }

        public static string Font(string color, string text) => "<font color=" + color + ">" + text + "</font>";

        public static string Heading(string name, string detail)
            => Font(White, name.Replace('"', '\'')) + Font(Grey, "  " + detail);

        /// <summary>A hash instance's name, low and high template names joined when they differ.</summary>
        public string LootItemName(HashInstance instance)
        {
            int[] ids = instance.TemplateIds;
            string name = ids.Length > 0 ? ItemName(ids[0]) : "(none)";
            if (ids.Length > 1)
            {
                string highName = ItemName(ids[^1]);
                if (!string.Equals(name, highName, StringComparison.Ordinal))
                    name = name + " / " + highName;
            }

            // A double quote would terminate the text:// href.
            return name.Replace('"', '\'');
        }

        /// <summary>The name the rolled item would carry at its quality (built without an instance id).</summary>
        public string LootDropName(int lowId, int highId, int quality)
        {
            string name;
            try
            {
                name = _minter.Create(lowId, highId, quality, ItemSource.Loot).Name;
            }
            catch (Exception)
            {
                name = string.Empty;
            }

            if (string.IsNullOrEmpty(name))
                name = ItemName(lowId);

            // A double quote would terminate the text:// href.
            return name.Replace('"', '\'');
        }

        public string ItemName(int aoid)
        {
            if (aoid <= 0)
                return "(none)";
            if (_items.TryGet(aoid, out ItemTemplate template) && !string.IsNullOrEmpty(template.Name))
                return template.Name;
            return "(unknown)";
        }
    }
}
