namespace ZoneEngine_New.Core.Quests.Dungeons;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AORebirth.Enums;
using AORebirth.Interfaces.Persistence.Missions;
using AORebirth.World.Collision;
using LostEden.Protocol.GameData;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;

/// <summary>
/// One accepted mission's chests. Where they stand comes from the layout seed every build; what they hold is rolled
/// once, on the first build, from the mission's chest loot table and kept as ordinary container item rows. The only
/// other durable records are one mission flag listing the chests' container identities in placement order and one
/// listing those opened and emptied, which later builds leave out.
/// </summary>
public sealed class MissionChestPopulation
{
    readonly IMissionDao _dao;
    readonly int _ownerId;
    readonly string _questId;
    readonly long _assigned;
    readonly QuestDungeonParameters _parameters;
    readonly DungeonChestBlock _chests;
    readonly IItemBuilder _items;
    readonly IZoneLogger _logger;
    volatile bool _retired;
    bool _materialized;

    internal string? DeferredReason { get; private set; }

    public MissionChestPopulation(IMissionDao dao, int ownerId, string questId, long assigned,
        QuestDungeonParameters parameters, IItemBuilder items, IZoneLogger logger)
    {
        ArgumentNullException.ThrowIfNull(dao);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(logger);
        if (ownerId <= 0 || assigned <= 0 || string.IsNullOrWhiteSpace(questId))
            throw new ArgumentException("Chest persistence requires an exact accepted mission run.");
        _dao = dao;
        _ownerId = ownerId;
        _questId = questId;
        _assigned = assigned;
        _parameters = parameters;
        _chests = parameters.Dungeon?.Chests ?? throw new ArgumentException("The mission has no resolved dungeon.", nameof(parameters));
        _items = items;
        _logger = logger;
    }

    public void Retire() => _retired = true;

    /// <summary>The rows a chest on <paramref name="site"/> rolls: the table of the kind it is drawn as, else the block's.</summary>
    List<Mobs.MobItemTableEntry> LootFor(MissionChestSite site) => _chests.LootFor(site.Template ?? _chests.Template);

    /// <summary>Called from the dungeon's build. False (with <see cref="DeferredReason"/>) means try again on the next arrival.</summary>
    internal bool Populate(QuestDungeonPlayfield world, DungeonWorldLayout dungeon)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(dungeon);
        if (_materialized || _retired)
            return true;
        if (_parameters.Quality is < 1 or > QuestDungeonTemplate.MaxMissionQuality)
            return Defer("accepted-quality-unavailable");
        if (!_chests.HasLoot && _chests.SitePool != true)
            return Defer("chest-loot-table-empty");
        IGameData data = world.GetRequiredService<IGameData>();
        IItemTemplateCatalog templates = world.GetRequiredService<IItemTemplateCatalog>();
        if (!TryGetAppearance(data, templates, out ChestSpawnDefinition appearance, out AORebirth.Core.GameData.CollisionSphereData sphere))
            return Defer("chest-collision-sphere-unavailable-or-invalid");

        // Placement is a function of the seed, so it is the same on every build of this dungeon.
        IReadOnlyList<MissionChestSite> sites;
        if (_chests.SitePool == true)
        {
            Static.StaticDungeonSitePool? pool = world.GetService<PlayfieldManager>()?.StaticDungeons?.Catalog.SitesFor(world.Layout.Generator.TemplatePlayfield);
            if (pool == null)
                return Defer("chest-site-pool-missing style=" + world.Layout.Generator.TemplatePlayfield);
            sites = world.PoolChestSites(dungeon, pool, new Random(unchecked(world.Layout.Seed * 48271)), new Random(unchecked(world.Layout.Seed * 16807 + 11)));
        }
        else
            sites = _chests.Places
                ? MissionChestPlacement.Plan(world.ChestSites(dungeon, _chests), _chests, new Random(unchecked(world.Layout.Seed * 48271)))
                : [];

