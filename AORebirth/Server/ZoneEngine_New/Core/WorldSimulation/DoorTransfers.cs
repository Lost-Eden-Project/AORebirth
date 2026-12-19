namespace ZoneEngine_New.Core.WorldSimulation
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    using AODB.Common.RDBObjects;

    using IdentityType = LostEden.Protocol.GameData.IdentityType;
    using AodbEventType = AODB.Common.Enums.EventType;
    using AodbFunctionType = AODB.Common.Enums.FunctionType;

    /// <summary>One way a placed statel moves a character, as its Dynels.dat placement has it (before any route).</summary>
    public sealed record DoorMechanic(
        string Kind,
        int? DestinationPlayfield = null,
        string? DestinationDoor = null,
        int? DestinationLine = null,
        float? X = null,
        float? Y = null,
        float? Z = null,
        bool RecordsReturn = false);

    /// <summary>The TeleportRoutes.json row on a statel, as the door editor shows and writes it.</summary>
    public sealed record DoorRouteView(
        string Kind,
        int? DestinationPlayfield = null,
        string? DestinationType = null,
        string? DestinationInstance = null,
        float? X = null,
        float? Y = null,
        float? Z = null,
        bool SetSavePoint = false);

    /// <summary>A statel of one playfield with what it does on its own, its route, and what the route changes.</summary>
    public sealed record DoorTransfer(
        string Type,
        string Instance,
        int TemplateId,
        float X,
        float Y,
        float Z,
        IReadOnlyList<DoorMechanic> Mechanics,
        DoorRouteView? Route,
        string? Note);

    /// <summary>
    /// The door editor's view of a playfield: every placed statel that transfers characters (walk-in portal, vicinity
    /// proxy, exit door, mission entrance, ACG building door, use or vicinity teleport) or carries a teleports route, read
    /// from its unrouted Dynels.dat placement. Mechanic kinds: <c>walk-in</c>, <c>vicinity-proxy</c>, <c>exit</c>,
    /// <c>mission-entrance</c>, <c>building</c>, <c>use-teleport</c>, <c>vicinity-teleport</c>; a door with none is
    /// <c>plain</c>. Route kinds: <c>door</c>, <c>landing</c>, <c>disabled</c>.
    /// </summary>
    public static class DoorTransfers
    {
        static readonly AodbFunctionType[] TeleportFunctions =
        [
            AodbFunctionType.Teleport, AodbFunctionType.LineTeleport, AodbFunctionType.TeleportProxy, AodbFunctionType.TeleportProxy2
        ];

        /// <summary>
        /// The statels of <paramref name="playfieldId"/> in <paramref name="unrouted"/> that transfer characters or have a
        /// route in <paramref name="routes"/>; every Door as well with <paramref name="allDoors"/>.
        /// </summary>
        public static List<DoorTransfer> Describe(int playfieldId, PlayfieldDynels? unrouted, IReadOnlyList<TeleportRoute> routes,
            bool allDoors = false)
        {
            ArgumentNullException.ThrowIfNull(routes);
            var byStatel = new Dictionary<(int Type, uint Instance), TeleportRoute>();
            foreach (TeleportRoute route in routes)
            {
                if (route.Playfield == playfieldId)
                    byStatel[(route.StatelType, route.StatelInstance)] = route;
            }

            var doors = new List<DoorTransfer>();
            foreach (PlayfieldDynel d in unrouted?.Dynels ?? [])
            {
                List<DoorMechanic> mechanics = MechanicsOf(d);
                byStatel.TryGetValue((d.IdentityType, unchecked((uint)d.IdentityInstance)), out TeleportRoute? route);
                bool isDoor = d.IdentityType == (int)IdentityType.Door;
                if (mechanics.Count == 0 && route == null && !(allDoors && isDoor))
                    continue;
                if (mechanics.Count == 0 && isDoor)
                    mechanics.Add(new DoorMechanic("plain"));

                doors.Add(new DoorTransfer(
                    TypeName(d.IdentityType),
                    Hex(d.IdentityInstance),
                    d.TemplateId,
                    d.Position.X,
                    d.Position.Y,
                    d.Position.Z,
                    mechanics,
                    route == null ? null : View(route),
                    route == null ? null : NoteFor(mechanics, route)));
            }

            return doors;
        }

        /// <summary>Routes on <paramref name="playfieldId"/> whose statel is not in its Dynels.dat (a typo, or a stale row).</summary>
        public static List<DoorRouteView> Orphans(int playfieldId, PlayfieldDynels? unrouted, IReadOnlyList<TeleportRoute> routes,
            out List<string> statels)
        {
            ArgumentNullException.ThrowIfNull(routes);
            var placed = new HashSet<(int Type, int Instance)>();
            foreach (PlayfieldDynel d in unrouted?.Dynels ?? [])
                placed.Add((d.IdentityType, d.IdentityInstance));

            var orphans = new List<DoorRouteView>();
            statels = new List<string>();
            foreach (TeleportRoute route in routes)
            {
                if (route.Playfield != playfieldId || placed.Contains((route.StatelType, unchecked((int)route.StatelInstance))))
                    continue;
                orphans.Add(View(route));
                statels.Add(TypeName(route.StatelType) + " " + route.StatelInstance.ToString("X8", CultureInfo.InvariantCulture));
            }

            return orphans;
        }

        public static DoorRouteView View(TeleportRoute route)
        {
            ArgumentNullException.ThrowIfNull(route);
            if (route.Disabled)
                return new DoorRouteView("disabled");
            if (route.IsLanding)
                return new DoorRouteView("landing", route.DestinationPlayfield, X: route.DestinationX, Y: route.DestinationY,
                    Z: route.DestinationZ, SetSavePoint: route.SetsSavePoint);
            return new DoorRouteView("door", route.DestinationPlayfield, TypeName(route.DestinationType),
                route.DestinationInstance.ToString("X8", CultureInfo.InvariantCulture));
        }

        static List<DoorMechanic> MechanicsOf(PlayfieldDynel d)
        {
            var mechanics = new List<DoorMechanic>();
            if (PortalDoorLandingResolver.TryReadPortal(d, out PortalDestination portal))
                mechanics.Add(FromPortal("walk-in", portal));
            else if (PortalDoorLandingResolver.TryReadVicinityProxy(d, out PortalDestination proxy))
                mechanics.Add(FromPortal("vicinity-proxy", proxy));
            else if (HasTeleport(d, AodbEventType.OnTargetInVicinity))
                mechanics.Add(new DoorMechanic("vicinity-teleport"));

            if (d.IdentityType == (int)IdentityType.Door && PlayfieldWorldSimulation.ExitInstanceOf(d) > 0)
                mechanics.Add(new DoorMechanic("exit"));
            if (d.IdentityType == (int)IdentityType.ACGEntrance)
                mechanics.Add(new DoorMechanic("mission-entrance"));
            if (Quests.Dungeons.Static.AcgBuildingDoors.CarriesOwnBuilding(d))
                mechanics.Add(new DoorMechanic("building"));
            if (HasTeleport(d, AodbEventType.OnUse))
                mechanics.Add(new DoorMechanic("use-teleport"));
            return mechanics;
        }

        static DoorMechanic FromPortal(string kind, PortalDestination portal)
            => portal.Kind switch
            {
                PortalLandingKind.DoorDynel => new DoorMechanic(kind, portal.PlayfieldId, Hex(portal.DoorInstance),
                    RecordsReturn: portal.RecordsReturn),
                PortalLandingKind.Coordinates => new DoorMechanic(kind, portal.PlayfieldId,
                    X: (float?)portal.Landing?.x, Y: (float?)portal.Landing?.y, Z: (float?)portal.Landing?.z),
                _ => new DoorMechanic(kind, portal.PlayfieldId, DestinationLine: portal.DestinationIndex)
            };

        static bool HasTeleport(PlayfieldDynel d, AodbEventType eventType)
        {
            if (d.Modifiers == null || !d.Modifiers.TryGetValue(eventType, out Modifier? modifier) || modifier?.Modifiers == null)
                return false;
            foreach (AodbFunctionType function in TeleportFunctions)
            {
                if (modifier.Modifiers.TryGetValue(function, out var sets) && sets is { Count: > 0 })
                    return true;
            }

            return false;
        }

        /// <summary>Why a route would not show in game on this statel, or null when every mechanic follows it.</summary>
        static string? NoteFor(List<DoorMechanic> mechanics, TeleportRoute route)
        {
            if (route.Disabled)
                return mechanics.Exists(m => m.Kind == "exit")
                    ? "an exit door: disabled, it no longer lets anyone out the way they came in"
                    : null;

            bool onlyVicinityTeleport = mechanics.Count > 0 && mechanics.TrueForAll(m => m.Kind == "vicinity-teleport");
            if (!route.IsLanding && onlyVicinityTeleport)
                return "its vicinity pad runs a Teleport or LineTeleport, which follows only a landing route, not a door route";
            if (mechanics.Exists(m => m.Kind == "building"))
                return "an ACG building door: it still leads into its building's dungeon as well as along the route";
            if (route.IsLanding && mechanics.Exists(m => m.Kind == "use-teleport") && mechanics.Count == 1)
                return "used by hand, only a TeleportProxy follows the landing";
            return null;
        }

        static string TypeName(int type)
            => Enum.IsDefined(typeof(IdentityType), type)
                ? ((IdentityType)type).ToString()
                : type.ToString(CultureInfo.InvariantCulture);

        static string Hex(int instance) => unchecked((uint)instance).ToString("X8", CultureInfo.InvariantCulture);
    }
}
