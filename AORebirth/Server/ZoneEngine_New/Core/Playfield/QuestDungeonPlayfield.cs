namespace ZoneEngine_New.Core.Playfield;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using AORebirth.Core.GameData;


using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Utility.GameData.Missions;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Metrics;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Quests.Dungeons;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.WorldSimulation;

/// <summary>
/// A quest's ACG dungeon, generated from the quest's seed when someone enters. It holds no persistent world
/// state: when released it is simply built again from the same seed, doors included. Its doors are placed from
/// the layout's room connections, and its NPC spawn points from the style's district spawn points, moved and
/// turned into each placed room. A kill-target quest's target is placed at a spawn point in one of the rooms farthest
/// from the entrance. The building itself (geometry, doors, lifts, exit) is <see cref="AcgDungeonPlayfield"/>'s.
/// </summary>
public sealed class QuestDungeonPlayfield : AcgDungeonPlayfield
{
    bool _chestsReady;
    Exception? _chestPopulationFailure;
    /// <summary>District spawn points (room, point index) the population or the kill target took; chests avoid them.</summary>
    readonly HashSet<(int Room, int Point)> _usedPoints = new();
    readonly MissionItemObjectiveBinding? _objectiveItem;
    readonly MissionNpcObjectiveBinding? _objectiveNpc;
    readonly bool _spawnNpcObjective;
    readonly Func<Player, MissionObjectiveItem, bool>? _collectObjective;
    /// <summary>Where the team boss stands (<see cref="DungeonLayout.TeamBoss"/>), placed on every build whether or not it still lives.</summary>
    (int Room, System.Numerics.Vector3 At)? _teamBossAt;

    public QuestDungeonPlayfield(int playfieldId, string questId, DungeonLayout layout, MissionEntrancePlacement entrance,
        string? targetHash, int quality, IZoneLogger logger, IMessageRouter router, PlayfieldManager manager, PlayerHydrator hydrator, IGameData data,
        IItemBuilder items, HashItemMinter hashItems, IInventoryRepository inventory, IItemInstanceIdAllocator ids,
        InventoryMoveService moves, InventoryFlushService flush, TradeService trades, CharacterSnapshotService snapshot,
        IPlayfieldMetricsRegistry metrics, MissionItemObjectiveBinding? objectiveItem = null,
        Func<Player, MissionObjectiveItem, bool>? collectObjective = null, MissionNpcObjectiveBinding? npcObjective = null,
        DungeonKills? kills = null, bool spawnNpcObjective = true, MissionChestPopulation? chestPopulation = null)
        : base(playfieldId, layout, entrance, quality, logger, router,
            manager, hydrator, data, items, hashItems, inventory, ids, moves, flush, trades, snapshot, metrics)
    {
        QuestId = questId ?? throw new ArgumentNullException(nameof(questId));
        TargetHash = string.IsNullOrWhiteSpace(targetHash) ? null : targetHash;
        if (objectiveItem != null && (!objectiveItem.IsValid
            || !string.Equals(objectiveItem.QuestId, QuestId, StringComparison.Ordinal) || collectObjective == null))
            throw new ArgumentException("Invalid objective for this quest dungeon.", nameof(objectiveItem));
        _objectiveItem = objectiveItem;
        _collectObjective = collectObjective;
        if (npcObjective != null && (!npcObjective.IsValid
            || !string.Equals(npcObjective.QuestId, QuestId, StringComparison.Ordinal)))
            throw new ArgumentException("Invalid NPC objective for this quest dungeon.", nameof(npcObjective));
        _objectiveNpc = npcObjective;
        _spawnNpcObjective = spawnNpcObjective;
        Kills = kills;
        ChestPopulation = chestPopulation;
    }

    public string QuestId { get; }

    protected override string Label => "Quest dungeon " + QuestId;

    /// <summary>The population's kill ledger; null for a dungeon with no quest run to record against (tests).</summary>
    public DungeonKills? Kills { get; }

    /// <summary>Writes the kill ledger's checkpoint; the dungeon service sets it, and the dungeon calls it when it unloads.</summary>
    public Action<DungeonKills>? KillsCheckpoint { get; set; }

    /// <summary>
    /// While this says so, the dungeon stays loaded with nobody in it. For one nothing stores the kills and opened chests
    /// of (a city raid ship): released, it would be rebuilt from its seed with everything alive and full again.
    /// </summary>
    public Func<bool>? StaysLoadedWhileEmpty { get; set; }

    public MissionChestPopulation? ChestPopulation { get; }

    /// <summary>The NPC hash a kill-target quest wants killed here; null when the quest has no kill target.</summary>
    public string? TargetHash { get; }

    public override void Build()
    {
        if (IsBuilt) return;
        var locality = GetRequiredService<PlayfieldLocality>();
        AORebirth.World.Collision.DungeonWorldLayout? dungeon = BuildWorld(locality);

        if (dungeon != null)
        {
            PlaceObjective(dungeon);
            PlaceTeamBoss(dungeon);
            SpawnDoors(dungeon.Doors, locality);
            SpawnFloorTransitions(locality);
            SpawnObjectiveNpc(dungeon);
            SpawnTeamBoss();
            RegisterRoomNpcSlots(dungeon);
            AddDistrictSpawns(dungeon);
            SpawnRoomNpcs(dungeon);
            SpawnObjectiveItem(dungeon, locality);
        }

        EnsureChestPopulation();

        MarkBuilt();
    }

