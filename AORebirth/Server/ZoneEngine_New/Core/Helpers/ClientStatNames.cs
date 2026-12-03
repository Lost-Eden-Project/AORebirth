namespace ZoneEngine_New.Core.Helpers
{
    using System.Collections.Generic;
    using System.IO;
    using System.Text.Json;

    using ZoneEngine_New.Core.Characters;

    /// <summary>
    /// The client's short stat names (GameData Text.json, category <see cref="ClientFeedback.StatNameCategory"/>, e.g. 1
    /// "Max Health"), for server-written text that names a stat. A stat the table lacks falls back to its enum name.
    /// </summary>
    public sealed class ClientStatNames
    {
        readonly IReadOnlyDictionary<int, string> _names;

        ClientStatNames(IReadOnlyDictionary<int, string> names) => _names = names;

        public string Name(int stat) => _names.TryGetValue(stat, out string? name) ? name : ((CharacterStat)stat).ToString();

        /// <summary>Reads Text.json under <paramref name="gameDataRoot"/>; a missing file gives the enum names only.</summary>
        public static ClientStatNames Load(string gameDataRoot)
        {
            var names = new Dictionary<int, string>();
            string path = Path.Combine(gameDataRoot, "Text.json");
            if (!File.Exists(path))
                return new ClientStatNames(names);
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (JsonElement entry in document.RootElement.EnumerateArray())
            {
                if (entry.TryGetProperty("category", out JsonElement category) && category.GetInt32() == ClientFeedback.StatNameCategory
                    && entry.TryGetProperty("id", out JsonElement id) && entry.TryGetProperty("text", out JsonElement text)
                    && !string.IsNullOrEmpty(text.GetString()))
                    names.TryAdd(id.GetInt32(), text.GetString()!);
            }

            return new ClientStatNames(names);
        }
    }
}
