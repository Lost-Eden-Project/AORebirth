namespace ZoneEngine_New.Core.WorldSimulation
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Nodes;

    using LostEden.Protocol.GameData;

    /// <summary>
    /// Edits TeleportRoutes.json text for the door editor: sets, disables or clears the route of one statel and writes the
    /// file back one route per line, as it is kept. Every other row is kept exactly (its properties and their order).
    /// The result always parses and builds (<see cref="TeleportDestinationCatalog"/>): an edit that would not is refused
    /// and nothing is returned to write.
    /// </summary>
    public static class TeleportRoutesFile
    {
        static readonly JsonDocumentOptions ReadOptions = new()
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = false };

        /// <summary>A route to a door of another playfield: the only door target the engine follows (0xC0nnPPPP).</summary>
        public static bool IsSupportedDoorTarget(int destinationPlayfield, int destinationType, uint destinationInstance)
            => destinationType == (int)IdentityType.Door
               && destinationPlayfield > 0 && destinationPlayfield <= 0xFFFF
               && (destinationInstance & 0xFF000000u) == 0xC0000000u
               && (destinationInstance & 0xFFFFu) == (uint)destinationPlayfield;

        /// <summary>
        /// <paramref name="json"/> with every row of <paramref name="route"/>'s statel replaced by <paramref name="route"/>.
        /// </summary>
        public static string Set(string json, TeleportRoute route)
        {
            ArgumentNullException.ThrowIfNull(route);
            Validate(route);
            List<JsonNode> rows = ReadRows(json);
            rows.RemoveAll(row => SameStatel(row, route.Playfield, route.StatelType, route.StatelInstance));
            rows.Add(ToNode(route));
            return WriteChecked(rows, NewLineOf(json));
        }

        /// <summary><paramref name="json"/> without any row for the statel; <paramref name="removed"/> is false when it had none.</summary>
        public static string Clear(string json, int playfield, int statelType, uint statelInstance, out bool removed)
        {
            List<JsonNode> rows = ReadRows(json);
            removed = rows.RemoveAll(row => SameStatel(row, playfield, statelType, statelInstance)) > 0;
            return WriteChecked(rows, NewLineOf(json));
        }

        /// <summary>The identity type name a route row writes for <paramref name="type"/> ("Door", "ACGEntrance", ...).</summary>
        public static string TypeName(int type)
            => Enum.IsDefined(typeof(IdentityType), type)
                ? ((IdentityType)type).ToString()
                : throw new FormatException("Identity type " + type.ToString(CultureInfo.InvariantCulture) + " has no name.");

        static void Validate(TeleportRoute route)
        {
            if (route.Playfield <= 0)
                throw new FormatException("Playfield must be a playfield id.");
            if (route.Disabled)
                return;
            if (route.IsLanding)
            {
                if (route.DestinationPlayfield <= 0 || route.DestinationPlayfield == route.Playfield)
                    throw new FormatException("A landing goes to another playfield.");
                if (!float.IsFinite(route.DestinationX!.Value) || !float.IsFinite(route.DestinationY!.Value)
                    || !float.IsFinite(route.DestinationZ!.Value))
                    throw new FormatException("Landing coordinates must be numbers.");
                return;
            }

            if (!IsSupportedDoorTarget(route.DestinationPlayfield, route.DestinationType, route.DestinationInstance))
                throw new FormatException("A door route names a door of its destination playfield: Door C0nnPPPP, PPPP the playfield in hex.");
        }

        static List<JsonNode> ReadRows(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return new List<JsonNode>();
            JsonNode? root = JsonNode.Parse(json, NodeOptions, ReadOptions);
            if (root?["Routes"] is not JsonArray array)
                throw new FormatException("TeleportRoutes.json has no Routes array.");
            var rows = new List<JsonNode>(array.Count + 1);
            foreach (JsonNode? row in array)
            {
                if (row is not JsonObject)
                    throw new FormatException("Every TeleportRoutes.json route is an object.");
                rows.Add(row.DeepClone());
            }

            return rows;
        }

        static bool SameStatel(JsonNode row, int playfield, int statelType, uint statelInstance)
        {
            try
            {
                return row["Playfield"]?.GetValue<int>() == playfield
                       && Enum.TryParse(row["Type"]?.GetValue<string>(), ignoreCase: false, out IdentityType type)
                       && (int)type == statelType
                       && uint.TryParse(row["Instance"]?.GetValue<string>(), NumberStyles.AllowHexSpecifier,
                           CultureInfo.InvariantCulture, out uint instance)
                       && instance == statelInstance;
            }
            catch (Exception exception) when (exception is InvalidOperationException or FormatException)
            {
                return false;
            }
        }

        static JsonObject ToNode(TeleportRoute route)
        {
            var row = new JsonObject
            {
                ["Playfield"] = route.Playfield,
                ["Type"] = TypeName(route.StatelType),
                ["Instance"] = route.StatelInstance.ToString("X8", CultureInfo.InvariantCulture)
            };
            if (route.Disabled)
            {
                row["Disabled"] = true;
                return row;
            }

            row["DestinationPlayfield"] = route.DestinationPlayfield;
            if (route.IsLanding)
            {
                row["X"] = route.DestinationX!.Value;
                row["Y"] = route.DestinationY!.Value;
                row["Z"] = route.DestinationZ!.Value;
                if (route.SetsSavePoint)
                    row["SetSavePoint"] = true;
                return row;
            }

            row["DestinationType"] = TypeName(route.DestinationType);
            row["DestinationInstance"] = route.DestinationInstance.ToString("X8", CultureInfo.InvariantCulture);
            return row;
        }

        /// <summary>One row as the file keeps it: <c>{"Playfield": 605, "Type": "Door", ...}</c>, values as they were read.</summary>
        static string FormatRow(JsonObject row)
        {
            var text = new StringBuilder("{");
            bool first = true;
            foreach (KeyValuePair<string, JsonNode?> property in row)
            {
                if (!first)
                    text.Append(", ");
                first = false;
                text.Append(JsonSerializer.Serialize(property.Key)).Append(": ")
                    .Append(property.Value?.ToJsonString() ?? "null");
            }

            return text.Append('}').ToString();
        }

        /// <summary>The file's own line ending (a Windows checkout keeps CRLF), so an edit changes only the edited row.</summary>
        static string NewLineOf(string? json) => json != null && json.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        static string WriteChecked(List<JsonNode> rows, string newLine)
        {
            var text = new StringBuilder();
            text.Append('{').Append(newLine).Append("  \"Routes\": [").Append(newLine);
            for (int i = 0; i < rows.Count; i++)
            {
                text.Append("    ").Append(FormatRow((JsonObject)rows[i]));
                text.Append(i + 1 < rows.Count ? "," : string.Empty).Append(newLine);
            }

            text.Append("  ]").Append(newLine).Append('}').Append(newLine);
            string json = text.ToString();
            try
            {
                // Throws on a row the engine would refuse, or two rows that conflict: never write what will not load.
                _ = new TeleportDestinationCatalog(TeleportDestinationCatalog.Parse(json));
            }
            catch (Exception exception) when (exception is JsonException or FormatException or OverflowException
                or ArgumentException or InvalidDataException or KeyNotFoundException or InvalidOperationException)
            {
                throw new FormatException("The edited TeleportRoutes.json would not load: " + exception.Message, exception);
            }

            return json;
        }
    }
}