        int[]? stored = ReadStored();
        if (stored == null)
        {
            HashItemMinter minter = world.GetRequiredService<HashItemMinter>();
            IItemInstanceIdAllocator ids = world.GetRequiredService<IItemInstanceIdAllocator>();
            var initial = new List<MissionChestInitialData>(sites.Count);
            var rolled = new List<(int LowId, int HighId, int Quality)>();
            foreach (MissionChestSite site in sites)
            {
                int container = ids.Allocate();
                // The chest's item table (its kind's, else the block's) rolls exactly as an NPC corpse's does, at the
                // mission quality.
                rolled.Clear();
                LootableDynel.RollItemTable(LootFor(site), _parameters.Quality, minter, Chest.LootCapacity, 0, rolled);
                var contents = new List<Item>(rolled.Count);
                foreach ((int lowId, int highId, int quality) in rolled)
                    contents.Add(minter.CreateWithNewInstance(lowId, highId, quality, ItemSource.Loot));
                initial.Add(new MissionChestInitialData
                {
                    ContainerInstance = container,
                    Items = contents.Select((item, slot) => new MissionItemInstanceData
                    {
                        InstanceId = item.InstanceId, ContainerType = (int)IdentityType.Container,
                        ContainerInstance = container, ContainerPlacement = slot, ItemType = (int)item.Identity.Type,
                        LowId = item.LowId, HighId = item.HighId, Quality = item.Quality,
                        StackCount = item.StackCount, Source = (byte)item.Source
                    }).ToArray()
                });
            }
            bool fresh = _dao.Execute(_ownerId, transaction =>
                transaction is IMissionChestPopulationTransaction chests
                    ? chests.TryInitializeChestPopulation(new MissionChestPopulationRequest
                    {
                        QuestId = _questId, AssignedAtUtcTicks = _assigned, NowUtcTicks = DateTime.UtcNow.Ticks, Chests = initial
                    })
                    : throw new InvalidOperationException("Mission DAO chest persistence is unavailable."));
            // Another build of this dungeon (another zone instance) may have committed first: use its chests.
            stored = fresh ? initial.Select(chest => chest.ContainerInstance).ToArray()
                : ReadStored() ?? throw new InvalidDataException("The mission chest population did not commit.");
            _logger.Info("Mission chests " + (fresh ? "rolled" : "reused") + " " + Context + " chests=" + stored.Length
                + " items=" + initial.Sum(chest => chest.Items.Count));
        }

