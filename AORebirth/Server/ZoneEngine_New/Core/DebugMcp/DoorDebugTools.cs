namespace ZoneEngine_New.Core.DebugMcp
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Text.Json.Serialization;

    using AODB.Common.RDBObjects;

    using AORebirth.Core.GameData;
    using AORebirth.Modules.Content;

    using ModelContextProtocol.Server;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.WorldSimulation;

    using IdentityType = LostEden.Protocol.GameData.IdentityType;

    /// <summary>
    /// The door editor: what every door and door-like statel of a playfield does, and its TeleportRoutes.json route, and
    /// a write tool that sets a route to another door or to coordinates, disables the statel, or clears its route. A write
    /// edits TeleportRoutes.json and runs the TeleportRoutes reload, which rewrites the cached dynels and rebuilds the
    /// statel's triggers on every running playfield: the change is live at once, with no restart or playfield reload.
    /// </summary>
    [McpServerToolType]
    public sealed class DoorDebugTools
    {
        static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        readonly IGameData _gameData;
        readonly TeleportDestinationCatalog _routes;
        readonly GameDataReloadRegistry _registry;
        readonly PlayfieldManager _playfields;
        readonly DebugMcpEndpoint _endpoint;

        public DoorDebugTools(IGameData gameData, TeleportDestinationCatalog routes, GameDataReloadRegistry registry,
            PlayfieldManager playfields, DebugMcpEndpoint endpoint)
        {
            ArgumentNullException.ThrowIfNull(gameData);
            ArgumentNullException.ThrowIfNull(routes);
            ArgumentNullException.ThrowIfNull(registry);
            ArgumentNullException.ThrowIfNull(playfields);
            ArgumentNullException.ThrowIfNull(endpoint);
            _gameData = gameData;
            _routes = routes;
            _registry = registry;
            _playfields = playfields;
            _endpoint = endpoint;
        }

        [McpServerTool(Name = "door_list")]
        [System.ComponentModel.Description("Door editor: every placed statel of a playfield (resource id) that moves characters or has a TeleportRoutes.json route, from its unrouted Dynels.dat: type, hex instance, template, position, mechanics (walk-in, vicinity-proxy, exit, mission-entrance, building, use-teleport, vicinity-teleport, plain) with each one's own destination, the route (door, landing or disabled), and a note when the route would not show on that statel. allDoors also lists plain doors. Also: routes whose statel is not on the playfield, the running instances, and the routes file. Read-only.")]
        public string List(int playfield, bool allDoors = false)
        {
            if (playfield <= 0)
                return Error("playfield is a playfield id.");
            if (_gameData is not GameDataStore store)
                return Error("This zone's GameData does not read playfield dynels.");

            PlayfieldDynels? unrouted;
            try
            {
                unrouted = store.ReadUnroutedPlayfieldDynels(playfield);
            }
            catch (InvalidDataException exception)
            {
                return Error(exception.Message);
            }

            if (unrouted == null)
                return Error("Playfield " + playfield.ToString(CultureInfo.InvariantCulture) + " has no Dynels.dat in GameData.");

            IReadOnlyList<TeleportRoute> routes = _routes.AllRoutes;
            List<DoorTransfer> doors = DoorTransfers.Describe(playfield, unrouted, routes, allDoors);
            List<DoorRouteView> orphans = DoorTransfers.Orphans(playfield, unrouted, routes, out List<string> orphanStatels);
            int[] running = _playfields.SnapshotPlayfields()
                .Where(p => p.ResourceId == playfield && !p.IsDisposed)
                .Select(p => p.Identity.Instance)
                .Order()
                .ToArray();
            return Json(new
            {
                playfield,
                file = RoutesPath(),
                running,
                count = doors.Count,
                doors,
                routesWithoutStatel = orphans.Zip(orphanStatels, (route, statel) => new { statel, route }).ToArray()
            });
        }

        [McpServerTool(Name = "door_route")]
        [System.ComponentModel.Description("WRITE, door editor: changes one statel's TeleportRoutes.json route and makes it live on every running playfield at once. action: 'door' sends it to destinationInstance (hex Door C0nnPPPP of destinationPlayfield; walking in records the way back), 'landing' lands on x/y/z of destinationPlayfield (another playfield; setSavePoint also saves the character there), 'disable' makes it take nobody anywhere (walk-in, exit, pad or use), 'clear' removes the route so it does what its placement says. type is the statel's identity type name (Door, ACGEntrance, Terminal, ...). Refused, with nothing written, when the statel or destination door is not in GameData or the file would not load. Returns the route, warnings, and the reload result. Needs DebugMcp AllowWrites.")]
        public string Route(int playfield, string instance, string action, string type = "Door", int destinationPlayfield = 0,
            string destinationInstance = "", float? x = null, float? y = null, float? z = null, bool setSavePoint = false)
        {
            if (!_endpoint.AllowWrites)
                return Error("Write tools are off. Set DebugMcp AllowWrites to true in the zone config and restart the zone engine.");
            if (_gameData is not GameDataStore store)
                return Error("This zone's GameData does not read playfield dynels.");
            if (playfield <= 0)
                return Error("playfield is a playfield id.");
            if (!TryParseType(type, out int statelType))
                return Error("type '" + type + "' is not an identity type name (Door, ACGEntrance, Terminal, ...).");
            if (!TryParseHex(instance, out uint statelInstance))
                return Error("instance '" + instance + "' is not a hex instance such as C001025D.");

            PlayfieldDynels? unrouted = store.ReadUnroutedPlayfieldDynels(playfield);
            PlayfieldDynel? statel = unrouted?.Dynels?.FirstOrDefault(d =>
                d.IdentityType == statelType && unchecked((uint)d.IdentityInstance) == statelInstance);
            if (statel == null)
                return Error(type + " " + instance + " is not placed on playfield " + playfield.ToString(CultureInfo.InvariantCulture)
                    + " (door_list shows what is).");

            var warnings = new List<string>();
            TeleportRoute? route;
            switch ((action ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "door":
                    if (!TryParseHex(destinationInstance, out uint door))
                        return Error("destinationInstance '" + destinationInstance + "' is not a hex door instance.");
                    if (!TeleportRoutesFile.IsSupportedDoorTarget(destinationPlayfield, (int)IdentityType.Door, door))
                        return Error("A door route names a door of its destination playfield: Door C0nnPPPP with PPPP = "
                            + destinationPlayfield.ToString("X4", CultureInfo.InvariantCulture) + ".");
                    if (store.FindPlacedDynel(destinationPlayfield, (int)IdentityType.Door, unchecked((int)door)) == null)
                        return Error("Door " + door.ToString("X8", CultureInfo.InvariantCulture) + " is not placed on playfield "
                            + destinationPlayfield.ToString(CultureInfo.InvariantCulture) + ".");
                    route = new TeleportRoute
                    {
                        Playfield = playfield, StatelType = statelType, StatelInstance = statelInstance,
                        DestinationPlayfield = destinationPlayfield, DestinationType = (int)IdentityType.Door, DestinationInstance = door
                    };
                    break;
                case "landing":
                    if (destinationPlayfield <= 0 || destinationPlayfield == playfield)
                        return Error("A landing goes to another playfield: give destinationPlayfield.");
                    if (x is not float lx || y is not float ly || z is not float lz
                        || !float.IsFinite(lx) || !float.IsFinite(ly) || !float.IsFinite(lz))
                        return Error("A landing needs x, y and z.");
                    if (!Directory.Exists(Path.Combine(store.RootPath, GameDataPaths.PlayfieldsFolderName,
                            destinationPlayfield.ToString(CultureInfo.InvariantCulture))))
                        return Error("Playfield " + destinationPlayfield.ToString(CultureInfo.InvariantCulture) + " is not in GameData.");
                    route = new TeleportRoute
                    {
                        Playfield = playfield, StatelType = statelType, StatelInstance = statelInstance,
                        DestinationPlayfield = destinationPlayfield, DestinationX = lx, DestinationY = ly, DestinationZ = lz,
                        SetsSavePoint = setSavePoint
                    };
                    break;
                case "disable":
                    route = new TeleportRoute
                    {
                        Playfield = playfield, StatelType = statelType, StatelInstance = statelInstance, Disabled = true
                    };
                    if (statelType == (int)IdentityType.Door && PlayfieldWorldSimulation.ExitInstanceOf(statel) > 0)
                        warnings.Add("This is an exit door: anyone inside needs another way out while it is disabled.");
                    break;
                case "clear":
                    route = null;
                    break;
                default:
                    return Error("action is door, landing, disable or clear.");
            }

            string path = RoutesPath();
            string before = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
            string after;
            bool removed = true;
            try
            {
                after = route != null
                    ? TeleportRoutesFile.Set(before, route)
                    : TeleportRoutesFile.Clear(before, playfield, statelType, statelInstance, out removed);
            }
            catch (Exception exception) when (exception is FormatException or JsonException or InvalidOperationException)
            {
                return Error(exception.Message);
            }

            if (!removed)
                return Json(new { playfield, statel = type + " " + instance, route = (DoorRouteView?)null, changed = false,
                    note = "It had no route." });

            WriteReplacing(path, after);
            GameDataReloadResult reload = _registry.Reload(TeleportDestinationCatalog.ReloadName);
            return Json(new
            {
                playfield,
                statel = type + " " + instance,
                route = route == null ? null : DoorTransfers.View(route),
                changed = true,
                file = path,
                warnings,
                reload = new { ok = reload.Ok, entries = reload.Entries, problems = reload.Problems }
            });
        }

        /// <summary>The TeleportRoutes.json the zone reads: the override folder's copy when it has one, else GameData's.</summary>
        string RoutesPath() => GameDataPaths.ResolveFile(_gameData.RootPath, GameDataPaths.TeleportRoutesFileName);

        /// <summary>
        /// Written beside the file and moved over it, so a reader never sees half a file. No backup is left in GameData
        /// (only runtime content belongs there); the route is undone with another door_route call.
        /// </summary>
        static void WriteReplacing(string path, string text)
        {
            string temp = path + ".tmp";
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: true);
        }

        static bool TryParseType(string? text, out int type)
        {
            type = 0;
            if (string.IsNullOrWhiteSpace(text) || int.TryParse(text, out _)
                || !Enum.TryParse(text.Trim(), ignoreCase: true, out IdentityType parsed))
                return false;
            type = (int)parsed;
            return true;
        }

        static bool TryParseHex(string? text, out uint value)
        {
            value = 0;
            string trimmed = (text ?? string.Empty).Trim();
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed[2..];
            return trimmed.Length > 0
                   && uint.TryParse(trimmed, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }

        static string Error(string message) => Json(new { error = message });

        static string Json(object value) => JsonSerializer.Serialize(value, JsonOptions);
    }
}
