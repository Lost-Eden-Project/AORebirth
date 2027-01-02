namespace ZoneEngine_New.Core.Cities
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Runtime.CompilerServices;
    using System.Security.Cryptography;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.LandControl;
    using ZoneEngine_New.Core.Network;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;
    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// The Grid's Exit to Controller (pf 152 terminal C0480098, OnEnter OrganizationGrid): a window of the places the
    /// character's organization can take it, as retail sends it (capture 20261130-015420Z): first every tower field the
    /// organization holds with a standing control tower (its district, the controller's QL and the field type), then the
    /// organization's city when its district has a Grid House.
    /// <para>
    /// The window is a server-side offer, not a ticket. Each open remembers one window per character (a fresh random
    /// identity, the rows offered, the playfield and spot it opened at); the client's answer is honoured once, only with
    /// that identity and a row exactly as offered, only while the character is still on that playfield near that spot with
    /// no move under way, and only if the organization still holds that destination when the answer comes (the district
    /// and its Grid House, or the tower field and the same control tower). Anything else is dropped. Nothing is paid or
    /// granted, so there is nothing to duplicate; what is guarded is where the character can be sent from and to.
    /// </para>
    /// </summary>
    public sealed partial class CityService
    {
        /// <summary>The city row's name, as retail shows it.</summary>
        internal const string CityGridTerminalName = "City Grid terminal";

        /// <summary>How far from where the window opened its answer may still move the character, in metres.</summary>
        internal const float GridSelectRange = 10f;

        /// <summary>A tower field row's identity type, as retail sends it; its instance is the control tower's.</summary>
        internal const IdentityType GridTowerType = (IdentityType)0xC354;

        /// <summary>How far from its control tower, towards the field's centre, a Grid move to a tower field lands, in metres.</summary>
        internal const float GridTowerClearance = 8f;

        /// <summary>The window identity's type, as retail sends it; its instance is a fresh random number per window.</summary>
        const IdentityType GridWindowType = (IdentityType)4;

        /// <summary>The index GridSelected carries when the window closed without a choice.</summary>
        internal const int GridClosedIndex = -1;

        const string NoGridDestinationText = "Your organization has no Grid House or control tower to take you to.";
        const string NoShadowlandsGridDestinationText = "Your organization has no control tower in this part of the Shadowlands to take you to.";
        const string GridDestinationGoneText = "That Grid destination is no longer available.";

        /// <summary>One row of a Grid window: the playfield and identity the client echoes back.</summary>
        abstract record GridRow(int PlayfieldId, Identity Destination);

        /// <summary>The organization's city, in front of its Grid House.</summary>
        sealed record CityGridRow(int PlayfieldId, Identity Destination, long HouseId, int ControllerIndex) : GridRow(PlayfieldId, Destination);

        /// <summary>A tower field the organization holds, beside its control tower.</summary>
        sealed record TowerGridRow(int PlayfieldId, Identity Destination, int Site, long ControllerId) : GridRow(PlayfieldId, Destination);

        /// <summary>One open Grid window: what was offered, and where.</summary>
        sealed record GridWindow(int Token, PlayfieldInstance Playfield, Vector3 OpenedAt, IReadOnlyList<GridRow> Rows);

        // Per player object, so a window never outlives the login it was opened for.
        readonly ConditionalWeakTable<Player, GridWindow> _gridWindows = new();

        /// <summary>
        /// The character stepped into the Grid's Exit to Controller (FunctionType.OrganizationGrid), on its playfield's
        /// tick: the window of its organization's Grid destinations, or a line saying it has none. The Grid offers only
        /// Rubi-Ka tower fields; a Shadowlands garden's Grid beam (<paramref name="shadowlands"/>, FunctionType.ShadowlandsGrid)
        /// offers only the fields of the garden's own zone, so nobody skips the way into the next one, and no city.
        /// </summary>
        public bool OpenGridDestinations(Player player, bool shadowlands = false)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (player.Session == null || player.Playfield is not PlayfieldInstance playfield)
                return false;
            LandControlService? landControl = playfield.GetService<LandControlService>();
            if (!Enabled && landControl is not { Enabled: true })
                return false;

            _gridWindows.Remove(player);
            int organizationId = player.Organization?.Id ?? 0;
            string gardenZone = shadowlands ? GardenZone(_gameData.GetPlayfieldMetaData(playfield.ResourceId)?.PlayfieldName) : string.Empty;
            var rows = new List<GridRow>();
            var destinations = new List<GridDestination>();
            foreach (GridTowerSite site in landControl?.GridSites(organizationId) ?? [])
            {
                if (IsShadowlands(site.Site.PlayfieldId) != shadowlands
                    || shadowlands && !IsInZone(_gameData.GetPlayfieldMetaData(site.Site.PlayfieldId)?.PlayfieldName, gardenZone))
                    continue;
                var destination = new Identity(GridTowerType, unchecked((int)site.Controller.TowerId));
                rows.Add(new TowerGridRow(site.Site.PlayfieldId, destination, site.Site.Site, site.Controller.TowerId));
                destinations.Add(new GridDestination
                {
                    Unknown1 = site.Site.PlayfieldId, Identity = destination, Name = site.Site.District,
                    Unknown2 = site.ControllerQuality, Unknown3 = site.FieldType
                });
            }

            if (!shadowlands && Enabled && TryGridHouse(organizationId, out CityPlotState plot, out CityControllerDefinition controller, out CityHouse house))
            {
                var destination = new Identity((IdentityType)CityIdentityType, controller.CityInstance);
                rows.Add(new CityGridRow(plot.PlayfieldId, destination, house.HouseId, plot.ControllerIndex));
                destinations.Add(new GridDestination { Unknown1 = plot.PlayfieldId, Identity = destination, Name = CityGridTerminalName });
            }

            if (rows.Count == 0)
            {
                SendText(player, shadowlands ? NoShadowlandsGridDestinationText : NoGridDestinationText);
                return true;
            }

            int token = RandomNumberGenerator.GetInt32(1, int.MaxValue);
            _gridWindows.AddOrUpdate(player, new GridWindow(token, playfield, player.Position, rows));
            player.Session.Send(new GridDestinationSelectMessage
            {
                Identity = player.Identity,
                Destinations = destinations,
                Unknown = 1,
                Token = new Identity(GridWindowType, token)
            });
            return true;
        }

        /// <summary>
        /// The client's answer to the Grid window (GridSelected), on the character's playfield tick. The window is used up
        /// by its first answer, a choice or a close.
        /// </summary>
        public void SelectGridDestination(Player player, GridSelectedMessage message)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(message);
            if (!_gridWindows.TryGetValue(player, out GridWindow? window) || !_gridWindows.Remove(player))
                return;
            if (message.Index == GridClosedIndex)
                return;

            int id = player.Identity.Instance;
            // Only a row offered, under the window it was offered in, as it was offered.
            GridRow? row = message.Index >= 0 && message.Index < window.Rows.Count ? window.Rows[message.Index] : null;
            if (message.Token.Type != GridWindowType || message.Token.Instance != window.Token || row == null
                || message.Playfield != row.PlayfieldId || message.Destination != row.Destination)
            {
                _logger.Warn("Grid destination refused character=" + id + ": the answer does not match the window it was sent");
                return;
            }

            // Where it lands needs the destination's terrain. A playfield nobody has entered yet reads it from disk, which
            // is not for a tick: the answer goes on once it is there, checked again.
            PlayfieldInstance from = window.Playfield;
            if (!_gameData.IsPlayfieldGeometryLoaded(row.PlayfieldId))
            {
                LoadGeometryThen(row.PlayfieldId, () => from.DispatchPlayerProjection(player, () => GoToGridDestination(player, window, row)));
                return;
            }

            GoToGridDestination(player, window, row);
        }

        /// <summary>Reads the playfield's geometry on another thread, then runs <paramref name="then"/> there; a failed read is logged and ends it.</summary>
        void LoadGeometryThen(int playfieldId, Action then)
            => System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    _gameData.GetPlayfieldGeometry(playfieldId);
                    then();
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Grid destination playfield " + playfieldId + " could not be read; the character stays put");
                }
            });

        /// <summary>Takes the character to the chosen <paramref name="row"/>, on its playfield's tick, if it still may go and the row still stands.</summary>
        void GoToGridDestination(Player player, GridWindow window, GridRow row)
        {
            int id = player.Identity.Instance;
            // Still standing at the Exit to Controller: an open window is no way out of another playfield or a fight.
            if (player.Session is not { IsTransferring: false } || player.IsDead
                || !ReferenceEquals(player.Playfield, window.Playfield) || Distance(player.Position, window.OpenedAt) > GridSelectRange)
            {
                _logger.Info("Grid destination dropped character=" + id + ": moved away from the Exit to Controller");
                return;
            }

            // The destination as it is now, not as it was when the window opened.
            int organizationId = player.Organization?.Id ?? 0;
            Vector3 landing = null!;
            Quaternion heading = null!;
            bool stands = row switch
            {
                CityGridRow city => Enabled && TryGridHouse(organizationId, out CityPlotState plot, out _, out CityHouse house)
                    && house.HouseId == city.HouseId && plot.PlayfieldId == city.PlayfieldId && plot.ControllerIndex == city.ControllerIndex
                    && TryGridLanding(plot, house, out landing, out heading),
                TowerGridRow tower => window.Playfield.GetService<LandControlService>() is { } landControl
                    && landControl.TryGridSite(organizationId, tower.PlayfieldId, tower.Site, tower.ControllerId, out GridTowerSite site)
                    && TryTowerLanding(site, out landing, out heading),
                _ => false
            };
            if (!stands)
            {
                SendText(player, GridDestinationGoneText);
                return;
            }

            PlayfieldInstance source = window.Playfield;
            int destinationPlayfield = row.PlayfieldId;
            _logger.Info("Grid destination character=" + id + " to playfield=" + destinationPlayfield + " " + row.Destination);
            _playfields.Value.WithPlayfield(destinationPlayfield, player, arrival =>
            {
                if (!ReferenceEquals(player.Playfield, source) || player.Session is not { IsTransferring: false } session || player.IsDead)
                    return;
                LeaveGrid(player, source, heading);
                session.TransferToPlayfield(arrival, landing, heading);
            }, new World.RemoteArrival(landing, heading, AORebirth.World.Contracts.V1.ArrivalKind.ArrivalTeleport, Prepare: () =>
            {
                LeaveGrid(player, source, heading);
                return true;
            }));
        }

        /// <summary>A one-way move: no door to come back through, and the Grid forgets the character's pads.</summary>
        static void LeaveGrid(Player player, PlayfieldInstance source, Quaternion heading)
        {
            player.Stats.Set(CharacterStat.ExternalPlayfieldInstance, 0, StatDetail.Base, dirty: true);
            player.Stats.Set(CharacterStat.ExternalDoorInstance, 0, StatDetail.Base, dirty: true);
            player.Rotation = heading;
            source.GetService<WorldSimulation.WorldSimulationAccess>()?.Instance?.ForgetCharacterTriggers(player.Identity.Instance);
        }

        /// <summary>The organization's paid-for district and its standing Grid House (one per district), by this instance's cache.</summary>
        bool TryGridHouse(int organizationId, out CityPlotState plot, out CityControllerDefinition controller, out CityHouse house)
        {
            controller = null!;
            house = null!;
            plot = PlotOf(organizationId)!;
            if (plot is not { IsActive: true } || !_catalog.TryGetController(plot.PlayfieldId, plot.ControllerIndex, out controller))
                return false;
            house = plot.StandingHouses.FirstOrDefault(h => _catalog.TryGetTemplate(h.TemplateId, out HouseTemplateDefinition t)
                && t.Type == HouseType.Grid && t.Doors.Count > 0)!;
            return house != null;
        }

        /// <summary>In front of the Grid House's Grid Door, facing out of it, as a house's way out lands.</summary>
        bool TryGridLanding(CityPlotState plot, CityHouse house, out Vector3 landing, out Quaternion heading)
        {
            landing = null!;
            heading = null!;
            if (!_catalog.TryGetTemplate(house.TemplateId, out HouseTemplateDefinition template) || template.Doors.Count == 0)
                return false;
            float baseX = house.TileX * 4f, baseZ = house.TileZ * 4f;
            float baseY = _gameData.GetPlayfieldGeometry(plot.PlayfieldId).Collision?.Terrain is { } terrain
                && terrain.TryGetHeight(baseX, baseZ, out float ground) ? ground : 0f;
            HouseDoorDefinition door = template.Doors[0];
            (Vector3 position, heading) = Place(template, house.Rotation, door.X, door.Y, door.Z, door.Turn, baseX, baseY, baseZ);
            landing = WorldSimulation.PortalDoorLandingResolver.LandingInFront(position, heading,
                WorldSimulation.PortalDoorLandingResolver.ExitDoorClearance);
            return true;
        }

        /// <summary>
        /// Beside the tower field's control tower, <see cref="GridTowerClearance"/> towards the field's centre and facing it,
        /// on the ground there (the tower's own height when the playfield has no terrain).
        /// </summary>
        bool TryTowerLanding(GridTowerSite site, out Vector3 landing, out Quaternion heading)
        {
            LandControlTower controller = site.Controller;
            double dx = site.Site.CentreX - controller.X, dz = site.Site.CentreZ - controller.Z;
            double yaw = dx * dx + dz * dz < 1 ? 0 : Math.Atan2(dx, dz);
            heading = new Quaternion(0, Math.Sin(yaw / 2.0), 0, Math.Cos(yaw / 2.0));
            landing = WorldSimulation.PortalDoorLandingResolver.LandingInFront(new Vector3(controller.X, controller.Y, controller.Z), heading,
                GridTowerClearance);
            if (_gameData.GetPlayfieldGeometry(site.Site.PlayfieldId).Collision?.Terrain is { } terrain
                && terrain.TryGetHeight((float)landing.x, (float)landing.z, out float ground))
                landing = new Vector3(landing.x, ground, landing.z);
            return true;
        }

        /// <summary>Whether <paramref name="playfieldId"/> is in the Shadowlands, by its metadata (no metadata: Rubi-Ka).</summary>
        bool IsShadowlands(int playfieldId)
            => PlayfieldEntryFlags.ExpansionPlayfield(_gameData.GetPlayfieldMetaData(playfieldId)) == 1;

        /// <summary>
        /// The Shadowlands zone a garden belongs to, from its playfield name ("Garden of Redeemed Nascense",
        /// "Garden_of_unredeemed Elysium2"): the last word without its copy number. Empty without a name.
        /// </summary>
        internal static string GardenZone(string? gardenName)
            => NameWords(gardenName).LastOrDefault()?.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9') ?? string.Empty;

        /// <summary>Whether a playfield's name ("Nascense Frontier", "South of Elysium") carries <paramref name="zone"/>; never for an unknown zone.</summary>
        internal static bool IsInZone(string? playfieldName, string zone)
            => zone.Length > 0 && NameWords(playfieldName).Contains(zone, StringComparer.OrdinalIgnoreCase);

        static string[] NameWords(string? name)
            => (name ?? string.Empty).Split([' ', '_'], StringSplitOptions.RemoveEmptyEntries);

        static double Distance(Vector3 a, Vector3 b)
        {
            double dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }
}
