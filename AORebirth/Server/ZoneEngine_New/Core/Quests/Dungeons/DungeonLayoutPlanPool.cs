namespace ZoneEngine_New.Core.Quests.Dungeons
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Security.Cryptography;
    using System.Threading.Tasks;

    using ZoneEngine_New.Core.Logging;

    /// <summary>
    /// A frozen layout search result: the seed and floor size whose planned layout put <see cref="Miss"/> rooms per floor
    /// outside the requested range (0: inside it), for <see cref="StyleId"/>.
    /// </summary>
    internal readonly record struct LayoutPlanSearch(int Seed, int StyleId, int FloorSize, int Miss);

    /// <summary>
    /// Layout plans searched before anyone accepts. Planning a mission's dungeon generates up to ten layouts to find a
    /// floor size whose room count lands in the layout's range (20-155 ms measured live), and acceptance runs on the
    /// playfield tick. The pool keeps a few ready plans per distinct layout request, searched on the thread pool with
    /// the same randomness the tick-side search uses; an accept that finds one generates nothing on the tick. A layout
    /// request seen for the first time is searched on the tick as before and starts filling, so from the second accept
    /// of that request on the tick is spared. Plans are consumed once. <see cref="Clear"/> drops everything when the
    /// definitions or styles behind them reload.
    /// </summary>
    internal sealed class DungeonLayoutPlanPool
    {
        /// <summary>Everything a planned layout's room count depends on: the layout block's fields, resolved for its quality.</summary>
        internal readonly record struct Key(string Styles, int Floors, int Lowest, int Highest, int FloorHeight, int LockedDoorChancePercent)
        {
            /// <summary><see cref="Styles"/> parsed back into the style ids the seed picks from.</summary>
            public int[] StyleIds()
            {
                string[] parts = Styles.Split(',', StringSplitOptions.RemoveEmptyEntries);
                var ids = new int[parts.Length];
                for (int i = 0; i < parts.Length; i++)
                    ids[i] = int.Parse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture);
                return ids;
            }

            public static string StylesText(int[] styles) => string.Join(',', Array.ConvertAll(styles, s => s.ToString(CultureInfo.InvariantCulture)));
        }

        /// <summary>Ready plans kept per layout request; a take below this starts a refill.</summary>
        public const int DepthPerKey = 4;

        /// <summary>Distinct layout requests remembered; beyond this, new ones are searched on the tick every time.</summary>
        public const int MaxKeys = 64;

        readonly object _sync = new();
        readonly Dictionary<Key, Queue<LayoutPlanSearch>> _ready = new();
        readonly HashSet<Key> _filling = new();
        readonly Func<Key, int, LayoutPlanSearch?> _search;
        readonly Action<Action> _schedule;
        readonly IZoneLogger? _logger;

        /// <param name="search">The tick-side search for one request and starting seed; null when it cannot plan (the fill stops).</param>
        /// <param name="schedule">Runs a fill off the caller's thread; the thread pool by default. Tests pass a synchronous runner.</param>
        public DungeonLayoutPlanPool(Func<Key, int, LayoutPlanSearch?> search, IZoneLogger? logger, Action<Action>? schedule = null)
        {
            ArgumentNullException.ThrowIfNull(search);
            _search = search;
            _logger = logger;
            _schedule = schedule ?? (work => _ = Task.Run(work));
        }

        /// <summary>Ready plans for <paramref name="key"/> right now.</summary>
        public int ReadyCount(Key key)
        {
            lock (_sync)
                return _ready.TryGetValue(key, out Queue<LayoutPlanSearch>? queue) ? queue.Count : 0;
        }

        /// <summary>
        /// A ready plan for <paramref name="key"/>, taken out of the pool. False when none is ready; the request is then
        /// remembered and a fill starts so later accepts find one.
        /// </summary>
        public bool TryTake(Key key, out LayoutPlanSearch plan)
        {
            bool fill = false;
            lock (_sync)
            {
                if (!_ready.TryGetValue(key, out Queue<LayoutPlanSearch>? queue))
                {
                    plan = default;
                    if (_ready.Count >= MaxKeys)
                        return false;
                    queue = new Queue<LayoutPlanSearch>(DepthPerKey);
                    _ready[key] = queue;
                }

                bool taken = queue.TryDequeue(out plan);
                if (queue.Count < DepthPerKey && _filling.Add(key))
                    fill = true;
                if (fill)
                    _schedule(() => Fill(key));
                return taken;
            }
        }

        /// <summary>Drops every ready plan: the definitions or styles they were searched against changed.</summary>
        public void Clear()
        {
            lock (_sync)
                _ready.Clear();
        }

        void Fill(Key key)
        {
            try
            {
                while (true)
                {
                    lock (_sync)
                    {
                        // Cleared while filling: this request is no longer wanted.
                        if (!_ready.TryGetValue(key, out Queue<LayoutPlanSearch>? queue) || queue.Count >= DepthPerKey)
                            return;
                    }

                    LayoutPlanSearch? found = _search(key, RandomNumberGenerator.GetInt32(int.MaxValue));
                    if (found == null)
                        return;

                    lock (_sync)
                    {
                        if (_ready.TryGetValue(key, out Queue<LayoutPlanSearch>? queue) && queue.Count < DepthPerKey)
                            queue.Enqueue(found.Value);
                    }
                }
            }
            catch (Exception exception)
            {
                _logger?.Error(exception, "Dungeon layout plans for styles " + key.Styles + " could not be prepared; accepts search on the tick");
            }
            finally
            {
                lock (_sync)
                    _filling.Remove(key);
            }
        }
    }
}