    /// <summary>Called during build and on the existing destination admission tick before visibility activates.</summary>
    internal bool EnsureChestPopulation()
    {
        if (_chestsReady || ChestPopulation == null || IsDisposed)
            return true;
        if (_chestPopulationFailure != null)
            throw new InvalidDataException("The mission chest population requires fresh dungeon reconstruction.", _chestPopulationFailure);
        if (Dungeon == null)
            return ChestPopulation.Defer("dungeon-geometry-unavailable");
        try
        {
            _chestsReady = ChestPopulation.Populate(this, Dungeon);
            return _chestsReady;
        }
        catch (Exception exception)
        {
            _chestPopulationFailure = exception;
            ChestPopulation.Retire();
            throw;
        }
    }

    /// <summary>
    /// The style playfield's Districts.json maps each template room (zone) to a district whose spawn points are in
    /// the style's world space; each placed room moves its district's points into the dungeon with the room's own
    /// transform, and they become ordinary hash spawn points of this playfield. Each room uses a random share of its
    /// points (the population block's SpawnChancePercent, scaled by its SpawnScalePercent), at least one unless the room
    /// rolled empty (its RoomChancePercent; at least one room still gets monsters), rolled from the dungeon seed so a rebuilt dungeon
    /// spawns in the same places; a point that would put more than MaxGroup monsters within GroupRadius is skipped, and so
    /// is one that would put more than LiftRoomMaxNpcs in a room a floor transition stands in.
    /// Quest dungeon NPCs do not respawn once killed.
    /// </summary>
    void AddDistrictSpawns(AORebirth.World.Collision.DungeonWorldLayout dungeon)
    {
        IReadOnlyList<AORebirth.World.Collision.DungeonRoomPlacement> placements = dungeon.Placements;
        if (placements.Count == 0)
            return;

        PlayfieldDistrictsData? districts = LoadStyleDistricts(GameData.RootPath, Layout.Generator.TemplatePlayfield, Logger);
        if (districts?.Districts == null)
            return;

        var byIndex = new Dictionary<int, PlayfieldDistrictEntry>();
        foreach (PlayfieldDistrictEntry district in districts.Districts)
        {
            if (district != null)
                byIndex[district.DistrictIndex] = district;
        }

        // Each placed room's district and its usable spawn points.
        var rooms = new List<(AORebirth.World.Collision.DungeonRoomPlacement Placement, PlayfieldDistrictEntry District, List<PlayfieldDistrictSpawnPoint> Points)>();
        foreach (AORebirth.World.Collision.DungeonRoomPlacement placement in placements)
        {
            // A room the population leaves to its own room NPCs (a boss room) gets no district monsters.
            if (Layout.Population.Excludes(placement.Template.Name))
                continue;
            int zone = placement.Template.InstanceId;
            int districtIndex = districts.ZoneToDistrictMap is { } map && zone >= 0 && zone < map.Length ? map[zone] : zone;
            if (!byIndex.TryGetValue(districtIndex, out PlayfieldDistrictEntry? district))
                continue;

            var points = new List<PlayfieldDistrictSpawnPoint>();
            foreach (PlayfieldDistrictSpawnPoint point in district.SpawnPoints ?? [])
            {
                if (point?.Position is { Length: >= 3 })
                    points.Add(point);
            }

            if (points.Count > 0)
                rooms.Add((placement, district, points));
        }

        var spawns = GetRequiredService<HashSpawnSystem>();
        (int Room, PlayfieldDistrictSpawnPoint Point)? target = _objectiveNpc != null || TargetHash == null
            ? null : PlaceTarget(dungeon, rooms, spawns);

        DungeonPopulationBlock population = Layout.Population;
        if (population.Npcs is not { Length: > 0 } npcs)
        {
            Logger.Warn("Quest dungeon " + QuestId + ": the population names no NPCs; none spawn");
            return;
        }

        // Only NPCs that can stay in the mission's level range spawn, each at a level it holds in that range.
        var fielding = new DungeonPopulationRoll(population, GameData, Quality);
        if (fielding.LeftOut.Count > 0)
        {
            (int low, int high) = population.LevelRange(Quality);
            Logger.Warn("Quest dungeon " + QuestId + ": NPCs with no level in " + low + "-" + high + " left out: "
                + string.Join(",", fielding.LeftOut)
                + (fielding.FieldsRange ? string.Empty : "; none can, so the population spawns as named"));
        }

        // Max group: every monster placed so far (the objective NPC and the kill target too); a point is skipped when
        // MaxGroup monsters already stand within GroupRadius of it, counting the ones it would add.
        int maxGroup = population.MaxGroup ?? int.MaxValue;
        float groupRadius = population.GroupRadius ?? 0f;
        var placedMonsters = new List<System.Numerics.Vector3>();
        if (_objectiveNpc != null)
            placedMonsters.Add(new System.Numerics.Vector3(_objectiveNpc.X, _objectiveNpc.Y, _objectiveNpc.Z));
        if (_teamBossAt is { } boss)
            placedMonsters.Add(boss.At);
        if (target is { } placedTarget && placedTarget.Point.Position is { Length: >= 3 } targetPosition)
        {
            AORebirth.World.Collision.DungeonRoomPlacement? targetRoom = null;
            foreach (var room in rooms)
                if (room.Placement.Index == placedTarget.Room)
                    targetRoom = room.Placement;
            if (targetRoom != null)
                placedMonsters.Add(targetRoom.TransformTemplatePoint(
                    new System.Numerics.Vector3(targetPosition[0], targetPosition[1], targetPosition[2])));
        }
        bool Crowded(System.Numerics.Vector3 at, int adding)
        {
            if (adding > maxGroup)
                return true;
            float radiusSquared = groupRadius * groupRadius;
            int near = 0;
            foreach (System.Numerics.Vector3 other in placedMonsters)
                if (System.Numerics.Vector3.DistanceSquared(at, other) <= radiusSquared && ++near + adding > maxGroup)
                    return true;
            return false;
        }

        // Lift rooms: the rooms a floor transition stands in, at either end, hold at most LiftRoomMaxNpcs monsters, the
        // objective NPC and the kill target counted, so a player arriving by lift meets no more than that where they land.
        int liftRoomMax = population.LiftRoomMaxNpcs ?? int.MaxValue;
        var liftRooms = new HashSet<int>();
        if (population.LiftRoomMaxNpcs != null)
        {
            foreach (AORebirth.DungeonGenerator.DungeonFloorTransition transition in Layout.FloorTransitions)
            {
                liftRooms.Add(transition.From.RoomIndex);
                liftRooms.Add(transition.To.RoomIndex);
            }
        }

        // Room occupancy (the population's RoomChancePercent): which rooms not holding the kill target get monsters at all,
        // at least one of them; rolled on its own stream so each room's spawn roll below is unchanged by it.
        bool HoldsTarget(int roomIndex) => _objectiveNpc?.RoomIndex == roomIndex || _teamBossAt?.Room == roomIndex
            || target is { } held && held.Room == roomIndex;
        var openRooms = new List<int>();
        foreach (var room in rooms)
            if (!HoldsTarget(room.Placement.Index))
                openRooms.Add(room.Placement.Index);
        bool[] openOccupied = population.RollOccupiedRooms(openRooms.Count, Layout.Seed);
        var emptyRooms = new HashSet<int>();
        for (int i = 0; i < openRooms.Count; i++)
            if (!openOccupied[i])
                emptyRooms.Add(openRooms[i]);

        int added = 0;
        int skipped = 0;
        int crowded = 0;
        int liftCapped = 0;
        foreach ((AORebirth.World.Collision.DungeonRoomPlacement placement, PlayfieldDistrictEntry district, List<PlayfieldDistrictSpawnPoint> points) in rooms)
        {
            // The target's point is taken; the target counts as that room's NPC.
            bool holdsFrozenTarget = _objectiveNpc?.RoomIndex == placement.Index;
            bool holdsBoss = _teamBossAt?.Room == placement.Index;
            bool holdsTarget = HoldsTarget(placement.Index);
            bool liftRoom = liftRooms.Contains(placement.Index);
            int roomMonsters = (holdsFrozenTarget ? 1 : 0) + (holdsBoss ? 1 : 0)
                + (target is { } inRoom && inRoom.Room == placement.Index ? 1 : 0);
            var candidates = points.FindAll(point =>
                !(target is { } legacyTarget && legacyTarget.Room == placement.Index && ReferenceEquals(point, legacyTarget.Point))
                && !(holdsFrozenTarget && IsObjectiveNpcPoint(placement, point))
                && !(holdsBoss && IsTeamBossPoint(placement, point)));
            if (candidates.Count == 0)
                continue;

            var roll = new Random(unchecked((Layout.Seed * 7919) ^ ((placement.Index + 1) * 104729)));
            roll.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(candidates));
            int wanted = population.RollRoomCount(roll, candidates.Count, holdsTarget, occupied: !emptyRooms.Contains(placement.Index));
            int placedInRoom = 0;
            foreach (PlayfieldDistrictSpawnPoint point in candidates)
            {
                if (placedInRoom >= wanted)
                    break;

                float[] position = point.Position;
                System.Numerics.Vector3 placed = placement.TransformTemplatePoint(
                    new System.Numerics.Vector3(position[0], position[1], position[2]));
                // The block's spread rolls each spawn's own level; without one the whole population is at the quality.
                (string hash, int populationLevel) = fielding.Next(roll);
                string pointKey = "r" + placement.Index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + "p" + Array.IndexOf(district.SpawnPoints!, point).ToString(System.Globalization.CultureInfo.InvariantCulture);
                // With a kill ledger the point's branches are fixed now, so each gets a slot: a killed slot never spawns
                // again, and a respawn after the cell slept rebinds the new actor to its slot.
                MobTemplate[]? branches = null;
                int firstSlot = Kills?.Total ?? 0;
                if (Kills != null)
                {
                    branches = ResolveBranches(hash, Math.Max(1, populationLevel));
                    if (branches.Length == 0)
                    {
                        skipped++;
                        continue;
                    }
                }
                if (liftRoom && roomMonsters + (branches?.Length ?? 1) > liftRoomMax)
                {
                    liftCapped++;
                    continue;
                }
                if (Crowded(placed, branches?.Length ?? 1))
                {
                    crowded++;
                    continue;
                }
                if (branches != null && Kills != null)
                {
                    for (int branch = 0; branch < branches.Length; branch++)
                        Kills.RegisterSlot(DungeonKills.Slot(pointKey, branch));
                }
                DungeonKills? kills = Kills;
                if (spawns.AddPlacedDistrictPoint(hash, district,
                        new AORebirth.Core.Vector.Vector3(placed.X, placed.Y, placed.Z), point.Radius,
                        useDistrictLevels: false, respawns: false, requestedLevel: populationLevel > 0 ? populationLevel : null,
                        frozenTemplates: branches,
                        onBranchSpawned: kills == null ? null : (actor, branch) => kills.Bind(actor, DungeonKills.Slot(pointKey, branch)),
                        isBranchKilled: kills == null ? null : branch => kills.IsKilled(DungeonKills.Slot(pointKey, branch)),
                        assistanceRadius: population.AssistanceRadius ?? 0, configure: population.ApplyTo))
                {
                    _usedPoints.Add((placement.Index, Array.IndexOf(district.SpawnPoints!, point)));
                    for (int monster = 0; monster < (branches?.Length ?? 1); monster++)
                        placedMonsters.Add(placed);
                    roomMonsters += branches?.Length ?? 1;
                    placedInRoom++;
                    added++;
                }
                else
                {
                    Kills?.RollbackSlots(firstSlot);
                    skipped++;
                }
            }
        }

