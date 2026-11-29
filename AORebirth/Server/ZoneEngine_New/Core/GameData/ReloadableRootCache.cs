namespace ZoneEngine_New.Core.GameData
{
    using System;
    using System.Collections.Concurrent;
    using System.IO;

    using AORebirth.Modules.Content;

    /// <summary>
    /// A GameData catalog loaded on first use per GameData root and swapped whole by a reload: a reader takes
    /// <see cref="For"/> once per lookup and sees the old snapshot or the new one, never a mix. A reload whose load throws
    /// keeps the current snapshot and reports why. The load reads files, so <see cref="Reload"/> never runs on a tick.
    /// </summary>
    public sealed class ReloadableRootCache<T>
        where T : class
    {
        readonly ConcurrentDictionary<string, Holder> _byRoot = new(StringComparer.OrdinalIgnoreCase);
        readonly Func<string, T> _load;
        readonly Func<T, int> _count;
        readonly T? _firstLoadFallback;

        /// <param name="load">Reads the catalog for a GameData root; throws when the files do not read or parse.</param>
        /// <param name="count">The entry count a reload reports.</param>
        /// <param name="firstLoadFallback">
        /// What <see cref="For"/> keeps when the first load throws; null lets the exception reach the caller each time.
        /// </param>
        public ReloadableRootCache(Func<string, T> load, Func<T, int> count, T? firstLoadFallback = null)
        {
            _load = load ?? throw new ArgumentNullException(nameof(load));
            _count = count ?? throw new ArgumentNullException(nameof(count));
            _firstLoadFallback = firstLoadFallback;
        }

        /// <summary>The current catalog for <paramref name="gameDataRoot"/>, loading it the first time.</summary>
        public T For(string gameDataRoot)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(gameDataRoot);
            return _byRoot.GetOrAdd(gameDataRoot, root => new Holder(FirstLoad(root))).Current;
        }

        T FirstLoad(string root)
        {
            if (_firstLoadFallback == null)
                return _load(root);

            try
            {
                return _load(root);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or System.Text.Json.JsonException or InvalidDataException or NotSupportedException)
            {
                return _firstLoadFallback;
            }
        }

        /// <summary>
        /// Loads <paramref name="gameDataRoot"/>'s catalog again and swaps it in. A load that throws keeps the current
        /// catalog. Never on a playfield tick.
        /// </summary>
        public GameDataReloadResult Reload(string gameDataRoot, string name, string fileName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(gameDataRoot);
            T loaded;
            try
            {
                loaded = _load(gameDataRoot);
            }
            catch (Exception exception)
            {
                int kept = _byRoot.TryGetValue(gameDataRoot, out Holder? old) ? _count(old.Current) : 0;
                return new GameDataReloadResult(name, false, kept, [fileName + ": " + exception.Message]);
            }

            Holder holder = _byRoot.GetOrAdd(gameDataRoot, _ => new Holder(loaded));
            holder.Current = loaded;
            return new GameDataReloadResult(name, true, _count(loaded), []);
        }

        sealed class Holder(T current)
        {
            volatile T _current = current;

            public T Current
            {
                get => _current;
                set => _current = value;
            }
        }
    }

    /// <summary>
    /// The runtime GameData's copy of a catalog a player takes once, at login (skills, perks, perk actions, research).
    /// <see cref="Current"/> loads it on first use with the catalog's own fallback; <see cref="Reload"/> swaps a fresh
    /// copy in whole, so the next player who logs in takes the new one while everyone online keeps the copy they logged
    /// in with, as after a restart. A reload whose load throws keeps the current copy.
    /// </summary>
    public sealed class ReloadableRuntimeCatalog<T>
        where T : class
    {
        readonly Func<string, T> _firstLoad;
        readonly Func<string, T> _load;
        readonly Func<T, int> _count;
        readonly object _sync = new();
        volatile T? _current;

        /// <param name="firstLoad">The first load; never throws (the catalog logs and falls back to empty).</param>
        /// <param name="load">A reload's load; throws when the files do not read, parse or validate.</param>
        /// <param name="count">The entry count a reload reports.</param>
        public ReloadableRuntimeCatalog(Func<string, T> firstLoad, Func<string, T> load, Func<T, int> count)
        {
            _firstLoad = firstLoad ?? throw new ArgumentNullException(nameof(firstLoad));
            _load = load ?? throw new ArgumentNullException(nameof(load));
            _count = count ?? throw new ArgumentNullException(nameof(count));
        }

        public T Current
        {
            get
            {
                T? current = _current;
                if (current != null)
                    return current;
                lock (_sync)
                    return _current ??= _firstLoad(AORebirth.Core.GameData.GameDataPaths.ResolveRuntimeRoot());
            }
        }

        /// <summary>Loads <paramref name="gameDataRoot"/>'s files again and swaps them in. Never on a playfield tick.</summary>
        public GameDataReloadResult Reload(string gameDataRoot, string name, string fileNames)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(gameDataRoot);
            T loaded;
            try
            {
                loaded = _load(gameDataRoot);
            }
            catch (Exception exception)
            {
                T? old = _current;
                return new GameDataReloadResult(name, false, old == null ? 0 : _count(old), [fileNames + ": " + exception.Message]);
            }

            lock (_sync)
                _current = loaded;
            return new GameDataReloadResult(name, true, _count(loaded), []);
        }
    }
}
