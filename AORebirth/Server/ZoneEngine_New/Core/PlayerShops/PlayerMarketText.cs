namespace ZoneEngine_New.Core.PlayerShops
{
    using System;
    using System.Collections.Generic;
    using System.Numerics;

    /// <summary>A lowercased word of a name or search, with the set of letters and digits in it.</summary>
    internal readonly record struct PlayerMarketWord(string Text, ulong Letters);

    /// <summary>
    /// The market search's fuzzy text match. The whole text inside the item, shop or owner name matches best (the plain
    /// search). Otherwise every word of the text must match some word of the three names, in any order: a word that holds
    /// it ("symb" finds Symbiant), a word it starts with that the item data abbreviates ("energy" finds "Melee Ener
    /// Cluster"), or a word or word start a typo or two away ("symbaint", "artilery"). Closer matches rank first.
    /// </summary>
    internal static class PlayerMarketText
    {
        /// <summary>The text inside a name, as the plain search finds it; any other match ranks higher (worse).</summary>
        internal const int Exact = 0;

        /// <summary>No match.</summary>
        internal const int None = -1;

        /// <summary>The shortest name word read as an abbreviation of a longer search word ("Ener", "Hydr").</summary>
        const int MinAbbreviation = 4;

        /// <summary>An abbreviation's cost: as two typos, so one typo ("nanoclster" for NanoCluster) ranks before "Nano".</summary>
        const int Abbreviation = 2;

        /// <summary>The shortest search word given a typo; shorter words match too much with one.</summary>
        const int MinTypoWord = 4;

        /// <summary>A search word this long or longer is given two typos.</summary>
        const int TwoTypoWord = 8;

        /// <summary>The lowercased letter-and-digit runs of a name: "MG / SMG Cluster - Bright (Eye)" is mg smg cluster bright eye.</summary>
        internal static PlayerMarketWord[] Split(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return [];
            var words = new List<PlayerMarketWord>();
            int start = -1;
            for (int i = 0; i <= text.Length; i++)
            {
                bool letter = i < text.Length && char.IsLetterOrDigit(text[i]);
                if (letter && start < 0)
                    start = i;
                else if (!letter && start >= 0)
                {
                    string word = text[start..i].ToLowerInvariant();
                    words.Add(new PlayerMarketWord(word, Letters(word)));
                    start = -1;
                }
            }
            return words.ToArray();
        }

        /// <summary>
        /// A listing's item, shop and owner names, lowercased and joined by newlines, which no search text holds (it is
        /// printable ASCII), so a search text found in it lies inside one of the names.
        /// </summary>
        internal static string Names(string itemName, string? shopName, string? ownerName) =>
            (itemName + "\n" + shopName + "\n" + ownerName).ToLowerInvariant();

        /// <summary>a-z and 0-9 each their own bit; anything else shares the top bit.</summary>
        static ulong Letters(string word)
        {
            ulong letters = 0;
            foreach (char c in word)
                letters |= c is >= 'a' and <= 'z' ? 1UL << (c - 'a') : c is >= '0' and <= '9' ? 1UL << (26 + c - '0') : 1UL << 63;
            return letters;
        }

        /// <summary>
        /// How well the text matches a listing, lower is closer: <see cref="Exact"/>, else 1 plus every search word's cost
        /// (0 inside a word, else its typos, or 2 an abbreviation), or <see cref="None"/>. <paramref name="lowered"/> is the
        /// search text lowercased and <paramref name="query"/> its <see cref="Split"/>.
        /// </summary>
        internal static int Rank(string lowered, PlayerMarketWord[] query, PlayerMarketListing listing)
        {
            if (listing.Names.Contains(lowered, StringComparison.Ordinal))
                return Exact;
            if (query.Length == 0)
                return None;
            int rank = 1;
            foreach (PlayerMarketWord word in query)
            {
                int cost = Cost(word, listing.Words);
                if (cost == None)
                    return None;
                rank += cost;
            }
            return rank;
        }

        /// <summary>The search word's cheapest match among the name words, or <see cref="None"/>.</summary>
        static int Cost(PlayerMarketWord query, PlayerMarketWord[] words)
        {
            string q = query.Text;
            int typos = q.Length < MinTypoWord ? 0 : q.Length < TwoTypoWord ? 1 : 2;
            int best = None;
            foreach (PlayerMarketWord name in words)
            {
                string w = name.Text;
                if (w.Contains(q, StringComparison.Ordinal))
                    return 0;
                if (best is None or > Abbreviation && w.Length >= MinAbbreviation && q.StartsWith(w, StringComparison.Ordinal))
                {
                    best = Abbreviation;
                    continue;
                }
                // Each letter of the search word that the name word lacks takes at least one edit.
                if (typos == 0 || BitOperations.PopCount(query.Letters & ~name.Letters) > typos)
                    continue;
                int limit = best == None ? typos : Math.Min(typos, best - 1);
                if (limit < 1)
                    continue;
                int distance = Distance(q, w, limit);
                if (distance > limit && w.Length > q.Length)
                    distance = Distance(q, w.AsSpan(0, q.Length), limit);
                if (distance <= limit)
                    best = distance;
            }
            return best;
        }

        /// <summary>
        /// Edits (insert, delete, change, swap two neighbours) from one word to the other, or <paramref name="limit"/> + 1
        /// once it is sure to be more than the limit.
        /// </summary>
        internal static int Distance(ReadOnlySpan<char> a, ReadOnlySpan<char> b, int limit)
        {
            if (Math.Abs(a.Length - b.Length) > limit || b.Length > 64)
                return limit + 1;
            Span<int> before = stackalloc int[b.Length + 1];
            Span<int> previous = stackalloc int[b.Length + 1];
            Span<int> current = stackalloc int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++)
                previous[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                int rowBest = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    int value = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost);
                    if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                        value = Math.Min(value, before[j - 2] + 1);
                    current[j] = value;
                    rowBest = Math.Min(rowBest, value);
                }
                if (rowBest > limit)
                    return limit + 1;
                Span<int> spare = before;
                before = previous;
                previous = current;
                current = spare;
            }
            return Math.Min(previous[b.Length], limit + 1);
        }
    }
}