        Logger.Info("Quest dungeon " + QuestId + " spawn points=" + added + " skipped=" + skipped + " crowded=" + crowded
            + " liftCapped=" + liftCapped + " maxGroup=" + (population.MaxGroup?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-")
            + " requestedNpcLevel=" + Quality + (population.LevelSpreadPercent > 0 ? "±" + population.LevelSpreadPercent + "%" : string.Empty)
            + " families=" + string.Join(",", fielding.Npcs));
    }

    /// <summary>
    /// Gives every room NPC players can fight its kill slot, before the population's: a mission in progress when the
    /// style's spawn points are edited keeps these ordinals, so a killed one does not stand again with its loot.
    /// </summary>
    void RegisterRoomNpcSlots(AORebirth.World.Collision.DungeonWorldLayout dungeon)
    {
        if (Kills == null || Layout.Population.RoomNpcs is not { Count: > 0 } entries)
            return;
        foreach (AORebirth.World.Collision.DungeonRoomPlacement placement in dungeon.Placements)
        {
            for (int index = 0; index < entries.Count; index++)
            {
                if (entries[index] is { ServerOnly: false } entry
                    && string.Equals(entry.Room, placement.Template.Name, StringComparison.Ordinal))
                    Kills.RegisterSlot(DungeonKills.RoomNpcSlot(placement.Index, index));
            }
        }
    }

