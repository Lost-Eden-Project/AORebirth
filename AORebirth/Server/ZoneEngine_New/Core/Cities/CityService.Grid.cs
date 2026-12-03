namespace ZoneEngine_New.Core.Cities
{
    using System;
    using System.Linq;
    using System.Runtime.CompilerServices;
    using System.Security.Cryptography;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;
    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// The Grid's Exit to Controller (pf 152 terminal C0480098, OnEnter OrganizationGrid): a window of the places the
    /// character's organization can take it, as retail sends it (capture 20261130-015420Z). Today that is the
    /// organization's city when its district has a Grid House; tower fields are not offered yet.
    /// <para>
    /// The window is a server-side offer, not a ticket. Each open remembers one window per character (a fresh random
    /// identity, the rows offered, the playfield and spot it opened at); the client's answer is honoured once, only with
    /// that identity and a row exactly as offered, only while the character is still on that playfield near that spot with
    /// no move under way, and only if the district, the organization and the Grid House still hold when the answer comes.
    /// Anything else is dropped. Nothing is paid or granted, so there is nothing to duplicate; what is guarded is where the
    /// character can be sent from and to.
    /// </para>
    /// </summary>
    public sealed partial class CityService
    {
        /// <summary>The city row's name, as retail shows it.</summary>
        internal const string CityGridTerminalName = "City Grid terminal";

        /// <summary>How far from where the window opened its answer may still move the character, in metres.</summary>
        internal const float GridSelectRange = 10f;

        /// <summary>The window identity's type, as retail sends it; its instance is a fresh random number per window.</summary>
        const IdentityType GridWindowType = (IdentityType)4;

        /// <summary>The index GridSelected carries when the window closed without a choice.</summary>
        internal const int GridClosedIndex = -1;

        const string NoGridDestinationText = "Your organization has no Grid House to take you to.";
        const string GridDestinationGoneText = "That Grid destination is no longer available.";

        /// <summary>One open Grid window: what was offered, and where.</summary>
        sealed record GridWindow(int Token, PlayfieldInstance Playfield, Vector3 OpenedAt, long HouseId, int CityPlayfieldId,
            int ControllerIndex, Identity Destination);

        // Per player object, so a window never outlives the login it was opened for.
        readonly ConditionalWeakTable<Player, GridWindow> _gridWindows = new();

        /// <summary>
        /// The character stepped into the Grid's Exit to Controller (FunctionType.OrganizationGrid), on its playfield's
        /// tick: the window of its organization's Grid destinations, or a line saying it has none.
        /// </summary>
        public bool OpenGridDestinations(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!Enabled || player.Session == null || player.Playfield is not PlayfieldInstance playfield)
                return false;

            _gridWindows.Remove(player);
            if (!TryGridHouse(player.Organization?.Id ?? 0, out CityPlotState plot, out CityControllerDefinition controller, out CityHouse house))
            {
                SendText(player, NoGridDestinationText);
                return true;
            }

            int token = RandomNumberGenerator.GetInt32(1, int.MaxValue);
            var destination = new Identity((IdentityType)CityIdentityType, controller.CityInstance);
            _gridWindows.AddOrUpdate(player, new GridWindow(token, playfield, player.Position, house.HouseId, plot.PlayfieldId,
                plot.ControllerIndex, destination));
            player.Session.Send(new GridDestinationSelectMessage
            {
                Identity = player.Identity,
                Destinations = [new GridDestination { Unknown1 = plot.PlayfieldId, Identity = destination, Name = CityGridTerminalName }],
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
            // Only the row offered, under the window it was offered in. There is one row today: the city at index 0.
            if (message.Token.Type != GridWindowType || message.Token.Instance != window.Token || message.Index != 0
                || message.Playfield != window.CityPlayfieldId || message.Destination != window.Destination)
            {
                _logger.Warn("Grid destination refused character=" + id + ": the answer does not match the window it was sent");
                return;
            }

            // Still standing at the Exit to Controller: an open window is no way out of another playfield or a fight.
            if (!Enabled || player.Session is not { IsTransferring: false } || player.IsDead
                || !ReferenceEquals(player.Playfield, window.Playfield) || Distance(player.Position, window.OpenedAt) > GridSelectRange)
            {
                _logger.Info("Grid destination dropped character=" + id + ": moved away from the Exit to Controller");
                return;
            }

            // The district, the organization and the Grid House as they are now, not as they were when the window opened.
            if (!TryGridHouse(player.Organization?.Id ?? 0, out CityPlotState plot, out _, out CityHouse house)
                || house.HouseId != window.HouseId || plot.PlayfieldId != window.CityPlayfieldId || plot.ControllerIndex != window.ControllerIndex
                || !TryGridLanding(plot, house, out Vector3 landing, out Quaternion heading))
            {
                SendText(player, GridDestinationGoneText);
                return;
            }

            PlayfieldInstance source = window.Playfield;
            int cityPlayfield = plot.PlayfieldId;
            _logger.Info("Grid destination character=" + id + " to city playfield=" + cityPlayfield + " house=" + house.HouseId);
            _playfields.Value.WithPlayfield(cityPlayfield, player, arrival =>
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

        static double Distance(Vector3 a, Vector3 b)
        {
            double dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }
}
