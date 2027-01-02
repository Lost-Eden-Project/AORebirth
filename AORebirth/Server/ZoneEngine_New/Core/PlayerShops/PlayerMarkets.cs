namespace ZoneEngine_New.Core.PlayerShops
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;

    using AODB.Common.RDBObjects;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.WorldSimulation;

    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// The player market: the playfield whose "Shop for Rent" booths (<see cref="PlayerShopTerminal"/>) players rent, as
    /// copies of it. The market is the destination of a TeleportRoutes.json route whose playfield holds booths (the
    /// Advanced Player Market, 4356, in Lost Eden's data): walking or clicking into any statel routed there opens a copy
    /// (<see cref="PlayerShopService.TryChooseMarketCopy"/>), and walking out of the copy's door brings the character
    /// back to the statel they came in by. Market Terminals (Gameplay.json playerShops.marketTerminalItems) search every
    /// shop and send a player to the copy that holds one; walking out brings them back to the terminal.
    /// <para>
    /// A copy's id is <see cref="FirstCopy"/> + its slot (1 up), the block below the team copies
    /// (<see cref="TeamPlayfieldCopies.First"/>) that the static dungeon range stops short of. The id alone says what to
    /// build, so a login inside a copy after a restart builds it again with its shops. Which copy a shop stands in is its
    /// player_shops row; no other table exists.
    /// </para>
    /// </summary>
    public static class PlayerMarkets
    {
        /// <summary>The block's base: a copy's id is this plus its slot.</summary>
        public const int FirstCopy = 0x7C000000;

        /// <summary>Highest slot: the block runs up to the team copies.</summary>
        public const int MaxSlot = TeamPlayfieldCopies.First - FirstCopy - 1;

        /// <summary>Market terminals are kept a little farther off than a door, so an arrival is not inside a walk-in.</summary>
        public const float EntranceClearance = 4f;

        public static bool IsMarketCopy(int playfieldId) => playfieldId > FirstCopy && playfieldId < TeamPlayfieldCopies.First;

        public static bool TryCreateCopy(int slot, out int copyId)
        {
            copyId = 0;
            if (slot < 1 || slot > MaxSlot)
                return false;
            copyId = FirstCopy + slot;
            return true;
        }

        /// <summary>The copy's slot (1 up); 0 for any other id.</summary>
        public static int SlotOf(int playfieldId) => IsMarketCopy(playfieldId) ? playfieldId - FirstCopy : 0;

        /// <summary>
        /// The market: its playfield, the door of it every route lands at (the copy's entrance and only exit), and its
        /// booths' Dynels.dat instances in order.
        /// </summary>
        public sealed record Market(int PlayfieldId, int EntranceDoor, IReadOnlyList<int> Booths);

        sealed record Cached(IReadOnlyList<TeleportRoute> Routes, Market? Market);

        static volatile Cached? s_cached;
        static volatile int[] s_terminalTemplates = [];

        /// <summary>Whether a playfield's Dynels.dat holds booths, per playfield; read once (Dynels.dat only).</summary>
        static readonly ConcurrentDictionary<int, bool> s_hasBooths = new();

        /// <summary>The item templates of Market Terminals (Gameplay.json playerShops.marketTerminalItems).</summary>
        public static void ConfigureTerminals(IEnumerable<int>? templates)
        {
            var list = new List<int>();
            foreach (int template in templates ?? [])
            {
                if (template > 0 && !list.Contains(template))
                    list.Add(template);
            }
            s_terminalTemplates = list.ToArray();
        }

        public static bool IsMarketTerminalTemplate(int templateId) => templateId > 0 && Array.IndexOf(s_terminalTemplates, templateId) >= 0;

        /// <summary>
        /// The market as the routes stand now: the lowest playfield id any door route leads into that holds booths.
        /// Recomputed only after the routes are reloaded; a destination is read for booths once.
        /// </summary>
        public static bool TryGetMarket(IGameData gameData, out Market market)
        {
            ArgumentNullException.ThrowIfNull(gameData);
            IReadOnlyList<TeleportRoute> routes = gameData.GetTeleportRoutes();
            Cached? cached = s_cached;
            if (cached == null || !ReferenceEquals(cached.Routes, routes))
            {
                cached = new Cached(routes, Find(gameData, routes));
                s_cached = cached;
            }
            market = cached.Market!;
            return market != null;
        }

        static Market? Find(IGameData gameData, IReadOnlyList<TeleportRoute> routes)
        {
            TeleportRoute? chosen = null;
            foreach (TeleportRoute route in routes)
            {
                if (route.DestinationType != (int)IdentityType.Door || route.DestinationPlayfield is <= 0 or > 0xFFFF
                    || (chosen != null && route.DestinationPlayfield >= chosen.DestinationPlayfield))
                    continue;
                if (HasBooths(gameData, route.DestinationPlayfield))
                    chosen = route;
            }
            if (chosen == null)
                return null;

            var booths = new List<int>();
            foreach (PlayfieldDynel dynel in gameData.GetPlayfieldGeometry(chosen.DestinationPlayfield).Dynels?.Dynels ?? [])
            {
                if (dynel.IdentityType == (int)PlayerShopTerminal.TerminalType)
                    booths.Add(dynel.IdentityInstance);
            }
            booths.Sort();
            return booths.Count == 0 ? null : new Market(chosen.DestinationPlayfield, unchecked((int)chosen.DestinationInstance), booths);
        }

        /// <summary>A playfield's first booth (index 0: 0xC0000000 + the playfield) is in its Dynels.dat.</summary>
        internal static bool HasBooths(IGameData gameData, int playfieldId)
            => s_hasBooths.GetOrAdd(playfieldId, id =>
                gameData.FindPlacedDynel(id, (int)PlayerShopTerminal.TerminalType, unchecked((int)0xC0000000u) | id) != null);

        /// <summary>Whether <paramref name="playfieldId"/> is the market's own playfield (not a copy of it).</summary>
        public static bool IsMarket(IGameData gameData, int playfieldId)
            => playfieldId is > 0 and <= 0xFFFF && TryGetMarket(gameData, out Market market) && market.PlayfieldId == playfieldId;

        /// <summary>The playfield a copy is built from; false when the id is not a copy or no market is routed.</summary>
        public static bool TryGetCopyResource(IGameData gameData, int copyId, out int resourceId)
        {
            resourceId = 0;
            if (!IsMarketCopy(copyId) || !TryGetMarket(gameData, out Market market))
                return false;
            resourceId = market.PlayfieldId;
            return true;
        }

        /// <summary>
        /// Where walking out of the market puts a character who came in by <paramref name="instance"/> on
        /// <paramref name="playfieldId"/> (the way back a market entry records): in front of a statel routed into the
        /// market, else in front of a Market Terminal (a travel). False when neither is there.
        /// </summary>
        public static bool TryResolveReturn(IGameData gameData, int playfieldId, int instance, out Vector3 landing, out Quaternion heading)
        {
            ArgumentNullException.ThrowIfNull(gameData);
            landing = null!;
            heading = null!;
            if (playfieldId <= 0 || instance == 0 || !TryGetMarket(gameData, out Market market))
                return false;
            int resource = GeometryPlayfield(gameData, playfieldId);
            if (resource <= 0)
                return false;
            PlayfieldGeometryData geometry = gameData.GetPlayfieldGeometry(resource);

            foreach (TeleportRoute route in gameData.GetTeleportRoutes())
            {
                if (route.Playfield == resource && route.StatelInstance == unchecked((uint)instance)
                    && route.DestinationPlayfield == market.PlayfieldId
                    && PortalDoorLandingResolver.TryResolveStatelLanding(geometry, route.StatelType, instance,
                        route.StatelType == (int)IdentityType.Door ? PortalDoorLandingResolver.ExitDoorClearance : EntranceClearance,
                        out landing, out heading))
                    return true;
            }

            foreach (PlayfieldDynel dynel in geometry.Dynels?.Dynels ?? [])
            {
                if (dynel.IdentityInstance == instance && IsMarketTerminalTemplate(dynel.TemplateId)
                    && PortalDoorLandingResolver.TryResolveStatelLanding(geometry, dynel.IdentityType, instance, EntranceClearance,
                        out landing, out heading))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The way back a travel from a Market Terminal records. From a terminal outside the market it is the terminal
        /// itself (<paramref name="sourcePlayfield"/>, <paramref name="terminalInstance"/>). From a terminal inside a
        /// market copy it stays the way back already recorded, the statel the character came into the market by: the
        /// market's door only ever lets out of the market, so a copy and its terminal are no way back
        /// (<see cref="TryResolveReturn"/> cannot place one) and recording them would strand the character.
        /// </summary>
        public static (int Playfield, int Instance) TravelWayBack(int sourcePlayfield, int terminalInstance, int recordedPlayfield,
            int recordedInstance)
            => IsMarketCopy(sourcePlayfield) ? (recordedPlayfield, recordedInstance) : (sourcePlayfield, terminalInstance);

        /// <summary>The playfield whose data a playfield id stands for: a door's proxy instance or a team copy is its interior's.</summary>
        static int GeometryPlayfield(IGameData gameData, int playfieldId)
        {
            if (ProxyPlayfieldIds.IsProxy(playfieldId))
                return ProxyPlayfieldIds.TryResolveResource(gameData, playfieldId, out int interior, out _, out _) ? interior : 0;
            if (TeamPlayfieldCopies.TryDecode(playfieldId, out int copied, out _))
                return copied;
            return playfieldId is > 0 and <= 0xFFFF ? playfieldId : 0;
        }

        /// <summary>
        /// The Playfields reload: forgets the booth reads and the market chosen from them, so a playfield whose files came
        /// in (or changed) since it was first read for booths is read again. Without it, a route into a new playfield that
        /// was in place before its files were pulled would keep the market closed until a restart.
        /// </summary>
        internal static void ForgetPlayfieldReads()
        {
            s_hasBooths.Clear();
            s_cached = null;
        }

        /// <summary>Tests: forgets the cached market and the booth reads.</summary>
        internal static void Reset()
        {
            s_cached = null;
            s_hasBooths.Clear();
            s_terminalTemplates = [];
        }
    }
}
