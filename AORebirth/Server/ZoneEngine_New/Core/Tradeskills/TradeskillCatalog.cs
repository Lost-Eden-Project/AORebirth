namespace ZoneEngine_New.Core.Tradeskills
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Text.Json.Serialization;

    /// <summary>
    /// Tradeskill recipes: an item (Source) combined with another (Target) makes a Result. Live keeps recipes on the
    /// server only (the RDB says nothing about what two items make), so they come from <c>Tradeskills.json</c> in the
    /// GameData root (the CellAO tradeskill table, then captured and hand-checked recipes). An item matches a recipe id
    /// by its low or its high template id, or by lying in one of the recipe's item-line spans (resolved by
    /// <see cref="TradeskillService"/> against ItemGroups.csv). Recipes carry no XP: Gameplay.json xp.tradeskillGrantsXp decides it.
    /// </summary>
    public sealed class TradeskillCatalog
    {
        public const string FileName = "Tradeskills.json";

        static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Converters = { new JsonStringEnumConverter() }
        };

        public static readonly TradeskillCatalog Empty = new(Array.Empty<TradeskillRecipe>());

        readonly TradeskillRecipe[] _all;
        readonly TradeskillRecipe[] _recipes;
        readonly Dictionary<int, List<(TradeskillRecipe Recipe, HashSet<int> Targets)>> _bySource = new();
        readonly HashSet<int> _sourceIds = new();
        readonly HashSet<int> _targetIds = new();
        readonly string[] _problems;

        /// <summary>Recipes with their plain ids only: any <see cref="TradeskillRecipe.SourceSpans"/> / TargetSpans are left out.</summary>
        public TradeskillCatalog(IEnumerable<TradeskillRecipe> recipes)
            : this(recipes, resolveSpan: null)
        {
        }

        /// <summary>
        /// Recipes whose spans <paramref name="resolveSpan"/> turns into the templates they cover (team request 55): it gets
        /// a span's two ends and returns the templates, or null with the reason when the span is refused. A refused span
        /// matches nothing and is listed in <see cref="Problems"/>; the recipe's plain ids and other spans still match.
        /// </summary>
        public TradeskillCatalog(IEnumerable<TradeskillRecipe> recipes, SpanResolver? resolveSpan)
        {
            ArgumentNullException.ThrowIfNull(recipes);
            _all = recipes.Where(r => r != null).ToArray();
            var problems = new List<string>();
            var kept = new List<TradeskillRecipe>(_all.Length);
            foreach (TradeskillRecipe recipe in _all)
            {
                if (recipe.Result.LowId <= 0)
                    continue;
                HashSet<int> sources = Ids(recipe, recipe.Source, recipe.SourceSpans, nameof(TradeskillRecipe.SourceSpans), resolveSpan, problems);
                HashSet<int> targets = Ids(recipe, recipe.Target, recipe.TargetSpans, nameof(TradeskillRecipe.TargetSpans), resolveSpan, problems);
                if (sources.Count == 0 || targets.Count == 0)
                    continue;
                kept.Add(recipe);
                foreach (int id in sources)
                {
                    if (!_bySource.TryGetValue(id, out List<(TradeskillRecipe, HashSet<int>)>? list))
                        _bySource[id] = list = new List<(TradeskillRecipe, HashSet<int>)>();
                    list.Add((recipe, targets));
                    _sourceIds.Add(id);
                    if (recipe.AnyOrder) _targetIds.Add(id);
                }
                foreach (int id in targets)
                {
                    _targetIds.Add(id);
                    if (recipe.AnyOrder) _sourceIds.Add(id);
                }
            }

            _recipes = kept.ToArray();
            _problems = problems.ToArray();
        }

        /// <summary>
        /// The templates of the span <paramref name="first"/>..<paramref name="second"/>, or null with
        /// <paramref name="refusal"/> saying why it is refused.
        /// </summary>
        public delegate IReadOnlyCollection<int>? SpanResolver(int first, int second, out string refusal);

        /// <summary>The same recipes, their spans resolved by <paramref name="resolveSpan"/>.</summary>
        public TradeskillCatalog WithSpans(SpanResolver resolveSpan) => new(_all, resolveSpan);

        /// <summary>Spans refused when the spans were resolved (none without a resolver: spans are simply left out).</summary>
        public IReadOnlyList<string> Problems => _problems;

        static HashSet<int> Ids(TradeskillRecipe recipe, int[]? ids, int[][]? spans, string field, SpanResolver? resolveSpan,
            List<string> problems)
        {
            var set = new HashSet<int>(ids ?? Array.Empty<int>());
            if (spans == null || spans.Length == 0 || resolveSpan == null)
                return set;
            foreach (int[]? span in spans)
            {
                IReadOnlyCollection<int>? covered = null;
                string refusal;
                if (span == null || span.Length != 2 || span[0] <= 0 || span[1] <= 0)
                    refusal = "a span is two template ids";
                else
                    covered = resolveSpan(span[0], span[1], out refusal);
                if (covered == null)
                {
                    problems.Add(FileName + " recipe " + (string.IsNullOrEmpty(recipe.Key) ? recipe.Name ?? "?" : recipe.Key) + ": "
                        + field + " [" + (span == null ? string.Empty : string.Join(", ", span)) + "] refused: " + refusal);
                    continue;
                }
                set.UnionWith(covered);
            }

            return set;
        }

        public int Count => _recipes.Length;

        public IReadOnlyList<TradeskillRecipe> Recipes => _recipes;

        /// <summary>
        /// The recipe for <paramref name="source"/> used on <paramref name="target"/> (each given as low and high id).
        /// <paramref name="swapped"/> is true when the items match the recipe's Target and Source the other way round
        /// (allowed only for <see cref="TradeskillRecipe.AnyOrder"/> recipes). Earlier recipes win.
        /// </summary>
        public bool TryMatch(int sourceLow, int sourceHigh, int targetLow, int targetHigh, out TradeskillRecipe recipe, out bool swapped)
        {
            TradeskillRecipe? forward = First(sourceLow, sourceHigh, targetLow, targetHigh, anyOrderOnly: false);
            TradeskillRecipe? reverse = First(targetLow, targetHigh, sourceLow, sourceHigh, anyOrderOnly: true);
            if (forward != null && (reverse == null || forward.Order <= reverse.Order))
            {
                recipe = forward;
                swapped = false;
                return true;
            }

            recipe = reverse!;
            swapped = reverse != null;
            return swapped;
        }

        /// <summary>Whether some recipe takes an item with these ids as its source / target (the window's counters).</summary>
        public bool CanBeSource(int low, int high) => _sourceIds.Contains(low) || _sourceIds.Contains(high);

        public bool CanBeTarget(int low, int high) => _targetIds.Contains(low) || _targetIds.Contains(high);

        TradeskillRecipe? First(int sourceLow, int sourceHigh, int targetLow, int targetHigh, bool anyOrderOnly)
        {
            TradeskillRecipe? best = null;
            foreach (int id in sourceLow == sourceHigh ? new[] { sourceLow } : new[] { sourceLow, sourceHigh })
            {
                if (!_bySource.TryGetValue(id, out List<(TradeskillRecipe Recipe, HashSet<int> Targets)>? list))
                    continue;
                foreach ((TradeskillRecipe recipe, HashSet<int> targets) in list)
                {
                    if (anyOrderOnly && !recipe.AnyOrder)
                        continue;
                    if (!targets.Contains(targetLow) && !targets.Contains(targetHigh))
                        continue;
                    if (best == null || recipe.Order < best.Order)
                        best = recipe;
                    break;
                }
            }

            return best;
        }

        public const string ReloadName = "Tradeskills";

        /// <summary>
        /// Reads <see cref="FileName"/> from the GameData root, through the GameData override folder; a missing file is
        /// empty. A file that does not parse throws.
        /// </summary>
        public static TradeskillCatalog Load(string gameDataRoot, Action<string>? log = null)
        {
            string path = AORebirth.Core.GameData.GameDataPaths.ResolveFile(gameDataRoot, FileName);
            if (!File.Exists(path))
            {
                log?.Invoke(FileName + " not found at " + path);
                return Empty;
            }

            TradeskillFile? file = JsonSerializer.Deserialize<TradeskillFile>(File.ReadAllText(path), JsonOptions);
            var recipes = new List<TradeskillRecipe>();
            foreach (TradeskillRecipe recipe in file?.Recipes ?? new List<TradeskillRecipe>())
            {
                recipe.Order = recipes.Count;
                recipe.Origin = FileName;
                recipes.Add(recipe);
            }

            log?.Invoke(FileName + ": " + recipes.Count + " recipes from " + path);
            return new TradeskillCatalog(recipes);
        }

        public static TradeskillCatalog Parse(string json)
        {
            TradeskillFile? file = JsonSerializer.Deserialize<TradeskillFile>(json, JsonOptions);
            List<TradeskillRecipe> recipes = file?.Recipes ?? new List<TradeskillRecipe>();
            for (int i = 0; i < recipes.Count; i++)
                recipes[i].Order = i;
            return new TradeskillCatalog(recipes);
        }

        sealed class TradeskillFile
        {
            public List<TradeskillRecipe> Recipes { get; set; } = new();
        }
    }

    /// <summary>How the result's quality is chosen.</summary>
    public enum TradeskillResultQl
    {
        /// <summary>The target's QL, plus bumps from skill above the requirement (CellAO: the implant's QL).</summary>
        Target,

        /// <summary>The source's QL.</summary>
        Source,

        /// <summary><see cref="TradeskillRecipe.FixedQl"/> (live Arete combines grant QL 1).</summary>
        Fixed
    }

    public sealed class TradeskillRecipe
    {
        /// <summary>"&lt;source&gt;&gt;&lt;target&gt;"; the capture tool replaces only the keys it made.</summary>
        public string Key { get; set; } = string.Empty;

        public string? Name { get; set; }

        /// <summary>Template ids (low or high) any of which makes an item this recipe's Source.</summary>
        public int[] Source { get; set; } = Array.Empty<int>();

        public int[] Target { get; set; } = Array.Empty<int>();

        /// <summary>
        /// Item-line spans that also make an item this recipe's Source (team request 55): each is two template ids of one
        /// ItemGroups.csv line, <c>[first, second]</c> in either order, and covers every template of that line from the
        /// lower end's QL through the higher end's (the line sorted by QL, then id, as result bands are). An item matches
        /// when its low or high id is in Source or in any span. Two ends not in one line are refused at load.
        /// </summary>
        public int[][] SourceSpans { get; set; } = Array.Empty<int[]>();

        /// <summary>Item-line spans that also make an item this recipe's Target; as <see cref="SourceSpans"/>.</summary>
        public int[][] TargetSpans { get; set; } = Array.Empty<int[]>();

        /// <summary>The items may go in either order (live Arete combines accept both drags).</summary>
        public bool AnyOrder { get; set; }

        public TradeskillResult Result { get; set; } = new();

        public TradeskillResultQl ResultQl { get; set; } = TradeskillResultQl.Target;

        public int FixedQl { get; set; } = 1;

        public bool ConsumeSource { get; set; }

        public bool ConsumeTarget { get; set; }

        /// <summary>The target must be at least this QL (CellAO MinTarget, tier armour); 0 = any.</summary>
        public int MinTargetQl { get; set; }

        /// <summary>
        /// How far below the target's QL the source may be, in percent of the target's QL (CellAO QlRangePercent;
        /// 1 means the source must be at least the target's QL); 0 = no check.
        /// </summary>
        public int QlRangePercent { get; set; }

        public List<TradeskillSkill> Skills { get; set; } = new();

        /// <summary>Most QL bumps; implant recipes are also capped by the implant's QL tier.</summary>
        public int MaxBump { get; set; }

        public bool Implant { get; set; }

        public string? Provenance { get; set; }

        public string? Evidence { get; set; }

        /// <summary>Position in the load order: lower wins when two recipes match.</summary>
        [JsonIgnore]
        public int Order { get; set; }

        [JsonIgnore]
        public string Origin { get; set; } = string.Empty;
    }

    public sealed class TradeskillResult
    {
        public int LowId { get; set; }

        public int HighId { get; set; }
    }

    public sealed class TradeskillSkill
    {
        /// <summary>Skill stat id: ME 125, EE 126, Tutoring 141, QFT 157, WS 158, PT 159, NP 160, CL 161, Psy 162, Chem 163, B&amp;E 165.</summary>
        public int Stat { get; set; }

        /// <summary>Skill needed as a percentage of the target's QL (250 = 2.5 x QL).</summary>
        public int Percent { get; set; }

        /// <summary>Skill points above the requirement per extra result QL; 0 = no bumps.</summary>
        public int PerBump { get; set; }
    }
}
