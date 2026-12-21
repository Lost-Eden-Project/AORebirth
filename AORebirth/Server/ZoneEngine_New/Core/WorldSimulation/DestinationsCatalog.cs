namespace ZoneEngine_New.Core.WorldSimulation
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;

    using AODB.Common.RDBObjects;

    using AORebirth.Core.GameData;

    /// <summary>
    /// Process-wide sparse Destinations maps keyed by playfield id (wall landing lines).
    /// Loaded lazily from Destinations.dat (raw RDBPlayfield / resource 1000001 payload), which also gives each
    /// playfield's name.
    /// </summary>
    public sealed class DestinationsCatalog
    {
        public static DestinationsCatalog Instance { get; } = new DestinationsCatalog();

        readonly object _sync = new();
        readonly Dictionary<int, Dictionary<byte, PlayfieldDestination>> _byPlayfield = new();
        // The record's name, "" when the playfield has no file or the record names nothing.
        readonly Dictionary<int, string> _names = new();
        string? _rootPath;

        public void ConfigureRoot(string gameDataRoot)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(gameDataRoot);
            lock (_sync)
            {
                _rootPath = gameDataRoot;
                _byPlayfield.Clear();
                _names.Clear();
            }
        }

        /// <summary>
        /// The Playfields reload: drops the cached Destinations.dat of every playfield <paramref name="keep"/> does not hold,
        /// so its next use reads the file again (through the override folder).
        /// </summary>
        public void ForgetAllExcept(IReadOnlySet<int> keep)
        {
            ArgumentNullException.ThrowIfNull(keep);
            lock (_sync)
            {
                foreach (int playfieldId in _byPlayfield.Keys.ToArray())
                {
                    if (!keep.Contains(playfieldId))
                        _byPlayfield.Remove(playfieldId);
                }

                foreach (int playfieldId in _names.Keys.ToArray())
                {
                    if (!keep.Contains(playfieldId))
                        _names.Remove(playfieldId);
                }
            }
        }

        public bool TryGetDestination(
            int playfieldId,
            byte destinationIndex,
            out PlayfieldDestination? destination)
        {
            destination = null;
            Dictionary<byte, PlayfieldDestination>? map = GetOrLoad(playfieldId);
            if (map == null)
                return false;

            return map.TryGetValue(destinationIndex, out destination) && destination != null;
        }

        /// <summary>
        /// The playfield's name as its RDBPlayfield record gives it (<c>Omni-1 Trade</c>); null when it has no
        /// Destinations.dat (a generated dungeon or copy) or the record names nothing.
        /// </summary>
        public string? PlayfieldName(int playfieldId)
        {
            lock (_sync)
            {
                if (!_names.TryGetValue(playfieldId, out string? name))
                {
                    if (string.IsNullOrEmpty(_rootPath))
                        return null;

                    (Dictionary<byte, PlayfieldDestination> loaded, name) = TryLoadFromFile(ResolvePath(playfieldId));
                    _byPlayfield.TryAdd(playfieldId, loaded);
                    _names[playfieldId] = name;
                }

                return name.Length > 0 ? name : null;
            }
        }

        public void Register(int playfieldId, Dictionary<byte, PlayfieldDestination> destinations)
        {
            ArgumentNullException.ThrowIfNull(destinations);
            lock (_sync)
                _byPlayfield[playfieldId] = destinations;
        }

        Dictionary<byte, PlayfieldDestination>? GetOrLoad(int playfieldId)
        {
            lock (_sync)
            {
                if (_byPlayfield.TryGetValue(playfieldId, out Dictionary<byte, PlayfieldDestination>? cached))
                    return cached;

                if (string.IsNullOrEmpty(_rootPath))
                    return null;

                (Dictionary<byte, PlayfieldDestination> loaded, string name) = TryLoadFromFile(ResolvePath(playfieldId));
                _byPlayfield[playfieldId] = loaded;
                _names[playfieldId] = name;
                return loaded;
            }
        }

        string ResolvePath(int playfieldId)
            => GameDataPaths.ResolveFile(_rootPath!, GameDataPaths.PlayfieldDestinationsRelativePath(playfieldId));

        static (Dictionary<byte, PlayfieldDestination> Destinations, string Name) TryLoadFromFile(string path)
        {
            var result = new Dictionary<byte, PlayfieldDestination>();
            string name = string.Empty;
            if (!File.Exists(path))
                return (result, name);

            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length == 0)
                    return (result, name);

                RDBPlayfield? record = DeserializePlayfield(bytes);
                name = record?.Name?.Trim('\0', ' ') ?? string.Empty;
                if (record?.Destinations == null)
                    return (result, name);

                // AODB 1.0.7+ keys Destinations by DestinationId = (lineIndex << 16) | playfieldId.
                // Wall borders and LineTeleport look up by that lineIndex (same as AODB 1.0.6
                // Dictionary<byte, Destination> keys). Do not re-number by foreach order —
                // Destinations.dat is not sorted by line index (e.g. playfield 800).
                foreach (KeyValuePair<int, Destination> pair in record.Destinations)
                {
                    Destination src = pair.Value;
                    if (src == null)
                        continue;

                    int lineIndex = src.DestinationId >> 16;
                    if (lineIndex < 1 || lineIndex > byte.MaxValue)
                    {
                        // Legacy / unexpected ids: keep only when the dictionary key is already a byte index.
                        if (pair.Key < 1 || pair.Key > byte.MaxValue)
                            continue;

                        lineIndex = pair.Key;
                    }

                    result[(byte)lineIndex] = new PlayfieldDestination
                    {
                        DestinationId = src.DestinationId,
                        StartX = src.StartX,
                        StartY = src.StartY,
                        StartZ = src.StartZ,
                        EndX = src.EndX,
                        EndY = src.EndY,
                        EndZ = src.EndZ
                    };
                }
            }
            catch
            {
                // Missing/corrupt Destinations.dat → empty map (wall landings fail soft).
            }

            return (result, name);
        }

        static RDBPlayfield? DeserializePlayfield(byte[] payload)
        {
            RDBPlayfield? best = null;
            long bestRemaining = long.MaxValue;
            int[] offsets = ResolveDeserializeOffsets(payload);
            for (int i = 0; i < offsets.Length; i++)
            {
                int offset = offsets[i];
                if (offset < 0 || offset >= payload.Length)
                    continue;

                try
                {
                    var record = new RDBPlayfield();
                    using var stream = new MemoryStream(payload, offset, payload.Length - offset, writable: false);
                    using var reader = new BinaryReader(stream);
                    record.Deserialize(reader);
                    long remaining = stream.Length - stream.Position;
                    if (remaining < bestRemaining)
                    {
                        best = record;
                        bestRemaining = remaining;
                        if (remaining == 0)
                            return record;
                    }
                }
                catch
                {
                    // Wrong header offset is common; try the next one.
                }
            }

            return best;
        }

        /// <summary>
        /// RDBDataExtractor may leave type+id+version (12 bytes) on Destinations.dat.
        /// Same offset preference as GameDataStore geometry loads.
        /// </summary>
        static int[] ResolveDeserializeOffsets(byte[] payload)
        {
            if (payload.Length < 8)
                return new[] { 0 };

            uint typeId = unchecked((uint)BitConverter.ToInt32(payload, 0));
            bool looksLikeRdbHeader =
                typeId is >= 0x000F4200 and <= 0x000F42FF
                or >= 0x000F6900 and <= 0x000F69FF
                or 0x000FDE97;

            if (!looksLikeRdbHeader)
                return new[] { 0 };

            return new[] { 12, 8, 0 };
        }
    }
}