    /// <summary>
    /// The population's <see cref="DungeonPopulationBlock.RoomNpcs"/>: each placed once in every placed room of its
    /// template, at its template point moved into the room, at the mission quality, facing its heading turned by the
    /// room's own turn (so a director's program, which places the fight in its own frame, follows the room). They do not
    /// respawn; an unknown hash is logged and skipped. One that players can see and fight belongs to the population (its
    /// temper and clan) and to the kill ledger, so a rebuilt dungeon does not bring it and its loot back; a server-only
    /// director is neither.
    /// </summary>
    void SpawnRoomNpcs(AORebirth.World.Collision.DungeonWorldLayout dungeon)
    {
        if (Layout.Population.RoomNpcs is not { Count: > 0 } entries)
            return;
        var spawner = GetRequiredService<SpawnService>();
        foreach (AORebirth.World.Collision.DungeonRoomPlacement placement in dungeon.Placements)
        {
            for (int index = 0; index < entries.Count; index++)
            {
                DungeonRoomNpc entry = entries[index];
                if (entry?.Position is not { Length: 3 } point || entry.Hash == null
                    || !string.Equals(entry.Room, placement.Template.Name, StringComparison.Ordinal))
                    continue;
                string? slot = entry.ServerOnly ? null : DungeonKills.RoomNpcSlot(placement.Index, index);
                if (slot != null && Kills?.IsKilled(slot) == true)
                    continue;
                if (!GameData.TryResolveMobTemplate(entry.Hash, Math.Max(1, Quality), out MobTemplate template)
                    || template.UnresolvedPlaceholder || !NpcTemplateValidation.CanSpawn(template))
                {
                    Logger.Warn("Quest dungeon " + QuestId + ": room NPC " + entry.Hash + " for " + entry.Room + " has no spawnable template; skipped");
                    continue;
                }

                System.Numerics.Vector3 at = placement.TransformTemplatePoint(new System.Numerics.Vector3(point[0], point[1], point[2]));
                // Facing quadrant q turns the template's +z to the room's: quarter turns of 90 degrees, as the room's
                // geometry is turned (DungeonRoomPlacer.RotateY), plus the entry's own heading.
                int turns = (placement.Facing - placement.Template.TemplateFacing) & 3;
                float yaw = (entry.Heading + turns * 90f) * MathF.PI / 180f;
                NpcCharacter npc = spawner.SpawnMob(template, new AORebirth.Core.Vector.Vector3(at.X, at.Y, at.Z),
                    DungeonLayout.YawHeading(yaw), Math.Max(1, Quality), SpawnSource.HashSpawn, spawnHash: entry.Hash,
                    configure: actor =>
                    {
                        actor.ServerOnly = entry.ServerOnly;
                        if (!entry.ServerOnly)
                            Layout.Population.ApplyTo(actor);
                    }, attachDefaultBrain: !entry.ServerOnly);
                if (slot != null)
                    Kills?.Bind(npc, slot);
                Logger.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "Quest dungeon {0} room NPC {1} hash={2} in room {3} ({4}) at ({5:0.#}, {6:0.#}, {7:0.#})",
                    QuestId, npc.Identity.Instance, entry.Hash, placement.Index, placement.Template.Name, at.X, at.Y, at.Z));
            }
        }
    }

    /// <summary>
    /// The objective's room and point come from the layout seed, so the accepted binding carries only the NPC or item
    /// and its identity; the same seed always lands it in the same place. A binding that already holds a position
    /// (one accepted before this derivation) keeps it.
    /// </summary>
    void PlaceObjective(AORebirth.World.Collision.DungeonWorldLayout dungeon)
    {
        MissionNpcObjectiveBinding? npc = _objectiveNpc;
        MissionItemObjectiveBinding? item = _objectiveItem is { IsSourceItem: false } placed ? placed : null;
        if ((npc == null || npc.RoomIndex > 0) && (item == null || item.RoomIndex > 0))
            return;
        if (!DungeonObjectivePlacement.TrySelect(dungeon, GameData.RootPath, Layout, Logger,
                out int room, out AORebirth.Core.Vector.Vector3 point))
            throw new InvalidDataException("The dungeon has no reachable objective room.");
        if (npc is { RoomIndex: <= 0 })
        {
            npc.RoomIndex = room;
            npc.X = point.xf; npc.Y = point.yf; npc.Z = point.zf;
        }
        if (item is { RoomIndex: <= 0 })
        {
            item.RoomIndex = room;
            item.X = point.xf; item.Y = point.yf; item.Z = point.zf;
        }
    }

    /// <summary>
    /// Where chests may stand: every district spawn point in a chest-eligible room that the population, the kill target
    /// and the objective left free. Same order on every build, so the seeded chest plan is stable.
    /// </summary>
    internal IReadOnlyList<MissionChestSite> ChestSites(AORebirth.World.Collision.DungeonWorldLayout dungeon, DungeonChestBlock chests)
    {
        var sites = new List<MissionChestSite>();
        HashSet<int> eligible = MissionChestPlacement.EligibleRooms(dungeon, Layout, GameData.RootPath, chests);
        PlayfieldDistrictsData? districts = eligible.Count == 0 ? null : LoadStyleDistricts(GameData.RootPath, Layout.Generator.TemplatePlayfield, Logger);
        if (districts?.Districts == null)
            return sites;
        var byIndex = new Dictionary<int, PlayfieldDistrictEntry>();
        foreach (PlayfieldDistrictEntry district in districts.Districts)
            if (district != null)
                byIndex[district.DistrictIndex] = district;
        foreach (AORebirth.World.Collision.DungeonRoomPlacement placement in dungeon.Placements)
        {
            if (!eligible.Contains(placement.Index))
                continue;
            int zone = placement.Template.InstanceId;
            int districtIndex = districts.ZoneToDistrictMap is { } map && zone >= 0 && zone < map.Length ? map[zone] : zone;
            if (!byIndex.TryGetValue(districtIndex, out PlayfieldDistrictEntry? district) || district.SpawnPoints == null)
                continue;
            for (int index = 0; index < district.SpawnPoints.Length; index++)
            {
                PlayfieldDistrictSpawnPoint? point = district.SpawnPoints[index];
                if (point?.Position is not { Length: >= 3 } raw || _usedPoints.Contains((placement.Index, index)))
                    continue;
                System.Numerics.Vector3 placed = placement.TransformTemplatePoint(new System.Numerics.Vector3(raw[0], raw[1], raw[2]));
                if (!float.IsFinite(placed.X) || !float.IsFinite(placed.Y) || !float.IsFinite(placed.Z) || IsObjectivePoint(placed))
                    continue;
                sites.Add(new MissionChestSite(placement.Index, new AORebirth.Core.Vector.Vector3(placed.X, placed.Y, placed.Z)));
            }
        }
        return sites;
    }

    /// <summary>
    /// Where chests stand from the style's site pool: for each placed room, its template's PerRoom rolled on its recorded
    /// spots as a static dungeon picks them, clear of the objective and of each other, each chest's kind rolled by weight
    /// from the pool's chest kinds. Every chest stands unrotated: stock sends RK mission chests with an identity rotation
    /// (2,522 of 2,522 recorded), whatever the room's turn.
    /// </summary>
    internal IReadOnlyList<MissionChestSite> PoolChestSites(AORebirth.World.Collision.DungeonWorldLayout dungeon,
        ZoneEngine_New.Core.Quests.Dungeons.Static.StaticDungeonSitePool pool, Random random, Random kinds)
    {
        var sites = new List<MissionChestSite>();
        var taken = new List<System.Numerics.Vector3>();
        if (_objectiveNpc != null)
            taken.Add(new System.Numerics.Vector3(_objectiveNpc.X, _objectiveNpc.Y, _objectiveNpc.Z));
        if (_objectiveItem != null)
            taken.Add(new System.Numerics.Vector3(_objectiveItem.X, _objectiveItem.Y, _objectiveItem.Z));
        if (_teamBossAt is { } boss)
            taken.Add(boss.At);
        foreach (AORebirth.World.Collision.DungeonRoomPlacement placement in dungeon.Placements)
        {
            if (!pool.Rooms.TryGetValue(placement.Template.Name, out var room) || room.Chests == null)
                continue;
            foreach (var spot in StaticDungeonPlayfield.PickSpots(room.Chests, random, placement, taken))
            {
                System.Numerics.Vector3 world = StaticDungeonPlayfield.SpotWorld(placement, spot);
                taken.Add(world);
                sites.Add(new MissionChestSite(placement.Index, new AORebirth.Core.Vector.Vector3(world.X, world.Y, world.Z), 0, FromPool: true,
                    Template: RollChestKind(pool.ChestTemplates, kinds)));
            }
        }
        return sites;
    }

    static int? RollChestKind(IReadOnlyList<ZoneEngine_New.Core.Quests.Dungeons.Static.StaticDungeonChestKind> kinds, Random random)
    {
        if (kinds.Count == 0)
            return null;
        double pick = random.NextDouble() * kinds.Sum(kind => kind.Weight);
        foreach (var kind in kinds)
        {
            pick -= kind.Weight;
            if (pick < 0)
                return kind.Template;
        }
        return kinds[^1].Template;
    }

    bool IsObjectivePoint(System.Numerics.Vector3 placed)
        => (_objectiveNpc != null && placed.X == _objectiveNpc.X && placed.Y == _objectiveNpc.Y && placed.Z == _objectiveNpc.Z)
            || (_objectiveItem != null && placed.X == _objectiveItem.X && placed.Y == _objectiveItem.Y && placed.Z == _objectiveItem.Z)
            || (_teamBossAt is { } boss && placed == boss.At);

    /// <summary>The templates a district point spawns for <paramref name="hash"/> at <paramref name="level"/>: the point's branches.</summary>
    MobTemplate[] ResolveBranches(string hash, int level)
    {
        var resolved = new List<MobTemplate>();
        GameData.CollectMobSpawns(hash, level, resolved);
        return resolved.Where(template => !template.UnresolvedPlaceholder && NpcTemplateValidation.CanSpawn(template)).ToArray();
    }

    bool IsObjectiveNpcPoint(AORebirth.World.Collision.DungeonRoomPlacement placement, PlayfieldDistrictSpawnPoint point)
    {
        if (_objectiveNpc == null)
            return false;
        System.Numerics.Vector3 placed = placement.TransformTemplatePoint(
            new System.Numerics.Vector3(point.Position[0], point.Position[1], point.Position[2]));
        return placed.X == _objectiveNpc.X && placed.Y == _objectiveNpc.Y && placed.Z == _objectiveNpc.Z;
    }

    bool IsTeamBossPoint(AORebirth.World.Collision.DungeonRoomPlacement placement, PlayfieldDistrictSpawnPoint point)
        => _teamBossAt is { } boss && placement.TransformTemplatePoint(
            new System.Numerics.Vector3(point.Position[0], point.Position[1], point.Position[2])) == boss.At;

    /// <summary>
    /// Places the team boss (<see cref="DungeonLayout.TeamBoss"/>) beside the objective in its boss room
    /// (<see cref="DungeonObjectivePlacement.TrySelectGuard"/>). Placed on every build, killed or not, so the population
    /// around it rolls the same each time and the kill ledger's ordinals hold.
    /// </summary>
    void PlaceTeamBoss(AORebirth.World.Collision.DungeonWorldLayout dungeon)
    {
        if (Layout.TeamBoss is not { IsValid: true } || _objectiveNpc != null)
            return;
        if (!DungeonObjectivePlacement.TrySelectGuard(dungeon, GameData.RootPath, Layout, Logger, out int room, out System.Numerics.Vector3 at))
        {
            Logger.Warn("Quest dungeon " + QuestId + ": no room for its team boss; none spawns");
            return;
        }
        _teamBossAt = (room, at);
    }

    /// <summary>
    /// Spawns the team boss where <see cref="PlaceTeamBoss"/> put it, unless the kill ledger has it dead. It fights with the
    /// population (its temper and clan, at the objective level and the team boss size) and does not respawn. Its kill slot is
    /// registered first, before the population's, whether it spawns or not.
    /// </summary>
    void SpawnTeamBoss()
    {
        if (_teamBossAt is not { } placed || Layout.TeamBoss is not { } boss)
            return;
        Kills?.RegisterSlot(DungeonKills.TeamBossSlot);
        if (Kills?.IsKilled(DungeonKills.TeamBossSlot) == true)
            return;
        if (!GameData.TryResolveMobTemplate(boss.NpcHash, boss.Quality, out MobTemplate template)
            || template.UnresolvedPlaceholder || !NpcTemplateValidation.CanSpawn(template)
            || !string.Equals(template.Hash, boss.NpcHash, StringComparison.Ordinal) || template.Has(NpcFeature.NoCombat))
        {
            Logger.Warn("Quest dungeon " + QuestId + ": team boss " + boss.NpcHash + " has no spawnable template; none spawns");
            return;
        }

        int? bossScale = boss.ScalePercent;
        NpcCharacter npc = GetRequiredService<SpawnService>().SpawnMob(template,
            new AORebirth.Core.Vector.Vector3(placed.At.X, placed.At.Y, placed.At.Z),
            new AORebirth.Core.Vector.Quaternion(0, 0, 0, 1), boss.Quality,
            SpawnSource.HashSpawn, spawnHash: boss.NpcHash,
            configure: actor =>
            {
                Layout.Population.ApplyTo(actor);
                if (bossScale is int scale)
                {
                    int baseScale = actor.Stats.TryGetValue(CharacterStat.Scale, out int held) && !StatCollection.IsUnset(held)
                        ? Math.Max(1, held) : 100;
                    actor.Stats.Set(CharacterStat.Scale, Math.Max(1, (int)((long)baseScale * scale / 100)));
                }
            },
            fixedIdentity: boss.Identity);
        Kills?.Bind(npc, DungeonKills.TeamBossSlot);
        Logger.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "Quest dungeon {0} team boss {1}:{2} hash={3} in room {4} at ({5:0.#}, {6:0.#}, {7:0.#}) scale={8}",
            QuestId, (int)npc.Identity.Type, npc.Identity.Instance, boss.NpcHash, placed.Room,
            npc.Position.xf, npc.Position.yf, npc.Position.zf, npc.Stats.GetOrZero(CharacterStat.Scale)));
    }

    /// <summary>
    /// The mission still needs its NPC, killed before or not. Killed but not earned (by someone without the mission, with
    /// nobody near, or a crash before the earn was stored) it stands again, or the mission could never be finished.
    /// </summary>
    internal bool ObjectiveNpcStands => _objectiveNpc != null && _spawnNpcObjective;

    /// <summary>EXPLOIT guard: one that stands again is worth only the mission (<see cref="NpcCharacter.IsReturnedObjective"/>).</summary>
    internal void BindObjectiveNpc(NpcCharacter npc)
    {
        if (Kills?.IsKilled(DungeonKills.ObjectiveSlot) == true)
            npc.MarkReturnedObjective();
        Kills?.Bind(npc, DungeonKills.ObjectiveSlot);
    }

    void SpawnObjectiveNpc(AORebirth.World.Collision.DungeonWorldLayout dungeon)
    {
        if (!ObjectiveNpcStands)
            return;
        if (_objectiveNpc!.RoomIndex >= dungeon.Placements.Count
            || DungeonObjectivePlacement.RoomDistances(dungeon, Layout)[_objectiveNpc.RoomIndex] <= 0)
            throw new InvalidDataException("Accepted NPC objective room is unavailable.");
        if (!GameData.TryResolveMobTemplate(_objectiveNpc.NpcHash, _objectiveNpc.Quality, out MobTemplate template)
            || template.UnresolvedPlaceholder || !NpcTemplateValidation.CanSpawn(template)
            || !string.Equals(template.Hash, _objectiveNpc.NpcHash, StringComparison.Ordinal)
            || (_objectiveNpc.MissionType == 0 && template.Has(NpcFeature.NoCombat)))
            throw new InvalidDataException("Accepted NPC objective template is unavailable.");

        int? objectiveScale = _objectiveNpc.ScalePercent;
        // A kill objective is one of the population: as aggressive, and of the same clan, as the monsters around it.
        // Any other objective NPC (one to find or talk to) keeps its template's temper.
        bool fightsWithPopulation = _objectiveNpc.MissionType == 0;
        NpcCharacter npc = GetRequiredService<SpawnService>().SpawnMob(template,
            new AORebirth.Core.Vector.Vector3(_objectiveNpc.X, _objectiveNpc.Y, _objectiveNpc.Z),
            new AORebirth.Core.Vector.Quaternion(0, 0, 0, 1), _objectiveNpc.Quality,
            SpawnSource.HashSpawn, spawnHash: _objectiveNpc.NpcHash,
            configure: actor =>
            {
                if (fightsWithPopulation)
                    Layout.Population.ApplyTo(actor);
                else
                    Layout.Population.ApplyScale(actor);
                Layout.Objective.ApplyTo(actor);
                // The policy percent scales the template's own size (Master of Time and Space is 600, a human 100), or
                // the population's Scales entry for it; it is not an absolute Scale, or a large boss would shrink to a
                // fifth of its catalog size.
                if (objectiveScale is int scale)
                {
                    int baseScale = actor.Stats.TryGetValue(CharacterStat.Scale, out int held) && !StatCollection.IsUnset(held)
                        ? Math.Max(1, held) : 100;
                    actor.Stats.Set(CharacterStat.Scale, Math.Max(1, (int)((long)baseScale * scale / 100)));
                }
            },
            fixedIdentity: _objectiveNpc.Identity);
        BindObjectiveNpc(npc);
        Logger.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "Quest dungeon {0} objective NPC {1}:{2} hash={3} in room {4} at ({5:0.#}, {6:0.#}, {7:0.#}) scale={8}",
            QuestId, (int)npc.Identity.Type, npc.Identity.Instance, _objectiveNpc.NpcHash,
            _objectiveNpc.RoomIndex, npc.Position.xf, npc.Position.yf, npc.Position.zf,
            npc.Stats.GetOrZero(CharacterStat.Scale)));
    }

    /// <summary>
    /// Places the kill target at a spawn point of a room as far from the entrance (in doors) as the layout goes,
    /// picked from the seed so a rebuilt dungeon puts it in the same place. Only rooms reachable from the entrance
    /// count. Falls back to nearer rooms when the farthest have no spawnable point. The target spawns once.
    /// </summary>
    (int Room, PlayfieldDistrictSpawnPoint Point)? PlaceTarget(AORebirth.World.Collision.DungeonWorldLayout dungeon,
        List<(AORebirth.World.Collision.DungeonRoomPlacement Placement, PlayfieldDistrictEntry District, List<PlayfieldDistrictSpawnPoint> Points)> rooms,
        HashSpawnSystem spawns)
    {
        int[] distance = DungeonObjectivePlacement.RoomDistances(dungeon, Layout);

        var roll = new Random(unchecked(Layout.Seed * 31337));
        var byDistance = new List<int>();
        for (int i = 0; i < rooms.Count; i++)
        {
            if (distance[rooms[i].Placement.Index] > 0)
                byDistance.Add(i);
        }

        // Farthest first; rooms at the same distance in a seeded order.
        var order = byDistance.Select(i => (Index: i, Tie: roll.Next())).OrderByDescending(pair => distance[rooms[pair.Index].Placement.Index])
            .ThenBy(pair => pair.Tie).Select(pair => pair.Index).ToList();
        foreach (int i in order)
        {
            (AORebirth.World.Collision.DungeonRoomPlacement placement, PlayfieldDistrictEntry district, List<PlayfieldDistrictSpawnPoint> points) = rooms[i];
            var shuffled = new List<PlayfieldDistrictSpawnPoint>(points);
            roll.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(shuffled));
            foreach (PlayfieldDistrictSpawnPoint point in shuffled)
            {
                System.Numerics.Vector3 placed = placement.TransformTemplatePoint(
                    new System.Numerics.Vector3(point.Position[0], point.Position[1], point.Position[2]));
                if (!spawns.AddPlacedDistrictPoint(TargetHash!, district, new AORebirth.Core.Vector.Vector3(placed.X, placed.Y, placed.Z),
                        point.Radius, useDistrictLevels: false, respawns: false,
                        assistanceRadius: Layout.Population.AssistanceRadius ?? 0, configure: Layout.Population.ApplyTo))
                    continue;
                _usedPoints.Add((placement.Index, Array.IndexOf(district.SpawnPoints!, point)));

                Logger.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "Quest dungeon {0} kill target {1} in room {2} ({3}), {4} doors from the entrance, at ({5:0.#}, {6:0.#}, {7:0.#})",
                    QuestId, TargetHash, placement.Index, placement.Template.Name, distance[placement.Index], placed.X, placed.Y, placed.Z));
                return (placement.Index, point);
            }
        }

        Logger.Warn("Quest dungeon " + QuestId + ": kill target " + TargetHash + " could not be placed (unspawnable hash or no reachable spawn point)");
        return null;
    }

    void SpawnObjectiveItem(AORebirth.World.Collision.DungeonWorldLayout dungeon, PlayfieldLocality locality)
    {
        if (_objectiveItem == null)
            return;
        if (_objectiveItem.RoomIndex >= dungeon.Placements.Count
            || DungeonObjectivePlacement.RoomDistances(dungeon, Layout)[_objectiveItem.RoomIndex] <= 0)
            throw new InvalidDataException("Accepted objective room is unavailable.");
        var item = new MissionObjectiveItem(_objectiveItem,
            GetRequiredService<IItemBuilder>().CreateTemplate(_objectiveItem.LowId, _objectiveItem.HighId, _objectiveItem.Quality),
            _collectObjective!)
        {
            Playfield = this,
            // The district points sit about 0.4 m above the floor: the objective stands on the floor under its point, as
            // a mission chest does (bug #686). No floor known: the point itself.
            Position = SnapFeetToFloor(new AORebirth.Core.Vector.Vector3(_objectiveItem.X, _objectiveItem.Y, _objectiveItem.Z)),
            Rotation = new AORebirth.Core.Vector.Quaternion(0, 0, 0, 1)
        };
        if (!GetRequiredService<DynelRegistry>().TryRegister(item))
            throw new InvalidDataException("Accepted objective identity is already registered.");
        locality.RegisterDynel(item);
    }

    protected override void OnDispose()
    {
        if (Kills != null)
            KillsCheckpoint?.Invoke(Kills);
        ChestPopulation?.Retire();
        // The process may be stopping; a chest despawned a moment ago is recorded first.
        ChestPopulation?.WaitForEmptiedWrites();
        base.OnDispose();
    }
}