        if (stored.Length != sites.Count)
            _logger.Warn("Mission chest count differs from the stored population " + Context + " stored=" + stored.Length
                + " planned=" + sites.Count + "; placing the first " + Math.Min(stored.Length, sites.Count));
        int count = Math.Min(stored.Length, sites.Count);
        IReadOnlySet<int> emptied = ReadEmptied();
        IInventoryRepository inventory = world.GetRequiredService<IInventoryRepository>();
        IItemTemplateCatalog catalog = world.GetRequiredService<IItemTemplateCatalog>();
        var registry = world.GetRequiredService<DynelRegistry>();
        var locality = world.GetRequiredService<PlayfieldLocality>();
        var heading = new Random(unchecked(world.Layout.Seed * 31 + 7));
        // Which chests are locked comes from the seed too (the chest block's LockedChancePercent), at the mission quality;
        // only a kind the block's LockableTemplates lists (all kinds when left out) can be locked.
        var locks = new Random(unchecked(world.Layout.Seed * 7349 + 3));
        // A pool-rolled chest kind is drawn as its own template, with its own collision sphere when GameData has one
        // (DynelCollision.json). Without one the radius is 0: those meshes (Barrel 8262, Box 44461, the skeletons and
        // androids, ...) carry a zero packed torso sphere, so the client gives them no collision sphere.
        var kinds = new Dictionary<int, (ChestSpawnDefinition Appearance, float Radius)>();
        for (int index = 0; index < count; index++)
        {
            (ChestSpawnDefinition Appearance, float Radius) look = (appearance, sphere.Radius);
            if (sites[index].Template is int kind && !kinds.TryGetValue(kind, out look))
            {
                ChestSpawnDefinition drawn = ChestSpawnDefinition.MissionChest(kind);
                look = MissionChestPlacement.TryGetChestSphere(data, templates, drawn, out var kindSphere)
                    ? (drawn, kindSphere.Radius)
                    : (drawn, 0f);
                kinds[kind] = look;
            }
            int lockDifficulty = _chests.RollLock(sites[index].Template ?? _chests.ChestTemplate, _parameters.Quality, locks);
            var chest = new Chest(new Identity { Type = IdentityType.Container, Instance = stored[index] }, Chest.LootCapacity, lockDifficulty)
            {
                Playfield = world,
                // The district points sit about 0.4 m above the floor (style 386: y 8.4 over a floor at 8.01); the chest
                // stands on the floor under its point, as an NPC spawned there does. No floor known: the point itself.
                // A site pool spot is where the recorded chest stood.
                Position = sites[index].FromPool ? sites[index].Position : world.SnapFeetToFloor(sites[index].Position),
                Rotation = Door.Heading(sites[index].HeadingDegrees is int yaw ? yaw : heading.Next(360)),
                SpawnSource = SpawnSource.ContentPlacement,
                SpawnDefinition = look.Appearance,
                CollisionRadius = look.Radius,
                RolledTable = LootFor(sites[index]),
                RolledQuality = _parameters.Quality,
                RolledFrom = "mission chest"
            };
            // Placement, heading and lock above are drawn for every chest, so a chest left out moves no other one.
            if (Prepare(chest, emptied, inventory, catalog) == null)
                continue;
            if (!registry.TryRegister(chest))
                throw new InvalidDataException("A persisted mission chest identity is already registered.");
            locality.RegisterDynel(chest);
        }
        _materialized = true;
        DeferredReason = null;
        return true;
    }

    /// <summary>
    /// What the chests are drawn as and their collision sphere: the chest block's template (<see cref="DungeonChestBlock.Template"/>),
    /// else the mission chest. A template the server cannot size (not in items.dat, no collision data) is drawn as the
    /// mission chest, with a warning, so the dungeon keeps its chests. False only when the mission chest cannot be sized.
    /// </summary>
    internal bool TryGetAppearance(IGameData data, IItemTemplateCatalog templates,
        out ChestSpawnDefinition appearance, out AORebirth.Core.GameData.CollisionSphereData sphere)
    {
        int template = _chests.ChestTemplate;
        appearance = ChestSpawnDefinition.MissionChest(template);
        if (MissionChestPlacement.TryGetChestSphere(data, templates, appearance, out sphere))
            return true;
        if (template == ChestSpawnDefinition.MissionChestTemplate)
            return false;
        _logger.Warn("Mission chest template " + template + " has no item template or collision sphere; using the mission chest "
            + Context);
        appearance = ChestSpawnDefinition.MissionChest();
        return MissionChestPlacement.TryGetChestSphere(data, templates, appearance, out sphere);
    }

    internal bool Defer(string reason)
    {
        if (!string.Equals(DeferredReason, reason, StringComparison.Ordinal))
            _logger.Warn("Mission chest population deferred " + Context + " reason=" + reason);
        DeferredReason = reason;
        return false;
    }

    string Context => "quest=" + _questId + " owner=" + _ownerId + " assigned=" + _assigned
        + " ql=" + _parameters.Quality + " seed=" + _parameters.Seed;

    /// <summary>
    /// Gives a chest of this run its access, reload and emptied hooks and loads its stored rows. Null when the chest was
    /// opened and emptied on an earlier build of the dungeon and still has no rows: it stays gone, as it went when it was
    /// emptied (bug #984). One listed as emptied whose rows are still stored (a take that never reached storage) is
    /// placed again with them, so no item is lost with it.
    /// </summary>
    internal Chest? Prepare(Chest chest, IReadOnlySet<int> emptied, IInventoryRepository inventory, IItemTemplateCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(chest);
        ArgumentNullException.ThrowIfNull(emptied);
        chest.AccessValidator = player => !_retired;
        chest.RefreshLoot = target => Refresh(target, inventory, catalog);
        chest.DespawnedEmpty = MarkEmptied;
        if (!Refresh(chest, inventory, catalog))
            throw new InvalidDataException("The persisted chest contents cannot be reconstructed.");
        return chest.Loot.Content.Count == 0 && emptied.Contains(chest.Identity.Instance) ? null : chest;
    }

    /// <summary>
    /// Records a chest of this run that was opened and emptied (<see cref="Chest.DespawnedEmpty"/>). Called on the tick,
    /// so the write is queued, behind the run's earlier ones; a later build waits for it (<see cref="ReadEmptied"/>). A
    /// write that fails is logged; the chest then comes back, empty, on a later build. What a chest holds never depends on
    /// this record: only its stored item rows say that. A Shadow Rift does (its blessing is no item), so a dungeon that
    /// stops waits for its writes.
    /// </summary>
    internal void MarkEmptied(Chest chest)
    {
        ArgumentNullException.ThrowIfNull(chest);
        if (_retired)
            return;
        int container = chest.Identity.Instance;
        var run = (_dao, _ownerId, _questId, _assigned);
        lock (EmptiedWrites)
        {
            EmptiedWrites.TryGetValue(run, out Task? earlier);
            Task write = (earlier ?? Task.CompletedTask).ContinueWith(_ => StoreEmptied(container), TaskScheduler.Default);
            EmptiedWrites[run] = write;
            write.ContinueWith(done =>
            {
                lock (EmptiedWrites)
                    if (EmptiedWrites.TryGetValue(run, out Task? last) && ReferenceEquals(last, done))
                        EmptiedWrites.Remove(run);
            }, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// The last queued emptied-chest write of each run that has one. Across instances, because every build of a dungeon
    /// makes its own population for the same run.
    /// </summary>
    static readonly Dictionary<(IMissionDao Dao, int Owner, string Quest, long Assigned), Task> EmptiedWrites = new();

    /// <summary>Returns once every emptied-chest write queued for this run has finished. Not on a tick.</summary>
    internal void WaitForEmptiedWrites()
    {
        Task? last;
        lock (EmptiedWrites)
            EmptiedWrites.TryGetValue((_dao, _ownerId, _questId, _assigned), out last);
        last?.Wait();
    }

    void StoreEmptied(int container)
    {
        // Written even when this build of the dungeon is gone by now: the mission may still run, and its next build needs it.
        // An ended mission has no stored population left and gets nothing.
        try
        {
            _dao.Execute(_ownerId, transaction =>
            {
                var key = new MissionKeyData(_ownerId, _questId);
                // Only while the run's population is stored: an ended mission's chests are already retired.
                if (transaction.GetFlag(key, MissionChestPopulationFlags.Key(_assigned)) == null)
                    return false;
                string flagKey = MissionChestPopulationFlags.EmptiedKey(_assigned);
                MissionFlagData? flag = transaction.GetFlag(key, flagKey);
                List<int> ids = flag?.Value is { } value ? [.. ParseIds(value)] : [];
                if (ids.Contains(container))
                    return false;
                ids.Add(container);
                long now = DateTime.UtcNow.Ticks;
                flag ??= new MissionFlagData { CharacterId = _ownerId, QuestId = _questId, FlagKey = flagKey, CreatedAtUtcTicks = now };
                flag.Value = string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)));
                flag.UpdatedAtUtcTicks = now;
                transaction.SaveFlag(key, flag);
                return true;
            });
        }
        catch (Exception exception)
        {
            _logger.Warn("Mission chest " + container.ToString(CultureInfo.InvariantCulture) + " was emptied but not recorded "
                + Context + ": " + exception.Message);
        }
    }

    /// <summary>The stored chests' container identities in placement order; null when this run has not rolled chests yet.</summary>
    int[]? ReadStored()
    {
        string? value = _dao.Execute(_ownerId, transaction =>
            transaction.GetFlag(new MissionKeyData(_ownerId, _questId), MissionChestPopulationFlags.Key(_assigned))?.Value);
        return value == null ? null : ParseIds(value);
    }

    /// <summary>The run's chests that were opened and emptied on an earlier build.</summary>
    internal IReadOnlySet<int> ReadEmptied()
    {
        WaitForEmptiedWrites();
        string? value = _dao.Execute(_ownerId, transaction =>
            transaction.GetFlag(new MissionKeyData(_ownerId, _questId), MissionChestPopulationFlags.EmptiedKey(_assigned))?.Value);
        return value == null ? new HashSet<int>() : new HashSet<int>(ParseIds(value));
    }

    static int[] ParseIds(string value)
    {
        if (value.Length == 0)
            return [];
        var ids = new List<int>();
        foreach (string part in value.Split(','))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0)
                throw new InvalidDataException("The stored mission chest list is invalid.");
            ids.Add(id);
        }
        return ids.ToArray();
    }

    bool Refresh(Chest chest, IInventoryRepository inventory, IItemTemplateCatalog catalog)
    {
        if (_retired)
            return false;
        // This runs under Chest.LootGate for every new opener. An uncertain prior transfer is
        // reconciled from row ownership before another player can be offered the old projection.
        IReadOnlyList<ItemInstanceRecord> rows = inventory.GetContainerItems(chest.Identity.Instance);
        if (rows.Count > Chest.LootCapacity || rows.Any(row => row.ContainerType != (int)IdentityType.Container
                || row.ContainerInstance != chest.Identity.Instance
                || row.ContainerPlacement < 0 || row.ContainerPlacement >= Chest.LootCapacity
                || row.InstanceId <= 0 || row.ItemType <= 0 || row.LowId <= 0 || row.HighId <= 0 || row.StackCount <= 0
                || row.Quality <= 0 || !catalog.TryGet(row.LowId, out _) || !catalog.TryGet(row.HighId, out _))
            || rows.Select(row => row.ContainerPlacement).Distinct().Count() != rows.Count)
            return false;
        // The durable rows are the chest's remaining contents; never delete, compact or replace them here.
        var items = rows.Select(row => (row.ContainerPlacement, Item: _items.Create(row.LowId, row.HighId,
            row.Quality, row.Source, row.StackCount, row.InstanceId,
            new Identity { Type = (IdentityType)row.ItemType, Instance = row.InstanceId }))).ToArray();
        if (items.Where((entry, index) => entry.Item.Quality != rows[index].Quality).Any())
            return false;
        chest.Loot.Content.Clear();
        foreach (var entry in items)
        {
            entry.Item.IsPersisted = true;
            if (!chest.Loot.Add(entry.ContainerPlacement, entry.Item))
                throw new InvalidDataException("A persisted chest item slot changed during reconstruction.");
        }
        return true;
    }
}
