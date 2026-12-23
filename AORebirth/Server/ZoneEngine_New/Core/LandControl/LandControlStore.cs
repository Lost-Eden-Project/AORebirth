namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Linq;

    using Dapper;

    using MySqlConnector;

    using ZoneEngine_New.Core.Organizations;

    /// <summary>Who may plant a controller, from a member's stored row (governing form, stored rank, leader).</summary>
    public delegate bool ControllerPermission(int governingForm, int storedRank, bool isLeader);

    public readonly record struct TowerReserveResult(TowerBuildRefusal Refusals, long TowerId, LandControlSiteState? State)
    {
        public bool Reserved => Refusals == TowerBuildRefusal.None && TowerId > 0 && State != null;
    }

    /// <summary>One universal advantage in an organization's contract container. Pending until the leader's item is taken.</summary>
    public sealed record LandControlContract(int OrganizationId, int Slot, int ItemLowId, int ItemHighId, int Quality, int InstalledBy,
        DateTime InstalledAtUtc, bool Pending);

    public enum ContractReserveStatus
    {
        Reserved,
        NotLeader,
        Full,
        AlreadyInstalled,
    }

    public readonly record struct ContractReserveResult(ContractReserveStatus Status, int Slot);

    public enum TowerTerminateStatus
    {
        Terminated,
        NotMember,
        RankTooLow,
        NotOwner,
        OutsideWindow,
    }

    public readonly record struct TowerTerminateResult(TowerTerminateStatus Status, LandControlSiteState? State);

    /// <summary>A tower taken down: whether it was there, and whether its site went with it (the controller fell).</summary>
    public readonly record struct TowerDestroyResult(bool Destroyed, bool SiteLost, int? LostOrganizationId, LandControlSiteState State);

    /// <summary>
    /// The land control tables (lc_sites, lc_towers): the only authority for who holds which site and what stands on it.
    /// Every write is one transaction holding the site's row lock, re-checking there everything the tick checked against
    /// its cache, so two zone instances never both plant on one site or let one organization past a limit. A plant takes
    /// the planter's organization's row lock first (the same lock as every organization command), then the site's: one
    /// lock order everywhere. Every call blocks on the database; callers run it off the playfield tick.
    /// </summary>
    public interface ILandControlStore
    {
        IReadOnlyList<LandControlSiteState> LoadAll();

        /// <summary>The site as stored; a site never written is returned unowned at version 0.</summary>
        LandControlSiteState Load(int playfieldId, int site);

        IReadOnlyDictionary<(int PlayfieldId, int Site), long> Versions();

        /// <summary>
        /// Holds the tower's place, pending the planter's tower item. A controller also claims the site for the
        /// organization. Refused when any rule breaks under the locks.
        /// </summary>
        TowerReserveResult ReserveTower(LandControlSite definition, TowerPlacementRequest request, Func<int, string> familyOf,
            LandControlRules rules, ControllerPermission permission);

        /// <summary>The tower item is taken: the tower stands (a controller starts its site's gas cycle now). False when the reservation is gone.</summary>
        bool ConfirmTower(int playfieldId, int site, long towerId);

        /// <summary>Gives a pending tower up (the planter no longer had the item); a pending controller gives its site up.</summary>
        LandControlSiteState AbandonTower(int playfieldId, int site, long towerId);

        /// <summary>A tower destroyed. The controller takes its whole site: every tower goes and the site is free, its loser timed out.</summary>
        TowerDestroyResult DestroyTower(int playfieldId, int site, long towerId);

        /// <summary>
        /// /tower terminate on a tower that is no controller: whoever planted it takes that one tower down, checked under the
        /// site's row lock. Not destroyed when it is gone, still pending, a controller or another character's.
        /// </summary>
        TowerDestroyResult TerminateTower(int playfieldId, int site, long towerId, int characterId);

        /// <summary>The organization attacked a site: its own sites' penalty starts again now. Returns the sites it holds.</summary>
        IReadOnlyList<(int PlayfieldId, int Site)> RecordAttack(int organizationId);

        /// <summary>An Emergency Defense Shield Neutralizer took the site's shield down. Null when nobody holds the site.</summary>
        LandControlSiteState? DisableShield(int playfieldId, int site, int characterId);

        /// <summary>
        /// The character's towers come down (they left their organization or changed side): a controller they planted
        /// takes its whole site. Returns every site changed.
        /// </summary>
        IReadOnlyList<LandControlSiteState> RemoveTowersOf(int characterId);

        /// <summary>
        /// What an organization left standing while nobody was there to see it go: a site whose organization no longer
        /// exists is given up whole, and towers whose planter is no member of the organization holding the site come down as
        /// in <see cref="RemoveTowersOf"/>. Returns every site changed.
        /// </summary>
        IReadOnlyList<LandControlSiteState> RemoveOrphaned();

        /// <summary>The site is given up whole (GM, or its organization disbanded). Null when nobody held it.</summary>
        LandControlSiteState? Release(int playfieldId, int site);

        /// <summary>
        /// /tower terminate: the owners free their own site, under the organization's and the site's row locks. Refused
        /// unless the character is a member who may plant a controller, their organization holds the site and it is in its
        /// termination window. The terminator and its side are timed out of the site.
        /// </summary>
        TowerTerminateResult Terminate(LandControlSite definition, int organizationId, int characterId, LandControlRules rules,
            ControllerPermission permission);

        /// <summary>Pending towers older than <paramref name="olderThan"/> (a crash between the reservation and the item).</summary>
        IReadOnlyList<(int PlayfieldId, int Site, long TowerId)> StalePending(TimeSpan olderThan);

        /// <summary>Every installed (and pending) contract of every organization.</summary>
        IReadOnlyList<LandControlContract> LoadContracts();

        /// <summary>
        /// Holds a free slot of the organization's contract container for the leader's advantage item, pending the item.
        /// Refused unless the character leads the organization, a slot is free and no advantage of the same family is in.
        /// </summary>
        ContractReserveResult ReserveContract(int organizationId, int characterId, int itemLowId, int itemHighId, int quality,
            string family, Func<int, string> familyOf);

        /// <summary>The item is taken: the contract is installed now (its activation delay starts). False when the slot is gone.</summary>
        bool ConfirmContract(int organizationId, int slot);

        /// <summary>Gives a pending slot up (the leader no longer had the item).</summary>
        void AbandonContract(int organizationId, int slot);

        /// <summary>Gives up every pending contract older than <paramref name="olderThan"/>.</summary>
        int AbandonStaleContracts(TimeSpan olderThan);

        /// <summary>
        /// The leader takes an installed contract out of the container: its row goes, under the organization's row lock.
        /// The removed contract, or null when the character does not lead the organization or the slot holds none.
        /// </summary>
        LandControlContract? RemoveContract(int organizationId, int slot, int characterId);

        /// <summary>Puts a removed contract back (its item could not be handed over), in its slot or the first free one.</summary>
        void RestoreContract(LandControlContract contract);
    }

    public sealed class MySqlLandControlStore : ILandControlStore
    {
        const string SiteColumns =
            "s.PlayfieldId, s.Site, s.OrganizationId, COALESCE(o.Name, '') AS OrganizationName, s.Side, s.ControllerQuality, s.PlantedAtUtc, "
            + "s.PlantedBy, s.LastOrgAttackUtc, s.ShieldDisabledAtUtc, s.ShieldDisabledBy, s.LostAtUtc, s.LoserOrganizationId, s.LostTerminated, "
            + "s.LoserSide, s.Version";

        const string SelectSite =
            "SELECT " + SiteColumns + " FROM lc_sites s LEFT JOIN org_organizations o ON o.OrganizationId=s.OrganizationId ";

        const string TowerColumns =
            "TowerId, PlayfieldId, Site, TowerType, ItemLowId, ItemHighId, ItemQuality, PosX, PosY, PosZ, PlantedBy, Pending, CreatedAtUtc";

        const string ReleaseColumns =
            "OrganizationId=NULL, Side=0, ControllerQuality=0, PlantedAtUtc=NULL, PlantedBy=NULL, LastOrgAttackUtc=NULL, "
            + "ShieldDisabledAtUtc=NULL, ShieldDisabledBy=NULL, Version=Version+1";

        readonly Func<MySqlConnection> _open;

        public MySqlLandControlStore()
            : this(MySqlOrganizationStore.Open)
        {
        }

        public MySqlLandControlStore(Func<MySqlConnection> open)
        {
            _open = open ?? throw new ArgumentNullException(nameof(open));
        }

        // ------------------------------------------------------------------------------------------------ reads

        public IReadOnlyList<LandControlSiteState> LoadAll()
        {
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
            List<SiteRow> sites = connection.Query<SiteRow>(SelectSite, transaction: transaction).AsList();
            ILookup<(int, int), TowerRow> towers = connection.Query<TowerRow>("SELECT " + TowerColumns + " FROM lc_towers ORDER BY TowerId",
                transaction: transaction).ToLookup(t => (t.PlayfieldId, t.Site));
            transaction.Commit();
            return sites.Select(s => s.ToState(towers[(s.PlayfieldId, s.Site)])).ToArray();
        }

        public LandControlSiteState Load(int playfieldId, int site)
        {
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
            LandControlSiteState state = Read(connection, transaction, playfieldId, site);
            transaction.Commit();
            return state;
        }

        public IReadOnlyDictionary<(int PlayfieldId, int Site), long> Versions()
        {
            using MySqlConnection connection = _open();
            return connection.Query<(int, int, long)>("SELECT PlayfieldId, Site, Version FROM lc_sites")
                .ToDictionary(r => (r.Item1, r.Item2), r => r.Item3);
        }

        static LandControlSiteState Read(MySqlConnection connection, MySqlTransaction transaction, int playfieldId, int site)
        {
            SiteRow? row = connection.QuerySingleOrDefault<SiteRow>(SelectSite + "WHERE s.PlayfieldId=@Pf AND s.Site=@Site",
                new { Pf = playfieldId, Site = site }, transaction);
            if (row == null)
                return new LandControlSiteState(playfieldId, site);
            return row.ToState(Towers(connection, transaction, playfieldId, site));
        }

        static List<TowerRow> Towers(MySqlConnection connection, MySqlTransaction transaction, int playfieldId, int site)
            => connection.Query<TowerRow>("SELECT " + TowerColumns + " FROM lc_towers WHERE PlayfieldId=@Pf AND Site=@Site ORDER BY TowerId",
                new { Pf = playfieldId, Site = site }, transaction).AsList();

        // ------------------------------------------------------------------------------------------------ helpers

        static DateTime Now(MySqlConnection connection, MySqlTransaction transaction)
            => DateTime.SpecifyKind(connection.QuerySingle<DateTime>("SELECT UTC_TIMESTAMP(6)", transaction: transaction), DateTimeKind.Utc);

        /// <summary>Makes sure the site has its row, then locks it and reads it as it stands under the lock.</summary>
        static LandControlSiteState LockSite(MySqlConnection connection, MySqlTransaction transaction, int playfieldId, int site)
        {
            connection.Execute("INSERT IGNORE INTO lc_sites (PlayfieldId, Site) VALUES (@Pf, @Site)", new { Pf = playfieldId, Site = site }, transaction);
            connection.ExecuteScalar<long>("SELECT Version FROM lc_sites WHERE PlayfieldId=@Pf AND Site=@Site FOR UPDATE",
                new { Pf = playfieldId, Site = site }, transaction);
            return Read(connection, transaction, playfieldId, site);
        }

        static void Bump(MySqlConnection connection, MySqlTransaction transaction, int playfieldId, int site)
            => connection.Execute("UPDATE lc_sites SET Version=Version+1 WHERE PlayfieldId=@Pf AND Site=@Site", new { Pf = playfieldId, Site = site }, transaction);

        /// <summary>
        /// Frees a site: every tower goes; <paramref name="lost"/> times the replant delays (for everyone and its loser, or
        /// when <paramref name="terminated"/> for the terminator and its side). The loser's side is read from the row before
        /// the release clears it (MySQL applies SET assignments left to right).
        /// </summary>
        static void ReleaseSite(MySqlConnection connection, MySqlTransaction transaction, int playfieldId, int site, int? loser, DateTime? lost,
            bool terminated = false)
        {
            connection.Execute("DELETE FROM lc_towers WHERE PlayfieldId=@Pf AND Site=@Site", new { Pf = playfieldId, Site = site }, transaction);
            connection.Execute("UPDATE lc_sites SET LoserSide=CASE WHEN @Lost IS NULL THEN LoserSide ELSE Side END, "
                + "LostTerminated=CASE WHEN @Lost IS NULL THEN LostTerminated ELSE @Terminated END, " + ReleaseColumns
                + ", LostAtUtc=COALESCE(@Lost, LostAtUtc), "
                + "LoserOrganizationId=CASE WHEN @Lost IS NULL THEN LoserOrganizationId ELSE @Loser END WHERE PlayfieldId=@Pf AND Site=@Site",
                new { Pf = playfieldId, Site = site, Loser = loser, Lost = lost, Terminated = terminated }, transaction);
        }

        // ------------------------------------------------------------------------------------------------ planting

        public TowerReserveResult ReserveTower(LandControlSite definition, TowerPlacementRequest request, Func<int, string> familyOf,
            LandControlRules rules, ControllerPermission permission)
        {
            ArgumentNullException.ThrowIfNull(definition);
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(permission);
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            // The organization's row lock first: every plant by one organization's members, from any instance, is serialized
            // here, so its site count, its field types and each member's tower count read below are the ones the plant commits on.
            MemberRow? member = request.OrganizationId <= 0 ? null : connection.QuerySingleOrDefault<MemberRow>(
                "SELECT m.OrgRank AS StoredRank, o.GoverningForm, o.LeaderId FROM org_organizations o "
                + "INNER JOIN org_members m ON m.OrganizationId=o.OrganizationId AND m.CharacterId=@Character "
                + "WHERE o.OrganizationId=@Org FOR UPDATE",
                new { Org = request.OrganizationId, Character = request.CharacterId }, transaction);
            if (member == null)
                return new TowerReserveResult(TowerBuildRefusal.NotMember, 0, null);

            LandControlSiteState site = LockSite(connection, transaction, definition.PlayfieldId, definition.Site);
            DateTime now = Now(connection, transaction);
            List<int> siteKeys = connection.Query<(int, int)>("SELECT PlayfieldId, Site FROM lc_sites WHERE OrganizationId=@Org",
                    new { Org = request.OrganizationId }, transaction)
                .Select(k => k.Item1 * 1000 + k.Item2).ToList();
            var organizationSites = new List<LandControlSiteState>();
            foreach (int key in siteKeys)
                if (key != definition.PlayfieldId * 1000 + definition.Site)
                    organizationSites.Add(Read(connection, transaction, key / 1000, key % 1000));
            List<LandControlTower> planterTowers = connection.Query<TowerRow>(
                    "SELECT " + TowerColumns + " FROM lc_towers WHERE PlantedBy=@Character", new { Character = request.CharacterId }, transaction)
                .Select(t => t.ToTower()).ToList();
            TowerPlacementRequest checkedRequest = request with
            {
                MayPlantController = permission(member.GoverningForm, member.StoredRank, member.LeaderId == request.CharacterId)
            };
            TowerBuildRefusal refusals = TowerPlacement.Check(checkedRequest, definition, site, organizationSites, planterTowers, familyOf, rules, now);
            if (refusals != TowerBuildRefusal.None)
                return new TowerReserveResult(refusals, 0, null);

            if (request.TowerType == TowerTypes.Controller)
                connection.Execute(
                    "UPDATE lc_sites SET OrganizationId=@Org, Side=@Side, ControllerQuality=@Ql, PlantedAtUtc=NULL, PlantedBy=@Character, "
                    + "LastOrgAttackUtc=NULL, ShieldDisabledAtUtc=NULL, ShieldDisabledBy=NULL WHERE PlayfieldId=@Pf AND Site=@Site",
                    new
                    {
                        Pf = definition.PlayfieldId, Site = definition.Site, Org = request.OrganizationId, Side = request.Side,
                        Ql = request.Quality, Character = request.CharacterId
                    }, transaction);
            long towerId = connection.ExecuteScalar<long>(
                "INSERT INTO lc_towers (PlayfieldId, Site, TowerType, ItemLowId, ItemHighId, ItemQuality, PosX, PosY, PosZ, PlantedBy, Pending, "
                + "CreatedAtUtc) VALUES (@Pf, @Site, @Type, @Low, @High, @Ql, @X, @Y, @Z, @Character, 1, @Now); SELECT LAST_INSERT_ID();",
                new
                {
                    Pf = definition.PlayfieldId, Site = definition.Site, Type = request.TowerType, Low = request.ItemLowId, High = request.ItemHighId,
                    Ql = request.Quality, request.X, request.Y, request.Z, Character = request.CharacterId, Now = now
                }, transaction);
            Bump(connection, transaction, definition.PlayfieldId, definition.Site);
            LandControlSiteState state = Read(connection, transaction, definition.PlayfieldId, definition.Site);
            transaction.Commit();
            return new TowerReserveResult(TowerBuildRefusal.None, towerId, state);
        }

        public bool ConfirmTower(int playfieldId, int site, long towerId)
        {
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            LandControlSiteState state = LockSite(connection, transaction, playfieldId, site);
            LandControlTower? tower = state.Towers.FirstOrDefault(t => t.TowerId == towerId);
            if (tower == null)
                return false;
            if (tower.Pending)
            {
                DateTime now = Now(connection, transaction);
                connection.Execute("UPDATE lc_towers SET Pending=0 WHERE TowerId=@Tower", new { Tower = towerId }, transaction);
                if (tower.IsController)
                    connection.Execute("UPDATE lc_sites SET PlantedAtUtc=@Now WHERE PlayfieldId=@Pf AND Site=@Site",
                        new { Pf = playfieldId, Site = site, Now = now }, transaction);
                Bump(connection, transaction, playfieldId, site);
            }

            transaction.Commit();
            return true;
        }

        public LandControlSiteState AbandonTower(int playfieldId, int site, long towerId)
        {
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            LandControlSiteState state = LockSite(connection, transaction, playfieldId, site);
            LandControlTower? tower = state.Towers.FirstOrDefault(t => t.TowerId == towerId && t.Pending);
            if (tower != null)
            {
                // A controller never planted frees the site without timing anyone out.
                if (tower.IsController)
                    ReleaseSite(connection, transaction, playfieldId, site, loser: null, lost: null);
                else
                    connection.Execute("DELETE FROM lc_towers WHERE TowerId=@Tower", new { Tower = towerId }, transaction);
                Bump(connection, transaction, playfieldId, site);
            }

            LandControlSiteState result = Read(connection, transaction, playfieldId, site);
            transaction.Commit();
            return result;
        }

        // ------------------------------------------------------------------------------------------------ war

        public TowerDestroyResult DestroyTower(int playfieldId, int site, long towerId) => TakeDown(playfieldId, site, towerId, planter: null);

        public TowerDestroyResult TerminateTower(int playfieldId, int site, long towerId, int characterId)
            => TakeDown(playfieldId, site, towerId, characterId);

        /// <summary>Takes a tower down; with <paramref name="planter"/> only that character's own standing tower, never a controller.</summary>
        TowerDestroyResult TakeDown(int playfieldId, int site, long towerId, int? planter)
        {
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            LandControlSiteState state = LockSite(connection, transaction, playfieldId, site);
            LandControlTower? tower = state.Towers.FirstOrDefault(t => t.TowerId == towerId);
            if (tower == null || (planter is { } character && !tower.MayBeTerminatedBy(character)))
            {
                transaction.Commit();
                return new TowerDestroyResult(false, false, null, state);
            }

            int? owner = state.OrganizationId;
            if (tower.IsController)
                ReleaseSite(connection, transaction, playfieldId, site, owner, Now(connection, transaction));
            else
            {
                connection.Execute("DELETE FROM lc_towers WHERE TowerId=@Tower", new { Tower = towerId }, transaction);
                Bump(connection, transaction, playfieldId, site);
            }

            LandControlSiteState result = Read(connection, transaction, playfieldId, site);
            transaction.Commit();
            return new TowerDestroyResult(true, tower.IsController, tower.IsController ? owner : null, result);
        }

        public IReadOnlyList<(int PlayfieldId, int Site)> RecordAttack(int organizationId)
        {
            if (organizationId <= 0)
                return [];
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            connection.Execute("UPDATE lc_sites SET LastOrgAttackUtc=UTC_TIMESTAMP(6), Version=Version+1 WHERE OrganizationId=@Org",
                new { Org = organizationId }, transaction);
            List<(int, int)> sites = connection.Query<(int, int)>("SELECT PlayfieldId, Site FROM lc_sites WHERE OrganizationId=@Org",
                new { Org = organizationId }, transaction).AsList();
            transaction.Commit();
            return sites;
        }

        public LandControlSiteState? DisableShield(int playfieldId, int site, int characterId)
        {
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            LandControlSiteState state = LockSite(connection, transaction, playfieldId, site);
            if (!state.IsPlanted)
                return null;
            connection.Execute("UPDATE lc_sites SET ShieldDisabledAtUtc=UTC_TIMESTAMP(6), ShieldDisabledBy=@Character, Version=Version+1 "
                + "WHERE PlayfieldId=@Pf AND Site=@Site", new { Pf = playfieldId, Site = site, Character = characterId }, transaction);
            LandControlSiteState result = Read(connection, transaction, playfieldId, site);
            transaction.Commit();
            return result;
        }

        public IReadOnlyList<LandControlSiteState> RemoveTowersOf(int characterId)
        {
            using MySqlConnection connection = _open();
            List<(int, int)> sites = connection.Query<(int, int)>("SELECT DISTINCT PlayfieldId, Site FROM lc_towers WHERE PlantedBy=@Character",
                new { Character = characterId }).AsList();
            var changed = new List<LandControlSiteState>();
            foreach ((int playfieldId, int site) in sites)
            {
                using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
                LandControlSiteState state = LockSite(connection, transaction, playfieldId, site);
                List<LandControlTower> theirs = state.Towers.Where(t => t.PlantedBy == characterId).ToList();
                if (theirs.Count == 0)
                {
                    transaction.Commit();
                    continue;
                }

                if (theirs.Any(t => t.IsController))
                    ReleaseSite(connection, transaction, playfieldId, site, state.OrganizationId, Now(connection, transaction));
                else
                {
                    connection.Execute("DELETE FROM lc_towers WHERE PlayfieldId=@Pf AND Site=@Site AND PlantedBy=@Character",
                        new { Pf = playfieldId, Site = site, Character = characterId }, transaction);
                    Bump(connection, transaction, playfieldId, site);
                }

                changed.Add(Read(connection, transaction, playfieldId, site));
                transaction.Commit();
            }

            return changed;
        }

        public IReadOnlyList<LandControlSiteState> RemoveOrphaned()
        {
            using MySqlConnection connection = _open();
            List<(int, int, int)> sites = connection.Query<(int, int, int)>(
                "SELECT s.PlayfieldId, s.Site, s.OrganizationId FROM lc_sites s WHERE s.OrganizationId IS NOT NULL AND ("
                + "NOT EXISTS (SELECT 1 FROM org_organizations o WHERE o.OrganizationId=s.OrganizationId) "
                + "OR EXISTS (SELECT 1 FROM lc_towers t WHERE t.PlayfieldId=s.PlayfieldId AND t.Site=s.Site AND t.Pending=0 AND NOT EXISTS "
                + "(SELECT 1 FROM org_members m WHERE m.OrganizationId=s.OrganizationId AND m.CharacterId=t.PlantedBy))) LIMIT 200").AsList();
            var changed = new List<LandControlSiteState>();
            foreach ((int playfieldId, int site, int organizationId) in sites)
            {
                using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
                // The organization's lock before the site's, as planting takes them: members cannot come or go meanwhile. A
                // pending tower is left to its planting, or to StalePending.
                bool exists = connection.QuerySingleOrDefault<int?>(
                    "SELECT OrganizationId FROM org_organizations WHERE OrganizationId=@Org FOR UPDATE",
                    new { Org = organizationId }, transaction) != null;
                LandControlSiteState state = LockSite(connection, transaction, playfieldId, site);
                if (state.OrganizationId != organizationId)
                    continue;
                HashSet<int> members = exists
                    ? connection.Query<int>("SELECT CharacterId FROM org_members WHERE OrganizationId=@Org",
                        new { Org = organizationId }, transaction).ToHashSet()
                    : [];
                List<LandControlTower> orphans = state.Towers.Where(t => !t.Pending && !members.Contains(t.PlantedBy)).ToList();
                if (!exists || orphans.Any(t => t.IsController))
                    ReleaseSite(connection, transaction, playfieldId, site, state.OrganizationId, Now(connection, transaction));
                else if (orphans.Count > 0)
                {
                    connection.Execute("DELETE FROM lc_towers WHERE TowerId IN @Towers", new { Towers = orphans.Select(t => t.TowerId) }, transaction);
                    Bump(connection, transaction, playfieldId, site);
                }
                else
                    continue;

                changed.Add(Read(connection, transaction, playfieldId, site));
                transaction.Commit();
            }

            return changed;
        }

        public LandControlSiteState? Release(int playfieldId, int site)
        {
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            LandControlSiteState state = LockSite(connection, transaction, playfieldId, site);
            if (!state.IsOwned)
                return null;
            ReleaseSite(connection, transaction, playfieldId, site, state.OrganizationId, Now(connection, transaction));
            LandControlSiteState result = Read(connection, transaction, playfieldId, site);
            transaction.Commit();
            return result;
        }

        public TowerTerminateResult Terminate(LandControlSite definition, int organizationId, int characterId, LandControlRules rules,
            ControllerPermission permission)
        {
            ArgumentNullException.ThrowIfNull(definition);
            ArgumentNullException.ThrowIfNull(permission);
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            MemberRow? member = organizationId <= 0 ? null : connection.QuerySingleOrDefault<MemberRow>(
                "SELECT m.OrgRank AS StoredRank, o.GoverningForm, o.LeaderId FROM org_organizations o "
                + "INNER JOIN org_members m ON m.OrganizationId=o.OrganizationId AND m.CharacterId=@Character "
                + "WHERE o.OrganizationId=@Org FOR UPDATE",
                new { Org = organizationId, Character = characterId }, transaction);
            if (member == null)
                return new TowerTerminateResult(TowerTerminateStatus.NotMember, null);
            if (!permission(member.GoverningForm, member.StoredRank, member.LeaderId == characterId))
                return new TowerTerminateResult(TowerTerminateStatus.RankTooLow, null);
            LandControlSiteState state = LockSite(connection, transaction, definition.PlayfieldId, definition.Site);
            if (!state.IsPlanted || state.OrganizationId != organizationId)
                return new TowerTerminateResult(TowerTerminateStatus.NotOwner, state);
            DateTime now = Now(connection, transaction);
            if (!state.InTerminateWindow(now, definition.Timing, rules))
                return new TowerTerminateResult(TowerTerminateStatus.OutsideWindow, state);
            ReleaseSite(connection, transaction, definition.PlayfieldId, definition.Site, organizationId, now, terminated: true);
            LandControlSiteState result = Read(connection, transaction, definition.PlayfieldId, definition.Site);
            transaction.Commit();
            return new TowerTerminateResult(TowerTerminateStatus.Terminated, result);
        }

        public IReadOnlyList<(int PlayfieldId, int Site, long TowerId)> StalePending(TimeSpan olderThan)
        {
            using MySqlConnection connection = _open();
            return connection.Query<(int, int, long)>(
                "SELECT PlayfieldId, Site, TowerId FROM lc_towers WHERE Pending=1 AND CreatedAtUtc < UTC_TIMESTAMP(6) - INTERVAL @Seconds SECOND",
                new { Seconds = (long)olderThan.TotalSeconds }).AsList();
        }

        // ------------------------------------------------------------------------------------------------ contracts

        const string ContractColumns = "OrganizationId, Slot, ItemLowId, ItemHighId, ItemQuality AS Quality, InstalledBy, InstalledAtUtc, Pending";

        public IReadOnlyList<LandControlContract> LoadContracts()
        {
            using MySqlConnection connection = _open();
            return connection.Query<ContractRow>("SELECT " + ContractColumns + " FROM lc_contracts ORDER BY OrganizationId, InstalledAtUtc, Slot")
                .Select(r => r.ToContract()).ToArray();
        }

        public ContractReserveResult ReserveContract(int organizationId, int characterId, int itemLowId, int itemHighId, int quality,
            string family, Func<int, string> familyOf)
        {
            ArgumentNullException.ThrowIfNull(familyOf);
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            // The organization's row lock: every install of one organization, from any instance, is serialized here.
            int? leader = connection.QuerySingleOrDefault<int?>("SELECT LeaderId FROM org_organizations WHERE OrganizationId=@Org FOR UPDATE",
                new { Org = organizationId }, transaction);
            if (leader != characterId)
                return new ContractReserveResult(ContractReserveStatus.NotLeader, -1);
            List<LandControlContract> contracts = connection.Query<ContractRow>(
                    "SELECT " + ContractColumns + " FROM lc_contracts WHERE OrganizationId=@Org", new { Org = organizationId }, transaction)
                .Select(r => r.ToContract()).ToList();
            if (contracts.Any(c => string.Equals(familyOf(c.ItemLowId), family, StringComparison.Ordinal)))
                return new ContractReserveResult(ContractReserveStatus.AlreadyInstalled, -1);
            int slot = Enumerable.Range(0, LandControlLimits.ContractSlots).Where(s => contracts.All(c => c.Slot != s)).DefaultIfEmpty(-1).First();
            if (slot < 0)
                return new ContractReserveResult(ContractReserveStatus.Full, -1);
            connection.Execute(
                "INSERT INTO lc_contracts (OrganizationId, Slot, ItemLowId, ItemHighId, ItemQuality, InstalledBy, InstalledAtUtc, Pending) "
                + "VALUES (@Org, @Slot, @Low, @High, @Ql, @Character, UTC_TIMESTAMP(6), 1)",
                new { Org = organizationId, Slot = slot, Low = itemLowId, High = itemHighId, Ql = quality, Character = characterId }, transaction);
            transaction.Commit();
            return new ContractReserveResult(ContractReserveStatus.Reserved, slot);
        }

        public bool ConfirmContract(int organizationId, int slot)
        {
            using MySqlConnection connection = _open();
            return connection.Execute("UPDATE lc_contracts SET Pending=0, InstalledAtUtc=UTC_TIMESTAMP(6) WHERE OrganizationId=@Org AND Slot=@Slot",
                new { Org = organizationId, Slot = slot }) > 0;
        }

        public void AbandonContract(int organizationId, int slot)
        {
            using MySqlConnection connection = _open();
            connection.Execute("DELETE FROM lc_contracts WHERE OrganizationId=@Org AND Slot=@Slot AND Pending=1", new { Org = organizationId, Slot = slot });
        }

        public LandControlContract? RemoveContract(int organizationId, int slot, int characterId)
        {
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            int? leader = connection.QuerySingleOrDefault<int?>("SELECT LeaderId FROM org_organizations WHERE OrganizationId=@Org FOR UPDATE",
                new { Org = organizationId }, transaction);
            if (leader != characterId)
                return null;
            ContractRow? row = connection.QuerySingleOrDefault<ContractRow>(
                "SELECT " + ContractColumns + " FROM lc_contracts WHERE OrganizationId=@Org AND Slot=@Slot AND Pending=0 FOR UPDATE",
                new { Org = organizationId, Slot = slot }, transaction);
            if (row == null)
                return null;
            connection.Execute("DELETE FROM lc_contracts WHERE OrganizationId=@Org AND Slot=@Slot", new { Org = organizationId, Slot = slot }, transaction);
            transaction.Commit();
            return row.ToContract();
        }

        public void RestoreContract(LandControlContract contract)
        {
            ArgumentNullException.ThrowIfNull(contract);
            using MySqlConnection connection = _open();
            using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            connection.Execute("SELECT LeaderId FROM org_organizations WHERE OrganizationId=@Org FOR UPDATE", new { Org = contract.OrganizationId }, transaction);
            HashSet<int> taken = connection.Query<int>("SELECT Slot FROM lc_contracts WHERE OrganizationId=@Org", new { Org = contract.OrganizationId },
                transaction).ToHashSet();
            int slot = !taken.Contains(contract.Slot) ? contract.Slot
                : Enumerable.Range(0, LandControlLimits.ContractSlots).Where(s => !taken.Contains(s)).DefaultIfEmpty(-1).First();
            if (slot >= 0)
                connection.Execute(
                    "INSERT INTO lc_contracts (OrganizationId, Slot, ItemLowId, ItemHighId, ItemQuality, InstalledBy, InstalledAtUtc, Pending) "
                    + "VALUES (@Org, @Slot, @Low, @High, @Ql, @By, @At, 0)",
                    new
                    {
                        Org = contract.OrganizationId, Slot = slot, Low = contract.ItemLowId, High = contract.ItemHighId, Ql = contract.Quality,
                        By = contract.InstalledBy, At = contract.InstalledAtUtc
                    }, transaction);
            transaction.Commit();
        }

        public int AbandonStaleContracts(TimeSpan olderThan)
        {
            using MySqlConnection connection = _open();
            return connection.Execute("DELETE FROM lc_contracts WHERE Pending=1 AND InstalledAtUtc < UTC_TIMESTAMP(6) - INTERVAL @Seconds SECOND",
                new { Seconds = (long)olderThan.TotalSeconds });
        }

        // ------------------------------------------------------------------------------------------------ rows

        static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

        sealed class MemberRow
        {
            public int StoredRank { get; set; }
            public int GoverningForm { get; set; }
            public int LeaderId { get; set; }
        }

        sealed class SiteRow
        {
            public int PlayfieldId { get; set; }
            public int Site { get; set; }
            public int? OrganizationId { get; set; }
            public string OrganizationName { get; set; } = string.Empty;
            public int Side { get; set; }
            public int ControllerQuality { get; set; }
            public DateTime? PlantedAtUtc { get; set; }
            public int? PlantedBy { get; set; }
            public DateTime? LastOrgAttackUtc { get; set; }
            public DateTime? ShieldDisabledAtUtc { get; set; }
            public int? ShieldDisabledBy { get; set; }
            public DateTime? LostAtUtc { get; set; }
            public int? LoserOrganizationId { get; set; }
            public bool LostTerminated { get; set; }
            public int LoserSide { get; set; }
            public long Version { get; set; }

            public LandControlSiteState ToState(IEnumerable<TowerRow> towers) => new(PlayfieldId, Site)
            {
                OrganizationId = OrganizationId,
                OrganizationName = OrganizationName,
                Side = Side,
                ControllerQuality = ControllerQuality,
                PlantedAtUtc = Utc(PlantedAtUtc),
                PlantedBy = PlantedBy,
                LastOrgAttackUtc = Utc(LastOrgAttackUtc),
                ShieldDisabledAtUtc = Utc(ShieldDisabledAtUtc),
                ShieldDisabledBy = ShieldDisabledBy,
                LostAtUtc = Utc(LostAtUtc),
                LoserOrganizationId = LoserOrganizationId,
                LostTerminated = LostTerminated,
                LoserSide = LoserSide,
                Version = Version,
                Towers = towers.Select(t => t.ToTower()).ToArray(),
            };
        }

        sealed class ContractRow
        {
            public int OrganizationId { get; set; }
            public int Slot { get; set; }
            public int ItemLowId { get; set; }
            public int ItemHighId { get; set; }
            public int Quality { get; set; }
            public int InstalledBy { get; set; }
            public DateTime InstalledAtUtc { get; set; }
            public bool Pending { get; set; }

            public LandControlContract ToContract()
                => new(OrganizationId, Slot, ItemLowId, ItemHighId, Quality, InstalledBy, DateTime.SpecifyKind(InstalledAtUtc, DateTimeKind.Utc), Pending);
        }

        sealed class TowerRow
        {
            public long TowerId { get; set; }
            public int PlayfieldId { get; set; }
            public int Site { get; set; }
            public int TowerType { get; set; }
            public int ItemLowId { get; set; }
            public int ItemHighId { get; set; }
            public int ItemQuality { get; set; }
            public float PosX { get; set; }
            public float PosY { get; set; }
            public float PosZ { get; set; }
            public int PlantedBy { get; set; }
            public bool Pending { get; set; }
            public DateTime CreatedAtUtc { get; set; }

            public LandControlTower ToTower()
                => new(TowerId, TowerType, ItemLowId, ItemHighId, ItemQuality, PosX, PosY, PosZ, PlantedBy, Pending,
                    DateTime.SpecifyKind(CreatedAtUtc, DateTimeKind.Utc));
        }
    }
}
