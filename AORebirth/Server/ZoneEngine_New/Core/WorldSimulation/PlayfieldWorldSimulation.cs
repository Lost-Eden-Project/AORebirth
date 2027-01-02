namespace ZoneEngine_New.Core.WorldSimulation
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;

    using AODB.Common.RDBObjects;

    using AORebirth.Core.GameData;
    using AORebirth.World.Collision;

    using N3Lite;
    using N3Lite.Surfaces;

    using Utility;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Movement;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;

    using EventType = AORebirth.Enums.EventType;
    using AoVector3 = AORebirth.Core.Vector.Vector3;
    using AoQuaternion = AORebirth.Core.Vector.Quaternion;
    using IdentityType = LostEden.Protocol.GameData.IdentityType;
    using Identity = LostEden.Protocol.GameData.Identity;
    using PlayfieldType = ZoneEngine_New.Core.Playfield.Playfield;

    /// <summary>A resolved zone transition: where it goes, and which trigger produced it.</summary>
    public readonly record struct ZoneCrossing(int DestPlayfieldId, AoVector3 Landing, ZoneTriggerVolume Trigger,
        AoQuaternion? Heading = null);

    /// <summary>
    /// Per-playfield static collision (the client's <c>Surface_i</c> world) + soft zoning triggers.
    /// </summary>
    public sealed class PlayfieldWorldSimulation : IDisposable
    {
        readonly TriggerVolumeCatalog _triggers = new();

        /// <summary>Per-tick player snapshot for <see cref="TickSoftTriggers"/>; a transfer may remove the player mid-pass.</summary>
        readonly List<Player> _tickPlayers = new();

        /// <summary>Scratch for <see cref="TickNpcWalkIns"/>: the NPCs around one pad, and which of them are inside it.</summary>
        readonly List<NpcCharacter> _tickNpcs = new();
        readonly HashSet<int> _npcsInsidePad = new();
        readonly DestinationsCatalog _destinations;
        readonly PlayfieldGeometryData _geometry;
        readonly IGameData _gameData;
        readonly IZoneLogger _logger;
        readonly Dictionary<int, PlayerTriggerState> _playerTriggerState = new();
        readonly Dictionary<int, double> _zoneGraceUntil = new();
        readonly Dictionary<int, LosCacheEntry> _losCache = new();
        readonly HashSet<int> _exitProxyDoors = new();
        readonly DoorOcclusion _doors;
        readonly int _playfieldId;
        IItemTemplateCatalog? _itemTemplates;
        int _nextTriggerId = 1;
        bool _disposed;

        PlayfieldWorldSimulation(
            int playfieldId,
            PlayfieldSurface? surface,
            PlayfieldGeometryData geometry,
            DestinationsCatalog destinations,
            IGameData gameData,
            IZoneLogger logger)
        {
            _playfieldId = playfieldId;
            SurfaceData = surface;
            _geometry = geometry;
            _destinations = destinations;
            _gameData = gameData;
            _logger = logger;
            CollisionSphereData? player = gameData.PlayerCollisionSphere;
            _doors = new DoorOcclusion(player?.Radius ?? 0.25f, player?.CenterY ?? 0.25f);
            _doors.Changed += _losCache.Clear;
        }

        /// <summary>The terrain and static meshes as built for the vehicles; null with no geometry.</summary>
        public PlayfieldSurface? SurfaceData { get; }

        /// <summary>What every <see cref="CharVehicleSim"/> in this playfield collides against.</summary>
        public ISurface? Surface => SurfaceData?.Root;

        /// <summary>
        /// Puts geometry the playfield's files lack into its collision under <paramref name="key"/> (an org city house),
        /// replacing what the key held, for every body, floor snap and sight line here. On the playfield's tick.
        /// </summary>
        public bool SetSurfaceOverlay(long key, IReadOnlyList<AORebirth.World.Collision.CollisionTriangleMesh> meshes)
        {
            bool placed = SurfaceData?.SetOverlay(key, meshes) ?? false;
            _losCache.Clear();
            return placed;
        }

        /// <summary>Takes <paramref name="key"/>'s geometry back out of the collision. On the playfield's tick.</summary>
        public bool RemoveSurfaceOverlay(long key)
        {
            bool removed = SurfaceData?.RemoveOverlay(key) ?? false;
            if (removed)
                _losCache.Clear();
            return removed;
        }

        /// <summary>Collision cells holding static geometry, plus the terrain when there is one.</summary>
        public int HardStaticCount =>
            (SurfaceData?.PopulatedCellCount ?? 0) + (SurfaceData?.Terrain != null ? 1 : 0);

        public int WallTriggerCount => _triggers.WallTriggerCount;

        public int PortalTriggerCount => _triggers.PortalTriggerCount;

        public int ExitTriggerCount => _triggers.ExitTriggerCount;

        public int VicinityTriggerCount => _triggers.VicinityTriggerCount;

        /// <summary>Walk-in pads that go on casting on whoever stays inside (<see cref="ZoneTriggerVolume.WhileInside"/>).</summary>
        public int WhileInsideTriggerCount => _triggers.WhileInsidePads.Count;

        public int TeleportalTriggerCount => _triggers.TeleportalTriggerCount;

        public int WaterExitTriggerCount => _triggers.WaterExitTriggerCount;

        public static PlayfieldWorldSimulation Create(
            int playfieldId,
            PlayfieldGeometryData geometry,
            PlayfieldMetaData? meta,
            DestinationsCatalog destinations,
            IGameData gameData,
            IZoneLogger logger,
            IItemTemplateCatalog? itemTemplates = null)
        {
            ArgumentNullException.ThrowIfNull(geometry);
            ArgumentNullException.ThrowIfNull(destinations);
            ArgumentNullException.ThrowIfNull(gameData);
            ArgumentNullException.ThrowIfNull(logger);
            _ = meta;

            PlayfieldSurface? surface = PlayfieldSurfaceFactory.Build(geometry.Collision);
            var world = new PlayfieldWorldSimulation(
                playfieldId,
                surface,
                geometry,
                destinations,
                gameData,
                logger);
            try
            {
                world.Bake(itemTemplates);
                return world;
            }
            catch
            {
                // Nobody has the world yet, so nobody else can give its collision memory back.
                world.Dispose();
                throw;
            }
        }

        void Bake(IItemTemplateCatalog? itemTemplates)
        {
            _itemTemplates = itemTemplates;
            BakeWallTriggers(_geometry.Walls);
            BakePortalTriggers(_geometry.Dynels, _playfieldId);
            BakeVicinityTriggers(_geometry.Dynels, itemTemplates);
            BakeStaticEntryTriggers(_geometry.Dynels, itemTemplates);
            BakeMissionEntranceTriggers(_geometry.Dynels);
            BakeExitDoorTriggers(_geometry.Dynels, _playfieldId);
            // Configured exits (ExitProxyDoors.json, else a dungeon's doors that open onto no room) are the way out
            // whichever door the entrances land on; without them every return-recording landing door is an exit.
            IReadOnlyCollection<int>? configuredExits = _gameData.GetConfiguredExitProxyDoorInstances(_playfieldId);
            BakeExitProxyTriggers(configuredExits != null
                ? [.. configuredExits]
                : _gameData.GetExitProxyDoorInstances(_playfieldId));
            BakeTeleportalTriggers(_geometry.Collision?.Teleportals);
            BakeWaterExitTriggers(_gameData.RootPath, _playfieldId);
            BakeDoorBlockers(_geometry.Dynels, itemTemplates);

            int terrainChunks = SurfaceData?.Terrain != null ? _geometry.Collision!.Terrain!.Chunks.Count : 0;
            _logger.Info(
                $"World bake playfield={_playfieldId} terrainChunks={terrainChunks}"
                + $" surfaceCells={SurfaceData?.PopulatedCellCount ?? 0} surfaceTriangles={SurfaceData?.TriangleCount ?? 0}"
                + $" wallTriggers={WallTriggerCount} portalTriggers={PortalTriggerCount}"
                + $" vicinityTriggers={VicinityTriggerCount} exitTriggers={ExitTriggerCount}"
                + $" teleportals={TeleportalTriggerCount} waterExits={WaterExitTriggerCount}"
                + $" doors={_doors.Count}");
            if (SurfaceData != null && SurfaceData.OutsideTriangleCount > 0)
            {
                _logger.Warn(
                    $"World bake playfield={_playfieldId} dropped {SurfaceData.OutsideTriangleCount}"
                    + " surface triangles outside the collision cell grid.");
            }

            if ((SurfaceData?.PopulatedCellCount ?? 0) == 0)
            {
                _logger.Warn(
                    $"World bake playfield={_playfieldId} has no surface geometry;"
                    + " buildings, props and indoor floors will not collide."
                    + " Re-run RDBDataExtractor to produce Surfaces.dat.");
            }
        }

        public bool HasLineOfSight(AoVector3 from, AoVector3 to)
            => HasLineOfSight((float)from.x, (float)from.y, (float)from.z, (float)to.x, (float)to.y, (float)to.z);

        /// <summary>Same, from coordinates: the hot path (every NPC engage and aggro check) allocates nothing.</summary>
        public bool HasLineOfSight(float fromX, float fromY, float fromZ, float toX, float toY, float toZ)
        {
            // Doors are tested on the exact points, never from the cache: a quarter-metre cache cell can straddle a
            // door's panel, and a sight line cached from the near side then let an NPC see through the closed door
            // (bug #632). The door test is a few comparisons per door; the cache is for the mesh ray.
            if (_doors.Count > 0 && _doors.Blocks(new Vec3(fromX, fromY, fromZ), new Vec3(toX, toY, toZ)))
                return false;

            long nowMs = Environment.TickCount64;
            // Quantize to ~0.25u. Include all axes; the prior 8-bit to.xz key collided often.
            int key = HashCode.Combine(
                (int)(fromX * 4f),
                (int)(fromY * 4f),
                (int)(fromZ * 4f),
                (int)(toX * 4f),
                (int)(toY * 4f),
                (int)(toZ * 4f));

            if (_losCache.TryGetValue(key, out LosCacheEntry entry) && nowMs < entry.ExpireMs)
                return entry.Clear;

            bool clear = IsSegmentClear(new Vec3(fromX, fromY, fromZ), new Vec3(toX, toY, toZ));
            _losCache[key] = new LosCacheEntry
            {
                Clear = clear,
                ExpireMs = nowMs + 100
            };

            if (_losCache.Count > 4096)
                _losCache.Clear();

            return clear;
        }

        /// <summary>
        /// Places feet on the walkable surface under this position. The nearest upward-facing
        /// surface (floor, platform, building or terrain) from <see cref="MovementConfig.GroundProbeLift"/>
        /// above the feet down to <see cref="MovementConfig.GroundSnapTolerance"/> below wins.
        /// Feet buried under the terrain are lifted onto it: surfaces are one-sided, so a
        /// downward ray that starts under the ground never hits it.
        /// </summary>
        public bool TrySnapToFloor(AoVector3 feet, out AoVector3 floor)
        {
            floor = feet;
            float feetY = (float)feet.y;
            bool hasTerrain = false;
            float terrainY = 0f;
            TerrainHeightfield? terrain = _geometry.Collision?.Terrain;
            if (terrain != null
                && terrain.TryGetHeight((float)feet.x, (float)feet.z, out terrainY))
                hasTerrain = true;

            float originY = feetY + MovementConfig.GroundProbeLift;
            var origin = new Vec3((float)feet.x, originY, (float)feet.z);
            var end = new Vec3((float)feet.x, feetY - MovementConfig.GroundSnapTolerance, (float)feet.z);
            if (Surface != null && Surface.GetLineIntersection(origin, end, out Vec3 hit, out _, false, null))
            {
                floor = new AoVector3(feet.x, hit.Y, feet.z);
                return true;
            }

            if (hasTerrain && feetY <= terrainY + MovementConfig.GroundSnapTolerance)
            {
                floor = new AoVector3(feet.x, terrainY, feet.z);
                return true;
            }

            return false;
        }

        /// <summary>Casts straight down and reports the surface height under <paramref name="origin"/>.</summary>
        public bool TryRaycastDown(AoVector3 origin, float maxDistance, out AoVector3 hitPosition)
        {
            hitPosition = origin;
            if (maxDistance <= 0f)
                return false;

            if (Surface == null)
                return false;

            Vec3 start = ToVec3(origin);
            var end = new Vec3(start.X, start.Y - maxDistance, start.Z);
            if (!Surface.GetLineIntersection(start, end, out Vec3 hit, out _, false, null))
                return false;

            hitPosition = new AoVector3(origin.x, hit.Y, origin.z);
            return true;
        }

        /// <summary>
        /// The first terrain or static-mesh surface on the segment <paramref name="from"/> to <paramref name="to"/>, with its
        /// unit normal.
        /// </summary>
        public bool TryLineCast(AoVector3 from, AoVector3 to, out AoVector3 hitPosition, out AoVector3 normal)
        {
            hitPosition = to;
            normal = new AoVector3(0, 1, 0);
            if (Surface == null)
                return false;
            if (!Surface.GetLineIntersection(ToVec3(from), ToVec3(to), out Vec3 hit, out Vec3 n, false, null))
                return false;

            float nl = MathF.Sqrt((n.X * n.X) + (n.Y * n.Y) + (n.Z * n.Z));
            if (nl > 1e-6f)
                normal = new AoVector3(n.X / nl, n.Y / nl, n.Z / nl);
            hitPosition = new AoVector3(hit.X, hit.Y, hit.Z);
            return true;
        }

        /// <summary>
        /// A small sphere swept from <paramref name="from"/> to <paramref name="to"/> against the terrain and static meshes.
        /// N3Lite has line queries only, so it is the nearest hit of five parallel rays (the centre line and four offset
        /// by <paramref name="radius"/> around it). On a hit, <paramref name="rest"/> is where the sphere comes to rest:
        /// the contact point pushed out along the surface normal by the radius.
        /// </summary>
        public bool TrySphereCast(AoVector3 from, AoVector3 to, float radius, out AoVector3 rest, out AoVector3 normal)
        {
            rest = to;
            normal = new AoVector3(0, 1, 0);
            if (Surface == null)
                return false;

            Vec3 start = ToVec3(from);
            Vec3 end = ToVec3(to);
            float dx = end.X - start.X, dy = end.Y - start.Y, dz = end.Z - start.Z;
            float length = MathF.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            if (length < 1e-4f)
                return false;
            dx /= length;
            dy /= length;
            dz /= length;

            // Two unit vectors perpendicular to the ray: u = dir x reference, v = dir x u.
            (float rx, float ry, float rz) = MathF.Abs(dy) < 0.9f ? (0f, 1f, 0f) : (1f, 0f, 0f);
            float ux = (dy * rz) - (dz * ry), uy = (dz * rx) - (dx * rz), uz = (dx * ry) - (dy * rx);
            float ul = MathF.Sqrt((ux * ux) + (uy * uy) + (uz * uz));
            ux /= ul;
            uy /= ul;
            uz /= ul;
            float vx = (dy * uz) - (dz * uy), vy = (dz * ux) - (dx * uz), vz = (dx * uy) - (dy * ux);

            Span<(float X, float Y, float Z)> offsets =
            [
                (0f, 0f, 0f),
                (ux * radius, uy * radius, uz * radius),
                (-ux * radius, -uy * radius, -uz * radius),
                (vx * radius, vy * radius, vz * radius),
                (-vx * radius, -vy * radius, -vz * radius)
            ];

            bool found = false;
            float best = float.MaxValue;
            Vec3 bestHit = default;
            Vec3 bestNormal = default;
            foreach ((float ox, float oy, float oz) in offsets)
            {
                var a = new Vec3(start.X + ox, start.Y + oy, start.Z + oz);
                var b = new Vec3(end.X + ox, end.Y + oy, end.Z + oz);
                if (!Surface.GetLineIntersection(a, b, out Vec3 hit, out Vec3 n, false, null))
                    continue;

                float along = ((hit.X - a.X) * dx) + ((hit.Y - a.Y) * dy) + ((hit.Z - a.Z) * dz);
                if (along >= best)
                    continue;

                best = along;
                // Back onto the centre line, so an offset ray's contact stands for the sphere's.
                bestHit = new Vec3(hit.X - ox, hit.Y - oy, hit.Z - oz);
                bestNormal = n;
                found = true;
            }

            if (!found)
                return false;

            float nl = MathF.Sqrt((bestNormal.X * bestNormal.X) + (bestNormal.Y * bestNormal.Y) + (bestNormal.Z * bestNormal.Z));
            float nx = nl > 1e-6f ? bestNormal.X / nl : 0f;
            float ny = nl > 1e-6f ? bestNormal.Y / nl : 1f;
            float nz = nl > 1e-6f ? bestNormal.Z / nl : 0f;
            normal = new AoVector3(nx, ny, nz);
            rest = new AoVector3(bestHit.X + (nx * radius), bestHit.Y + (ny * radius), bestHit.Z + (nz * radius));
            return true;
        }

        /// <summary>
        /// Surfaces are one-sided, so the segment is tested both ways: a wall blocks sight
        /// from whichever side it is seen.
        /// </summary>
        bool IsSegmentClear(Vec3 from, Vec3 to)
        {
            if ((to - from).LengthSquared < 1e-8f)
                return true;
            if (Surface == null)
                return true;

            return !Surface.GetLineIntersection(from, to, out _, out _, false, null)
                && !Surface.GetLineIntersection(to, from, out _, out _, false, null);
        }

        static Vec3 ToVec3(AoVector3 v) => new((float)v.x, (float)v.y, (float)v.z);

        public void TickSoftTriggers(PlayfieldType playfield, double deltaTime)
        {
            ArgumentNullException.ThrowIfNull(playfield);
            Metrics.TickStallWatch.Stage("world.doors");
            _doors.Tick(playfield, deltaTime);
            double now = Environment.TickCount64 / 1000.0;

            Metrics.TickStallWatch.Stage("world.triggers");
            playfield.GetRequiredService<DynelRegistry>().CopyPlayers(_tickPlayers);
            foreach (Player player in _tickPlayers)
            {
                if (player?.Session == null)
                    continue;

                int id = player.Identity.Instance;
                if (_zoneGraceUntil.TryGetValue(id, out double until) && now < until)
                    continue;

                float x = (float)player.Position.x;
                float y = (float)player.Position.y;
                float z = (float)player.Position.z;

                if (!_playerTriggerState.TryGetValue(id, out PlayerTriggerState? state))
                {
                    // First sighting: arriving through a door lands on top of that door, so adopt
                    // whatever the character already overlaps instead of firing it back at them.
                    state = new PlayerTriggerState();
                    _playerTriggerState[id] = state;
                    _triggers.CollectOverlapping(x, y, z, state.Overlapping);
                }

                float fromX = state.HasPrevious ? state.PreviousX : x;
                float fromZ = state.HasPrevious ? state.PreviousZ : z;
                state.PreviousX = x;
                state.PreviousZ = z;
                state.HasPrevious = true;

                // Zone lines first: crossing the line from beside it is a real crossing. Doors and pads are let go only
                // after this step is sampled, so the step that walks out of one (whose swept path starts inside it) is
                // not taken for walking into it: arriving on a door, you have to leave it and come back to use it.
                _triggers.ClearOverlapOutside(x, y, z, state.Overlapping, zoneLinesOnly: true);

                // One character's failed crossing is that character's problem, not the playfield's tick.
                try
                {
                    if (TryResolveZoneCrossing(
                            fromX,
                            fromZ,
                            player.Position,
                            state.Overlapping,
                            ReadProxyReturn(player),
                            out ZoneCrossing crossing))
                    {
                        // A crossing can transfer the player synchronously (destination already loaded): the watchdog
                        // names it rather than the whole soft-trigger pass.
                        Metrics.TickStallWatch.Stage("world.crossing", id);
                        // A random run or a knockback must not send the player out of the playfield; they step out and back in to
                        // use it.
                        // A mine or trap they run into still goes off.
                        if (state.IsResting(crossing.Trigger.Id, now))
                            _logger.Debug($"Lift ridden again too soon character={id}");
                        else if ((player.IsFeared || player.Motor.IsKnockedBack) && TakesAway(crossing))
                            _logger.Info($"Zone crossing held back while feared or knocked back character={id}");
                        else if (crossing.Trigger.Kind == ZoneTriggerKind.TargetVicinity && crossing.DestPlayfieldId == 0)
                        {
                            if (crossing.Trigger.WhileInside != null)
                                state.NextWhileInside = now + WhileInsideSeconds;
                            FireTargetVicinity(playfield, player, crossing.Trigger);
                            // It was a lift (LandCharacter): that one rests, every other pad works at once.
                            if (_playerTriggerState.TryGetValue(id, out PlayerTriggerState? landed) && !ReferenceEquals(landed, state))
                                landed.Rest(crossing.Trigger.Id, now);
                        }
                        else if (crossing.Trigger.Kind == ZoneTriggerKind.MissionEntrance)
                            EnterMissionEntrance(playfield, player, crossing.Trigger);
                        else if (crossing.Trigger.Kind == ZoneTriggerKind.ExitDoor && crossing.DestPlayfieldId == 0)
                            TellExitDestinationUnknown(player, crossing.Trigger);
                        else if (crossing.Trigger.Kind == ZoneTriggerKind.WaterExit
                                 && crossing.DestPlayfieldId == WaterExit.ToSavePoint)
                            SendToSavePoint(playfield, player, crossing, now);
                        else if (MayWalkThrough(player, crossing.Trigger))
                            TryTransfer(playfield, player, crossing, now);
                    }
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                        "Zone trigger crossing failed for character {0} on playfield {1}; skipped this tick", id, _playfieldId));
                }

                _triggers.ClearOverlapOutside(x, y, z, state.Overlapping);
                if (_triggers.WhileInsidePads.Count > 0)
                    CastWhileInside(playfield, player, state, now);
            }

            if (_triggers.NpcPads.Count > 0)
            {
                Metrics.TickStallWatch.Stage("world.npcwalkins");
                TickNpcWalkIns(playfield);
            }
        }

        /// <summary>
        /// Runs the few pads that NPCs set off (<see cref="ZoneTriggerVolume.FiresOnNpcs"/>) against the NPCs around
        /// them: an alien walking into a Unicorn Laser Fence dies there. Each pad looks only at its own cell ring, so the
        /// cost is per fence, not per NPC on the playfield. An NPC fires a pad once per visit: it stays in
        /// <see cref="ZoneTriggerVolume.NpcOverlapping"/> until it leaves, so a lingering non-alien is not re-tested every
        /// tick. No sweep: NPCs move a fraction of a pad per tick, and a dead one stops where it is.
        /// </summary>
        void TickNpcWalkIns(PlayfieldType playfield)
        {
            PlayfieldLocality locality = playfield.GetRequiredService<PlayfieldLocality>();
            IReadOnlyList<ZoneTriggerVolume> pads = _triggers.NpcPads;
            // A firing can remove its pad (a self-destructing owner); walk a count taken first and re-check membership.
            for (int p = pads.Count - 1; p >= 0; p--)
            {
                if (p >= pads.Count)
                    continue;
                ZoneTriggerVolume pad = pads[p];
                locality.CollectNear(new AoVector3(pad.CenterX, pad.CenterY, pad.CenterZ), pad.Radius, _tickNpcs);
                if (_tickNpcs.Count == 0)
                {
                    pad.NpcOverlapping?.Clear();
                    continue;
                }

                _npcsInsidePad.Clear();
                HashSet<int> inside = pad.NpcOverlapping ??= new HashSet<int>();
                for (int i = 0; i < _tickNpcs.Count; i++)
                {
                    NpcCharacter npc = _tickNpcs[i];
                    if (npc.IsDead || !ReferenceEquals(npc.Playfield, playfield))
                        continue;
                    AoVector3 at = npc.Position;
                    if (!TriggerVolumeCatalog.IsInside(pad, (float)at.x, (float)at.y, (float)at.z))
                        continue;

                    int id = npc.Identity.Instance;
                    _npcsInsidePad.Add(id);
                    if (!inside.Add(id))
                        continue;

                    // One NPC's failed walk-in is that NPC's problem, not the playfield's tick.
                    try
                    {
                        FireTargetVicinity(playfield, npc, pad);
                        // The world killed it: no loot, cash or credits on the corpse, so nobody farms the fence.
                        if (npc.IsDead)
                            npc.ForfeitSpoils();
                    }
                    catch (Exception exception)
                    {
                        _logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                            "NPC walk-in failed for {0} on pad {1:X8} playfield {2}; skipped this tick", id, pad.DynelInstance, _playfieldId));
                    }
                }

                // Whoever left (or died and went) is forgotten, so a return fires again.
                inside.IntersectWith(_npcsInsidePad);
            }

            _tickNpcs.Clear();
            _npcsInsidePad.Clear();
        }

        /// <summary>
        /// Tests a movement against the zone triggers and resolves where it would land, without
        /// performing the transfer. <paramref name="overlappingIds"/> carries the caller's
        /// already-triggered set so lingering on a zone line does not re-fire, and
        /// <paramref name="returnTo"/> is the door they arrived through, which is the only thing an
        /// exit proxy has to go on.
        /// </summary>
        public bool TryResolveZoneCrossing(
            float fromX,
            float fromZ,
            AoVector3 position,
            HashSet<int> overlappingIds,
            ProxyReturn returnTo,
            out ZoneCrossing crossing)
        {
            ArgumentNullException.ThrowIfNull(overlappingIds);
            crossing = default;
            int destPlayfieldId;
            AoVector3 landing;

            float x = (float)position.x;
            float y = (float)position.y;
            float z = (float)position.z;
            if (!_triggers.TrySample(fromX, fromZ, x, y, z, overlappingIds, out ZoneTriggerHit hit))
                return false;

            if (LogUtil.HasDetail(DebugInfoDetail.Network))
            {
                _logger.Debug(string.Format(
                    CultureInfo.InvariantCulture,
                    "Zone trigger sampled kind={0} door={1:X8} from=({2:R},{3:R}) to=({4:R},{5:R},{6:R}) returnPf={7} returnDoor={8:X8}",
                    hit.Volume.Kind,
                    hit.Volume.DynelInstance,
                    fromX,
                    fromZ,
                    x,
                    y,
                    z,
                    returnTo.PlayfieldId,
                    returnTo.DoorInstance));
            }

            landing = position;
            if (hit.Volume.Kind == ZoneTriggerKind.WallBorder)
            {
                if (WallZoneLandingResolver.TryResolve(
                        _destinations,
                        hit.Volume,
                        hit.Factor,
                        position,
                        out destPlayfieldId,
                        out landing))
                {
                    crossing = new ZoneCrossing(destPlayfieldId, landing, hit.Volume);
                    return true;
                }

                _logger.Warn(
                    "Wall trigger has no landing destPf="
                    + hit.Volume.DestPlayfieldId
                    + " destIdx="
                    + hit.Volume.DestIndex
                    + "; Destinations.dat for that playfield is missing or short.");
                return false;
            }

            // A teleports route with coordinates replaces the pad's own spells (4833's Grid exit beams run a function
            // the server does not implement).
            if (hit.Volume.Kind == ZoneTriggerKind.TargetVicinity && hit.Volume.Landing is AoVector3 routed)
            {
                crossing = new ZoneCrossing(hit.Volume.DestPlayfieldId, routed, hit.Volume);
                return true;
            }

            if (hit.Volume.Kind is ZoneTriggerKind.TargetVicinity or ZoneTriggerKind.MissionEntrance)
            {
                crossing = new ZoneCrossing(0, position, hit.Volume);
                return true;
            }

            if (hit.Volume.Kind == ZoneTriggerKind.Teleportal)
            {
                destPlayfieldId = hit.Volume.DestPlayfieldId;
                if (PortalDoorLandingResolver.TryResolveMidpointLanding(
                        _destinations,
                        destPlayfieldId,
                        hit.Volume.DestIndex,
                        out landing,
                        out var teleportalHeading))
                {
                    crossing = new ZoneCrossing(destPlayfieldId, landing, hit.Volume, teleportalHeading);
                    return true;
                }

                _logger.Warn(
                    "Teleportal has no landing destPf="
                    + destPlayfieldId
                    + " destIdx="
                    + hit.Volume.DestIndex
                    + "; Destinations.dat for that playfield is missing or short.");
                return false;
            }

            // Under the zoning water: the configured landing (WaterExits.json), facing as before.
            if (hit.Volume.Kind == ZoneTriggerKind.WaterExit && hit.Volume.Landing is AoVector3 shore)
            {
                crossing = new ZoneCrossing(hit.Volume.DestPlayfieldId, shore, hit.Volume);
                return true;
            }

            if (hit.Volume.Kind == ZoneTriggerKind.DungeonExit && hit.Volume.Landing is AoVector3 outside)
            {
                crossing = new ZoneCrossing(hit.Volume.DestPlayfieldId, outside, hit.Volume, hit.Volume.LandingHeading);
                return true;
            }

            if (hit.Volume.Kind == ZoneTriggerKind.PortalDynel)
            {
                destPlayfieldId = hit.Volume.DestPlayfieldId;
                if (TryResolvePortalLanding(hit.Volume, out landing, out var heading))
                {
                    crossing = new ZoneCrossing(destPlayfieldId, landing, hit.Volume, heading);
                    return true;
                }

                _logger.Warn(
                    "Portal door "
                    + hit.Volume.DynelInstance.ToString("X8", CultureInfo.InvariantCulture)
                    + " has no landing in playfield "
                    + destPlayfieldId
                    + (hit.Volume.LandingKind == PortalLandingKind.DoorDynel
                        ? "; no door dynel "
                          + hit.Volume.DestDoorInstance.ToString("X8", CultureInfo.InvariantCulture)
                          + " (Dynels.dat missing or stale)."
                        : "; no destination line "
                          + hit.Volume.DestIndex
                          + " (Destinations.dat missing or short)."));
                return false;
            }

            // A city house's inside: its exits return to the house's door (CityInsides), which is in no Dynels.dat.
            if (hit.Volume.Kind is ZoneTriggerKind.ExitDoor or ZoneTriggerKind.ExitProxy
                && returnTo.IsSet
                && ZoneEngine_New.Core.Cities.CityInsides.TryGetDoorReturn(returnTo.PlayfieldId, returnTo.DoorInstance,
                    out AoVector3 houseLanding, out AoQuaternion houseHeading))
            {
                crossing = new ZoneCrossing(returnTo.PlayfieldId, houseLanding, hit.Volume, houseHeading);
                return true;
            }

            // The player market: its exit returns to the statel the character came in by (a routed door or mission
            // entrance, or the Market Terminal they travelled from), which an ordinary door lookup cannot tell apart.
            if (hit.Volume.Kind is ZoneTriggerKind.ExitDoor or ZoneTriggerKind.ExitProxy
                && returnTo.IsSet
                && PlayerShops.PlayerMarkets.IsMarket(_gameData, _playfieldId)
                && PlayerShops.PlayerMarkets.TryResolveReturn(_gameData, returnTo.PlayfieldId, returnTo.DoorInstance,
                    out AoVector3 marketLanding, out AoQuaternion marketHeading))
            {
                crossing = new ZoneCrossing(returnTo.PlayfieldId, marketLanding, hit.Volume, marketHeading);
                return true;
            }

            if (hit.Volume.Kind == ZoneTriggerKind.ExitDoor)
            {
                // Back out through the entrance the character recorded, as an exit proxy would; with none, the
                // destination is unknown and the caller says so (DestPlayfieldId 0).
                if (returnTo.IsSet
                    && MatchesRecordedEntrance(returnTo, hit.Volume.DynelInstance)
                    && PortalDoorLandingResolver.TryResolveDoorLanding(
                        _gameData.GetPlayfieldGeometry(returnTo.PlayfieldId),
                        returnTo.DoorInstance,
                        PortalDoorLandingResolver.ExitDoorClearance,
                        out landing, out var returnHeading))
                {
                    crossing = new ZoneCrossing(returnTo.PlayfieldId, landing, hit.Volume, returnHeading);
                    return true;
                }

                crossing = new ZoneCrossing(0, position, hit.Volume);
                return true;
            }

            if (hit.Volume.Kind == ZoneTriggerKind.ExitProxy)
            {
                // No return recorded means the character never walked in through a proxy, so there
                // is nowhere to send them; legacy declines the same way rather than guessing.
                if (!returnTo.IsSet || !MatchesRecordedEntrance(returnTo, hit.Volume.DynelInstance))
                    return false;

                if (PortalDoorLandingResolver.TryResolveDoorLanding(
                        _gameData.GetPlayfieldGeometry(returnTo.PlayfieldId),
                        returnTo.DoorInstance,
                        PortalDoorLandingResolver.ExitDoorClearance,
                        out landing, out var heading))
                {
                    crossing = new ZoneCrossing(returnTo.PlayfieldId, landing, hit.Volume, heading);
                    return true;
                }

                _logger.Warn(
                    "Exit proxy door "
                    + hit.Volume.DynelInstance.ToString("X8", CultureInfo.InvariantCulture)
                    + " cannot return the character: playfield "
                    + returnTo.PlayfieldId
                    + " has no door dynel "
                    + returnTo.DoorInstance.ToString("X8", CultureInfo.InvariantCulture)
                    + ".");
                return false;
            }

            return false;
        }

        /// <summary>
        /// True when the character's recorded entrance is a real door in the recorded playfield, so any exit here may send
        /// them back out through it. The record itself is the proof: only a return-recording proxy writes it, at the
        /// moment it moves the character into a playfield (or a GM jump into an interior, which records the door nearest
        /// its departure), and every other way of changing playfield clears it (/stuck, teleport items,
        /// cross-playfield death respawn).
        /// Re-deriving the entrance from the door's walk-in portal data failed for doors that teleport from their
        /// OnTargetInVicinity event (655 door C000028F into 1702, 566 door C0070236 into 1137): those carry no walk-in
        /// portal, so the character was told the exit's destination is unknown although the return was recorded.
        /// </summary>
        bool MatchesRecordedEntrance(ProxyReturn returnTo, int interiorDoor)
        {
            _ = interiorDoor;
            var doors = _gameData.GetPlayfieldGeometry(returnTo.PlayfieldId).Dynels?.Dynels;
            if (doors == null) return false;
            foreach (PlayfieldDynel door in doors)
            {
                if (door.IdentityType == (int)IdentityType.Door && door.IdentityInstance == returnTo.DoorInstance)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Turns the door a character just arrived through into a way back out. Legacy discovers
        /// these by scanning every playfield's proxies up front; geometry here loads lazily, so the
        /// door is also registered when someone walks in through it (idempotent with bake).
        /// </summary>
        public void RegisterExitProxyDoor(int doorInstance)
        {
            if (doorInstance == 0
                || _triggers.HasStaticEvent(new Identity { Type = IdentityType.Door, Instance = doorInstance }, EventType.OnTargetInVicinity)
                || _triggers.HasDynel(ZoneTriggerKind.ExitDoor, doorInstance)
                || _triggers.HasDynel(ZoneTriggerKind.PortalDynel, doorInstance)
                || !ExitProxyDoorCatalog.ShouldRegister(doorInstance, _gameData.GetConfiguredExitProxyDoorInstances(_playfieldId))
                || !_exitProxyDoors.Add(doorInstance))
                return;

            List<PlayfieldDynel>? dynels = _geometry.Dynels?.Dynels;
            if (dynels == null)
                return;

            for (int i = 0; i < dynels.Count; i++)
            {
                PlayfieldDynel d = dynels[i];
                if (d.IdentityInstance != doorInstance || d.IdentityType != (int)IdentityType.Door)
                    continue;

                // A door that already zones somewhere of its own accord keeps that behaviour.
                if (PortalDoorLandingResolver.TryReadPortal(d, out _))
                    return;

                float x = d.Position.X;
                float y = d.Position.Y;
                float z = d.Position.Z;
                const float r = TriggerVolumeCatalog.PortalRadius;
                const float h = TriggerVolumeCatalog.PortalHalfHeight;
                var volume = new ZoneTriggerVolume
                {
                    Kind = ZoneTriggerKind.ExitProxy,
                    Id = _nextTriggerId++,
                    MinX = x - r,
                    MaxX = x + r,
                    MinZ = z - r,
                    MaxZ = z + r,
                    MinY = y - h,
                    MaxY = y + h,
                    CenterX = x,
                    CenterY = y,
                    CenterZ = z,
                    Radius = r,
                    DynelInstance = doorInstance
                };

                // A teleports route on the exit sends everyone to that door instead of back through their entrance
                // (an entrance that records no return, such as 800's into 125, leaves nothing to go back to).
                ApplyClientSphere(volume, d, x, y, z, DoorRotation(d));
                bool routed = TryApplyDoorRoute(volume, d.IdentityInstance);
                _triggers.Add(volume);
                _logger.Info(
                    (routed ? "Routed exit registered playfield=" : "Exit proxy registered playfield=")
                    + _playfieldId
                    + " door="
                    + doorInstance.ToString("X8", CultureInfo.InvariantCulture)
                    + (routed
                        ? " to=" + volume.DestPlayfieldId.ToString(CultureInfo.InvariantCulture) + "/"
                          + volume.DestDoorInstance.ToString("X8", CultureInfo.InvariantCulture)
                        : string.Empty));
                return;
            }
        }

        /// <summary>
        /// Rebuilds the triggers of <paramref name="statels"/> after their teleport routes changed (the door editor, a
        /// TeleportRoutes reload): every trigger baked from a placed dynel with one of their instance numbers (walk-in
        /// portal, exit door, mission entrance, vicinity and entry pads) is taken out and baked again from the playfield's
        /// dynels, which <see cref="GameDataStore.ReapplyTeleportRoutes"/> has already rewritten. Dynels that share an
        /// instance number with a changed statel are rebuilt with it (an instance is unique only per identity type).
        /// Triggers registered at run time (exit proxies, dungeon exits, hash-spawned pads, city house doors) are left
        /// alone. A character already standing in a rebuilt trigger adopts it, as on arrival, so the edit fires nobody
        /// where they stand. Returns the triggers baked. On the playfield's tick.
        /// </summary>
        public int RebakeRoutedStatels(PlayfieldType? playfield, IReadOnlyCollection<(int Type, uint Instance)> statels)
        {
            ArgumentNullException.ThrowIfNull(statels);
            List<PlayfieldDynel>? all = _geometry.Dynels?.Dynels;
            if (statels.Count == 0 || all == null)
                return 0;

            var instances = new HashSet<int>();
            foreach ((int _, uint instance) in statels)
                instances.Add(unchecked((int)instance));

            var affected = new PlayfieldDynels { Dynels = new List<PlayfieldDynel>() };
            foreach (PlayfieldDynel d in all)
            {
                if (instances.Contains(d.IdentityInstance))
                    affected.Dynels.Add(d);
            }

            foreach (int instance in instances)
            {
                foreach (ZoneTriggerKind kind in new[] { ZoneTriggerKind.PortalDynel, ZoneTriggerKind.ExitDoor, ZoneTriggerKind.MissionEntrance })
                {
                    while (_triggers.RemoveDynel(kind, instance))
                    {
                    }
                }
            }

            foreach (PlayfieldDynel d in affected.Dynels)
                _triggers.RemoveStaticEvents(new Identity { Type = (IdentityType)d.IdentityType, Instance = d.IdentityInstance });

            int before = _triggers.Count;
            BakePortalTriggers(affected, _playfieldId);
            BakeVicinityTriggers(affected, _itemTemplates);
            BakeStaticEntryTriggers(affected, _itemTemplates);
            BakeMissionEntranceTriggers(affected);
            BakeExitDoorTriggers(affected, _playfieldId);
            int baked = _triggers.Count - before;

            if (playfield != null)
            {
                playfield.GetRequiredService<DynelRegistry>().CopyPlayers(_tickPlayers);
                foreach (Player player in _tickPlayers)
                {
                    if (player != null && _playerTriggerState.TryGetValue(player.Identity.Instance, out PlayerTriggerState? state))
                        _triggers.CollectOverlapping((float)player.Position.x, (float)player.Position.y, (float)player.Position.z,
                            state.Overlapping);
                }

                _tickPlayers.Clear();
            }

            _logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Teleport routes reapplied playfield={0} statels={1} dynels={2} triggers={3}",
                _playfieldId, statels.Count, affected.Dynels.Count, baked));
            return baked;
        }

        void BakeExitProxyTriggers(IReadOnlyList<int> doorInstances)
        {
            ArgumentNullException.ThrowIfNull(doorInstances);
            for (int i = 0; i < doorInstances.Count; i++)
                RegisterExitProxyDoor(doorInstances[i]);
        }

        bool TryResolvePortalLanding(ZoneTriggerVolume portal, out AoVector3 landing, out AoQuaternion? heading)
        {
            heading = null;
            if (portal.LandingKind == PortalLandingKind.Coordinates)
            {
                landing = portal.Landing!;
                return portal.Landing != null;
            }

            if (portal.LandingKind == PortalLandingKind.DestinationLine)
            {
                return PortalDoorLandingResolver.TryResolveLineLanding(
                    _destinations,
                    portal.DestPlayfieldId,
                    portal.DestIndex,
                    out landing, out heading);
            }

            if (portal.LandingKind == PortalLandingKind.DestinationMidpoint)
            {
                return PortalDoorLandingResolver.TryResolveMidpointLanding(
                    _destinations,
                    portal.DestPlayfieldId,
                    portal.DestIndex,
                    out landing, out heading);
            }

            // Into a dungeon, an arrival aimed at an inner door lands on the dungeon's entrance instead, as the
            // client's GetEntranceDoor falls back to its first entrance door.
            return PortalDoorLandingResolver.TryResolveDoorLanding(
                _gameData.GetPlayfieldGeometry(portal.DestPlayfieldId),
                DungeonExitDoors.LandingDoor(portal.DestDoorInstance, _gameData.GetDungeonExitDoors(portal.DestPlayfieldId)),
                portal.DoorClearance,
                out landing, out heading);
        }

        /// <summary>
        /// Water whose exit is the character's save point (WaterExits.json -1): where a death would bring it back (its
        /// save point, else the new-character start, else Respawn.json). A save point on this playfield moves it in place.
        /// </summary>
        void SendToSavePoint(PlayfieldType source, Player player, ZoneCrossing crossing, double now)
        {
            int playfieldId;
            AoVector3 landing;
            try
            {
                (playfieldId, landing) = player.ResolveSavePointDestination(source);
            }
            catch (InvalidOperationException exception)
            {
                // No save point, start location or Respawn.json: nowhere to send them.
                _logger.Warn($"Water exit to save point failed character={player.Identity.Instance}: {exception.Message}");
                return;
            }

            if (playfieldId != source.Identity.Instance)
            {
                TryTransfer(source, player, crossing with { DestPlayfieldId = playfieldId, Landing = landing }, now);
                return;
            }

            int id = player.Identity.Instance;
            _zoneGraceUntil[id] = now + ZoneGrace.OnZone(id, now, playfieldId, playfieldId);
            _playerTriggerState.Remove(id);
            _logger.Info($"Water exit to save point character={id} within playfield={playfieldId}");
            player.TeleportWithinPlayfield(landing);
        }

        void TryTransfer(PlayfieldType source, Player player, ZoneCrossing crossing, double now)
        {
            int destPlayfieldId = crossing.DestPlayfieldId;
            if (destPlayfieldId <= 0 || destPlayfieldId == source.Identity.Instance)
                return;

            IZoneSession? session = player.Session;
            // A move already on its way (the door used and walked into in the same tick) carries the character.
            if (session == null || session.IsTransferring)
                return;

            // A playfield with copies (PlayfieldRules.json: the Sector 7 ship behind its door) opens the team's copy, as
            // using the door does; a player it refuses stays. Otherwise walking into a door that records a way back opens
            // that door's own instance of the interior. The landing stays resolved on the interior's geometry, which the
            // copy or instance shares.
            if (!Inventory.ItemUseFunctions.TryResolveTeamCopy(player, source, destPlayfieldId, out int teamCopy,
                    out bool toTeamPlayfield)
                || teamCopy == source.Identity.Instance)
                return;
            // The player market opens the character's copy of it: their own shop's, else one with a booth to rent.
            PlayerShops.PlayerShopService? shops = source.GetService<PlayerShops.PlayerShopService>();
            bool toMarket = !toTeamPlayfield && shops != null && PlayerShops.PlayerMarkets.IsMarket(_gameData, destPlayfieldId);
            if (toTeamPlayfield)
                destPlayfieldId = teamCopy;
            else if (toMarket)
            {
                if (!shops!.TryChooseMarketCopy(player, out int marketCopy) || marketCopy == source.Identity.Instance)
                    return;
                destPlayfieldId = marketCopy;
            }
            else if (crossing.Trigger.RecordsReturn && crossing.Trigger.LandingKind == PortalLandingKind.DoorDynel
                     && crossing.Trigger.DynelIdentity.Type != IdentityType.ACGEntrance)
                destPlayfieldId = ZoneEngine_New.Core.Playfield.ProxyPlayfieldIds.ResolveTarget(
                    _gameData, source.ResourceId, crossing.Trigger.DynelInstance, destPlayfieldId);

            int id = player.Identity.Instance;
            _zoneGraceUntil[id] = now + ZoneGrace.OnZone(id, now, source.Identity.Instance, destPlayfieldId);

            // The character is leaving this world; a stale previous position would fake a crossing
            // if they come back, and the destination reseeds its own overlap set on first sighting.
            _playerTriggerState.Remove(id);

            // An unloaded destination builds in the background; the crossing completes on this player's tick
            // once it is ready, and only if they are still here with a session.
            source.GetRequiredService<PlayfieldManager>().WithPlayfield(destPlayfieldId, player, destination =>
            {
                if (player.IsDead || !ReferenceEquals(player.Playfield, source)
                    || player.Session is not IZoneSession { IsTransferring: false } current)
                    return;

                // Refused before the way back and the route save point are written, so they keep pointing here.
                if (destination.RefuseArrivalWithoutCollision(player))
                    return;

                WriteProxyReturn(player, source.Identity.Instance, crossing.Trigger);
                StoreRouteSavePoint(player, destPlayfieldId, crossing);
                if (crossing.Trigger.RecordsReturn
                    && destination is ACGPlayfield acg
                    && acg.World != null)
                {
                    acg.World.RegisterExitProxyDoor(crossing.Trigger.DestDoorInstance);
                }

                _logger.Info(
                    $"Zone trigger transfer character={id} from={source.Identity.Instance} to={destPlayfieldId}");

                // A Teleport's coordinates are whole units, so its landing settles onto the floor as the item use does.
                AoVector3 landing = crossing.Trigger.LandingKind == PortalLandingKind.Coordinates
                                    && crossing.Trigger.Kind == ZoneTriggerKind.PortalDynel
                    ? destination.SnapFeetToFloor(crossing.Landing)
                    : crossing.Landing;

                // Door and explicit LineTeleport arrivals face along their landing clearance; borders keep
                // the character's current heading rather than imposing a global compass direction.
                if (crossing.Heading is { } heading)
                    current.TransferToPlayfield(destination, landing, heading);
                else
                    current.TransferToPlayfield(destination, landing);
            }, new ZoneEngine_New.Core.World.RemoteArrival(crossing.Landing, crossing.Heading,
                AORebirth.World.Contracts.V1.ArrivalKind.ArrivalZone,
                crossing.Trigger.RecordsReturn ? crossing.Trigger.DestDoorInstance : 0,
                Prepare: () =>
                {
                    // The destination runs on another zone instance: record the way back before the transfer save.
                    WriteProxyReturn(player, source.Identity.Instance, crossing.Trigger);
                    StoreRouteSavePoint(player, destPlayfieldId, crossing);
                    return true;
                }));
        }

        /// <summary>
        /// A Grid exit beam (TeleportRoutes.json SetSavePoint) saves the character at its landing, as retail's beam does:
        /// only the location, not an insurance terminal's fee or XP save. Stored before the transfer, so the transfer
        /// save carries it.
        /// </summary>
        static void StoreRouteSavePoint(Player player, int destPlayfieldId, ZoneCrossing crossing)
        {
            // Only a teleports landing sets SetsSavePoint: a routed pad, or a door routed to coordinates.
            if (crossing.Trigger.SetsSavePoint
                && crossing.Trigger.Kind is ZoneTriggerKind.TargetVicinity or ZoneTriggerKind.PortalDynel)
                player.StoreSavePoint(destPlayfieldId, crossing.Landing);
        }

        /// <summary>
        /// A portal's teleport function carries criteria (a dungeon's level cap, Borealis Backyard's "level 2 or 1000
        /// credits"). When they fail the character stays; the client runs the portal's walk-in itself and shows its Text
        /// functions, so the server sends nothing. A portal with no criteria on its teleport always lets the character
        /// through.
        /// </summary>
        bool MayWalkThrough(Player player, ZoneTriggerVolume trigger)
        {
            if (trigger.Kind != ZoneTriggerKind.PortalDynel || trigger.WalkIn is not { Count: > 0 } spells)
                return true;

            Inventory.ItemSpell? teleport = spells.Find(IsTeleport);
            if (teleport == null || Passes(player, teleport))
                return true;

            _logger.Info($"Portal refused character={player.Identity.Instance} door={trigger.DynelInstance}");
            return false;
        }

        /// <summary>Whether the crossing moves whoever makes it: anything but a pad whose event has no teleport.</summary>
        static bool TakesAway(ZoneCrossing crossing)
            => crossing.Trigger.Kind != ZoneTriggerKind.TargetVicinity || crossing.DestPlayfieldId != 0
                || crossing.Trigger.Entered != null
                || (crossing.Trigger.VicinityEvents?.SpellList.TryGetValue(crossing.Trigger.StaticEvent, out List<Inventory.ItemSpell>? rows) == true
                    && rows.Exists(IsTeleport));

        static bool IsTeleport(Inventory.ItemSpell spell)
            => spell.Is(AORebirth.Enums.FunctionType.TeleportProxy) || spell.Is(AORebirth.Enums.FunctionType.TeleportProxy2)
                || spell.Is(AORebirth.Enums.FunctionType.Teleport) || spell.Is(AORebirth.Enums.FunctionType.LineTeleport);

        static bool Passes(Player player, Inventory.ItemSpell spell)
            => Inventory.ItemTemplate.MeetsRequirements(spell.Requirements, stat => player.Stats.Get(stat), player.ResolveRequirement);

        static ProxyReturn ReadProxyReturn(Player player)
            => new()
            {
                PlayfieldId = player.Stats.GetOrZero(CharacterStat.ExternalPlayfieldInstance),
                DoorInstance = player.Stats.GetOrZero(CharacterStat.ExternalDoorInstance)
            };

        /// <summary>
        /// Remembers the door a proxy sent the character through so its exit can bring them back,
        /// and forgets any earlier one otherwise. Wall borders, destination lines and one-way
        /// proxies all clear it, so a stale door cannot pull a character across the world later.
        /// </summary>
        static void WriteProxyReturn(Player player, int sourcePlayfieldId, ZoneTriggerVolume trigger)
        {
            bool records = trigger.RecordsReturn;
            player.Stats.Set(
                CharacterStat.ExternalPlayfieldInstance,
                records ? sourcePlayfieldId : 0,
                StatDetail.Base,
                dirty: true);
            player.Stats.Set(
                CharacterStat.ExternalDoorInstance,
                records ? trigger.DynelInstance : 0,
                StatDetail.Base,
                dirty: true);
        }

        /// <summary>
        /// Zone surface teleportals (AODB SurfaceResource.Teleportal, gathered by the collision loader): each becomes
        /// an area trigger into its destination playfield's destination line.
        /// </summary>
        void BakeTeleportalTriggers(IReadOnlyList<AODB.Common.RDBObjects.SurfaceTeleportal>? teleportals)
        {
            if (teleportals == null)
                return;

            foreach (AODB.Common.RDBObjects.SurfaceTeleportal teleportal in teleportals)
            {
                if (teleportal.Area.Count < 3 || teleportal.DestinationPlayfield <= 0
                    || teleportal.DestinationLine < 1 || teleportal.DestinationLine > byte.MaxValue)
                    continue;

                float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                foreach (AODB.Common.Structs.Vector3 point in teleportal.Area)
                {
                    minX = MathF.Min(minX, point.X);
                    maxX = MathF.Max(maxX, point.X);
                    minZ = MathF.Min(minZ, point.Z);
                    maxZ = MathF.Max(maxZ, point.Z);
                }

                _triggers.Add(
                    new ZoneTriggerVolume
                    {
                        Kind = ZoneTriggerKind.Teleportal,
                        Id = _nextTriggerId++,
                        MinX = minX,
                        MaxX = maxX,
                        MinZ = minZ,
                        MaxZ = maxZ,
                        DestPlayfieldId = teleportal.DestinationPlayfield,
                        DestIndex = (byte)teleportal.DestinationLine,
                        Teleportal = teleportal
                    });
            }
        }

        /// <summary>
        /// The playfield's zoning water (WaterExits.json): each Water.dat plane carrying the configured flags becomes a
        /// trigger for anyone under its surface. Playfields without an entry, or without Water.dat, get none.
        /// </summary>
        /// <summary>
        /// Zoning water: the WaterExits.json entry for this playfield, or with none, the save point. Water flagged to zone
        /// (Water.dat 0x10) always takes the character somewhere, so nobody is left stuck in it.
        /// </summary>
        void BakeWaterExitTriggers(string gameDataRoot, int playfieldId)
        {
            if (string.IsNullOrWhiteSpace(gameDataRoot))
                return;

            bool listed = WaterExitCatalog.For(gameDataRoot).TryGet(playfieldId, out WaterExit exit);
            string path = GameDataPaths.ResolveFile(gameDataRoot, GameDataPaths.PlayfieldWaterRelativePath(playfieldId));
            if (!System.IO.File.Exists(path))
            {
                if (listed)
                    _logger.Warn("WaterExits.json lists playfield " + playfieldId + " but it has no " + GameDataPaths.WaterFileName);
                return;
            }

            if (!listed)
                exit = new WaterExit { DestinationPlayfield = WaterExit.ToSavePoint };

            List<PlayfieldWaterEntry> waters = PlayfieldWaterDat.Parse(System.IO.File.ReadAllBytes(path), out _);
            var landing = new AoVector3(exit.X, exit.Y, exit.Z);
            foreach (PlayfieldWaterEntry water in waters)
            {
                if ((water.Flags & exit.WaterFlags) == 0 || water.Vertices == null || water.Triangles == null)
                    continue;

                float[] v = water.Vertices;
                short[] tri = water.Triangles;
                var corners = new List<float>(tri.Length * 3);
                float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                float surface = float.MinValue;
                for (int i = 0; i + 2 < tri.Length; i += 3)
                {
                    if (!IsVertex(tri[i], v) || !IsVertex(tri[i + 1], v) || !IsVertex(tri[i + 2], v))
                        continue;

                    for (int k = 0; k < 3; k++)
                    {
                        int index = tri[i + k] * 3;
                        float x = v[index], y = v[index + 1], z = v[index + 2];
                        corners.Add(x);
                        corners.Add(y);
                        corners.Add(z);
                        minX = MathF.Min(minX, x);
                        maxX = MathF.Max(maxX, x);
                        minZ = MathF.Min(minZ, z);
                        maxZ = MathF.Max(maxZ, z);
                        surface = MathF.Max(surface, y);
                    }
                }

                if (corners.Count < 9)
                    continue;

                _triggers.Add(
                    new ZoneTriggerVolume
                    {
                        Kind = ZoneTriggerKind.WaterExit,
                        Id = _nextTriggerId++,
                        MinX = minX,
                        MaxX = maxX,
                        MinZ = minZ,
                        MaxZ = maxZ,
                        MaxY = surface,
                        DestPlayfieldId = exit.DestinationPlayfield,
                        Landing = landing,
                        WaterTriangles = corners.ToArray()
                    });
            }
        }

        static bool IsVertex(short index, float[] vertices) => index >= 0 && (index * 3) + 2 < vertices.Length;

        /// <summary>
        /// Doors the client treats as exits: their placement blob sets ExitInstance (the client then registers them as
        /// entrance/exit doors and starts a zone change on contact). The destination is not in the data, so it comes
        /// from TeleportRoutes.json: a routed door becomes an ordinary door-to-door portal; an unrouted one becomes an
        /// <see cref="ZoneTriggerKind.ExitDoor"/>. Doors that already zone by their own events are left alone.
        /// A plain door (no events, no ExitInstance) that has a teleports route is an entrance into an interior: it
        /// becomes a door-to-door portal that records the way back, so it opens its own copy of the interior (4531's
        /// C00611B3 into 4575, live capture 2026-10-30).
        /// </summary>
        void BakeExitDoorTriggers(PlayfieldDynels? dynels, int playfieldId)
        {
            if (dynels?.Dynels == null)
                return;

            foreach (PlayfieldDynel d in dynels.Dynels)
            {
                // Only the door's own events count: a dynel instance is unique per identity type, and a Terminal
                // (4313's lift pad) can share this door's number.
                if (d.IdentityType != (int)IdentityType.Door
                    || PortalDoorLandingResolver.TryReadPortal(d, out _))
                    continue;

                // A disabled door is a plain door: no exit, no routed entrance.
                if (IsRouteDisabled((int)IdentityType.Door, d.IdentityInstance))
                    continue;

                bool exit = ExitInstanceOf(d) > 0;
                bool hasRoute = HasRoute((int)IdentityType.Door, d.IdentityInstance);
                if (!exit && !hasRoute)
                    continue;
                // A door with an ACG building behind it already walks in (BakeMissionEntranceTriggers); an unrouted exit
                // trigger on it would only answer "destination unknown" over the dungeon.
                if (!hasRoute && Quests.Dungeons.Static.AcgBuildingDoors.CarriesOwnBuilding(d))
                    continue;
                // A door that teleports from its own vicinity pad (4001's C0000FA1, level-capped TeleportProxy2 into 4313)
                // already zones by its own events: a route must not add a walk-in crossing that bypasses its criteria and
                // beats the pad to every step.
                if (!exit && PortalDoorLandingResolver.TryReadVicinityProxy(d, out _))
                    continue;

                float x = d.Position.X;
                float y = d.Position.Y;
                float z = d.Position.Z;
                const float r = TriggerVolumeCatalog.PortalRadius;
                const float h = TriggerVolumeCatalog.PortalHalfHeight;
                var volume = new ZoneTriggerVolume
                {
                    Kind = ZoneTriggerKind.ExitDoor,
                    Id = _nextTriggerId++,
                    MinX = x - r,
                    MaxX = x + r,
                    MinZ = z - r,
                    MaxZ = z + r,
                    MinY = y - h,
                    MaxY = y + h,
                    CenterX = x,
                    CenterY = y,
                    CenterZ = z,
                    Radius = r,
                    DynelInstance = d.IdentityInstance
                };

                ApplyClientSphere(volume, d, x, y, z, DoorRotation(d));
                bool routed = TryApplyDoorRoute(volume, d.IdentityInstance);
                if (!exit)
                {
                    // A routed entrance; an unusable route leaves the plain door as it was. A door route records the
                    // way back; a landing on coordinates has no door to come back out of.
                    if (!routed)
                        continue;
                    volume.RecordsReturn = volume.LandingKind == PortalLandingKind.DoorDynel;
                }

                _triggers.Add(volume);
            }
        }

        /// <summary>
        /// A teleports route on an exit door turns it into an ordinary door-to-door portal to the routed door. Only
        /// routes to a door of the destination playfield (0xC0nnPPPP with PPPP the playfield) are supported.
        /// </summary>
        bool TryApplyDoorRoute(ZoneTriggerVolume volume, int doorInstance)
            => TryApplyDoorRoute(volume, (int)IdentityType.Door, doorInstance);

        /// <summary>A TeleportRoutes.json "Disabled" row on this playfield's statel.</summary>
        bool IsRouteDisabled(int statelType, int instance)
            => _gameData.IsTeleportRouteDisabled(_playfieldId, statelType, unchecked((uint)instance));

        /// <summary>A door route or a landing on this playfield's statel (a Disabled row counts: it is a route to nowhere).</summary>
        bool HasRoute(int statelType, int instance)
            => _gameData.TryGetTeleportRoute(_playfieldId, statelType, unchecked((uint)instance), out _, out _, out _)
               || _gameData.TryGetTeleportLanding(_playfieldId, statelType, unchecked((uint)instance), out _, out _, out _);

        /// <summary>
        /// A teleports landing on a door-like statel: walking in lands on the coordinates of another playfield (and saves
        /// there with SetSavePoint), as a routed vicinity pad does. False when it has none or it lands in this playfield.
        /// </summary>
        bool TryApplyLandingRoute(ZoneTriggerVolume volume, int statelType, int instance)
        {
            if (!_gameData.TryGetTeleportLanding(_playfieldId, statelType, unchecked((uint)instance),
                    out int routedPlayfield, out AoVector3 landing, out bool setsSavePoint)
                || routedPlayfield <= 0 || routedPlayfield == _playfieldId)
                return false;

            volume.Kind = ZoneTriggerKind.PortalDynel;
            volume.DestPlayfieldId = routedPlayfield;
            volume.LandingKind = PortalLandingKind.Coordinates;
            volume.Landing = landing;
            volume.DestDoorInstance = 0;
            volume.DestIndex = 0;
            volume.SetsSavePoint = setsSavePoint;
            volume.RecordsReturn = false;
            return true;
        }

        /// <summary>
        /// A routed statel of <paramref name="statelType"/> (a door, or a mission entrance) as a walk-in to its routed
        /// door, or to its landing.
        /// </summary>
        bool TryApplyDoorRoute(ZoneTriggerVolume volume, int statelType, int doorInstance)
        {
            if (!_gameData.TryGetTeleportRoute(
                    _playfieldId,
                    statelType,
                    unchecked((uint)doorInstance),
                    out int routedPlayfield,
                    out int routedType,
                    out uint routedInstance))
                return TryApplyLandingRoute(volume, statelType, doorInstance);

            if (routedType != (int)IdentityType.Door || routedPlayfield <= 0 || routedPlayfield > 0xFFFF
                || (routedInstance & 0xFF000000u) != 0xC0000000u
                || (routedInstance & 0xFFFFu) != (uint)routedPlayfield)
            {
                _logger.Warn(
                    "Exit door route ignored: unsupported target playfield=" + _playfieldId
                    + " door=" + doorInstance.ToString("X8", CultureInfo.InvariantCulture)
                    + " destinationPf=" + routedPlayfield + " destinationType=" + routedType);
                return false;
            }

            volume.Kind = ZoneTriggerKind.PortalDynel;
            volume.DestPlayfieldId = routedPlayfield;
            volume.LandingKind = PortalLandingKind.DoorDynel;
            volume.DestDoorInstance = unchecked((int)routedInstance);
            volume.DoorClearance = PortalDoorLandingResolver.ExitDoorClearance;
            return true;
        }

        /// <summary>Mesh (12) and Scale (360) a placed dynel's own stats set; 0 for each it does not set.</summary>
        /// <summary>A stat the placed dynel's own blob sets over its template, if any.</summary>
        static bool TryPlacedStat(PlayfieldDynel dynel, int statId, out int value)
        {
            value = 0;
            if (dynel.Blob == null || dynel.Blob.Length <= 12)
                return false;

            try
            {
                AODB.Common.RDBObjects.DynelBlob blob = new AODB.Common.RDBObjects.ItemBase().ReadDynelBlob(dynel.Blob);
                foreach (KeyValuePair<int, int> stat in blob.AppliedStats)
                {
                    if (stat.Key == statId)
                    {
                        value = stat.Value;
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                // An unreadable blob keeps the template's stats.
            }

            return false;
        }

        static void PlacedLook(PlayfieldDynel dynel, out int mesh, out int scale)
        {
            mesh = 0;
            scale = 0;
            if (dynel.Blob == null || dynel.Blob.Length <= 12)
                return;

            try
            {
                AODB.Common.RDBObjects.DynelBlob blob = new AODB.Common.RDBObjects.ItemBase().ReadDynelBlob(dynel.Blob);
                foreach (KeyValuePair<int, int> stat in blob.AppliedStats)
                {
                    if (stat.Key == (int)CharacterStat.Mesh)
                        mesh = stat.Value;
                    else if (stat.Key == (int)CharacterStat.Scale)
                        scale = stat.Value;
                }
            }
            catch (Exception)
            {
                // An unreadable blob keeps the template's look.
            }
        }

        /// <summary>ExitInstance (189) set by a door's placement blob; 0 when it has none or the blob does not read.</summary>
        internal static int ExitInstanceOf(PlayfieldDynel door)
        {
            if (door.Blob == null || door.Blob.Length <= 12)
                return 0;

            try
            {
                AODB.Common.RDBObjects.DynelBlob blob = new AODB.Common.RDBObjects.ItemBase().ReadDynelBlob(door.Blob);
                foreach (KeyValuePair<int, int> stat in blob.AppliedStats)
                {
                    if (stat.Key == (int)CharacterStat.ExitInstance)
                        return stat.Value;
                }
            }
            catch (Exception)
            {
                // An unreadable blob is not an exit.
            }

            return 0;
        }

        void TellExitDestinationUnknown(Player player, ZoneTriggerVolume door)
        {
            player.Session?.Send(new LostEden.Protocol.Messages.N3Messages.ChatTextMessage
            {
                Identity = player.Identity,
                Text = "This exit's destination is unknown (door "
                       + door.DynelInstance.ToString("X8", CultureInfo.InvariantCulture)
                       + " on playfield " + _playfieldId + " has no teleports route)."
            });
            _logger.Warn(
                "Exit door has no destination: playfield=" + _playfieldId
                + " door=" + door.DynelInstance.ToString("X8", CultureInfo.InvariantCulture)
                + " character=" + player.Identity.Instance);
        }

        void BakeWallTriggers(PlayfieldWalls? walls)
        {
            if (walls?.WallGroups == null)
                return;

            for (int g = 0; g < walls.WallGroups.Count; g++)
            {
                PlayfieldWallGroup group = walls.WallGroups[g];
                if (group?.Walls == null || group.Walls.Count < 2)
                    continue;

                int n = group.Walls.Count;
                for (int i = 0; i < n; i++)
                {
                    PlayfieldWall a = group.Walls[i];
                    PlayfieldWall b = group.Walls[(i + 1) % n];
                    if (b.DestinationPlayfield <= 0)
                        continue;

                    // Bin AABB pad only; crossing is authoritative, proximity uses WallProximity.
                    float pad = TriggerVolumeCatalog.WallProximity;
                    float minX = MathF.Min(a.X, b.X) - pad;
                    float maxX = MathF.Max(a.X, b.X) + pad;
                    float minZ = MathF.Min(a.Z, b.Z) - pad;
                    float maxZ = MathF.Max(a.Z, b.Z) + pad;

                    // 687 names lines of 685 that do not exist (bug 1274): the border back stands in for the line.
                    PlayfieldDestination? borderBack = null;
                    if (!_destinations.TryGetDestination(b.DestinationPlayfield, b.DestinationIndex, out _))
                        borderBack = WallZoneLandingResolver.FindBorderBack(_destinations, _playfieldId, a, b,
                            _gameData.GetPlayfieldGeometry(b.DestinationPlayfield).Walls);

                    _triggers.Add(
                        new ZoneTriggerVolume
                        {
                            BorderBack = borderBack,
                            Kind = ZoneTriggerKind.WallBorder,
                            Id = _nextTriggerId++,
                            MinX = minX,
                            MaxX = maxX,
                            MinZ = minZ,
                            MaxZ = maxZ,
                            SegAx = a.X,
                            SegAz = a.Z,
                            SegBx = b.X,
                            SegBz = b.Z,
                            DestPlayfieldId = b.DestinationPlayfield,
                            DestIndex = b.DestinationIndex
                        });
                }
            }
        }

        /// <summary>
        /// Drops a character's trigger memory and ignores further triggers briefly. A line teleport
        /// calls this so the landing pad does not immediately fire, and so the source pad cannot
        /// fire again while a playfield transfer is still in flight.
        /// </summary>
        public void ForgetCharacterTriggers(int characterId)
        {
            DropCharacterTriggerMemory(characterId);
            double now = Environment.TickCount64 / 1000.0;
            _zoneGraceUntil[characterId] = now + ZoneGrace.Current(characterId, now);
        }

        /// <summary>
        /// A lift within the playfield put the character at <paramref name="landing"/>: its next step is measured from
        /// there. A pad it landed in fires only once left and entered again; any other fires at once. The Fixer Grid's
        /// next pad is 2.3 m from each landing, which a runner had crossed before <see cref="ForgetCharacterTriggers"/>'s
        /// pause was over (bug 1223). Only for a landing whose late client moves are refused
        /// (<see cref="Movement.CharacterMotor.HoldsLateMovesFor"/>): one of those would put the body back on the pad it left.
        /// EXPLOIT guard: a modified client can still report the landing and then the old pad, so the lift just ridden
        /// rests for <see cref="LiftRestSeconds"/>; without that it could be ridden every tick.
        /// </summary>
        public void LandCharacter(int characterId, AoVector3 landing)
        {
            var state = new PlayerTriggerState { PreviousX = (float)landing.x, PreviousZ = (float)landing.z, HasPrevious = true };
            _triggers.CollectOverlapping((float)landing.x, (float)landing.y, (float)landing.z, state.Overlapping);
            if (_playerTriggerState.TryGetValue(characterId, out PlayerTriggerState? before))
                state.KeepResting(before);
            _playerTriggerState[characterId] = state;
        }

        /// <summary>
        /// How long zone triggers ignore a character after a zone, per character across playfields. The first zone gets
        /// a short grace so the character can turn straight back out (the client freezes a walk-in it thinks will zone
        /// until the server answers). Only bouncing back and forth between the same two playfields builds a streak:
        /// past <see cref="FreeZones"/> such zones, each within <see cref="ResetSeconds"/> of the last, the grace doubles,
        /// which breaks an accidental door loop. Travelling on through different playfields never builds one.
        /// </summary>
        static class ZoneGrace
        {
            const double BaseSeconds = 0.5;
            const double MaxSeconds = 4.0;
            const double ResetSeconds = 10.0;
            const int FreeZones = 3;

            static readonly object Sync = new();
            static readonly Dictionary<int, (double Grace, double LastZone, int Streak, long Pair)> State = new();

            /// <summary>Records a zone from <paramref name="fromPlayfield"/> to <paramref name="toPlayfield"/> and returns the grace it earns.</summary>
            public static double OnZone(int characterId, double now, int fromPlayfield, int toPlayfield)
            {
                long pair = ((long)Math.Min(fromPlayfield, toPlayfield) << 32) | (uint)Math.Max(fromPlayfield, toPlayfield);
                lock (Sync)
                {
                    int streak = State.TryGetValue(characterId, out var last)
                        && last.Pair == pair
                        && now - last.LastZone < ResetSeconds
                        ? last.Streak + 1
                        : 1;
                    double grace = streak <= FreeZones
                        ? BaseSeconds
                        : Math.Min(BaseSeconds * Math.Pow(2.0, streak - FreeZones), MaxSeconds);
                    State[characterId] = (grace, now, streak, pair);
                    return grace;
                }
            }

            /// <summary>The grace from the character's latest zone, or the base grace once it has lapsed.</summary>
            public static double Current(int characterId, double now)
            {
                lock (Sync)
                {
                    if (!State.TryGetValue(characterId, out var last))
                        return BaseSeconds;
                    if (now - last.LastZone >= ResetSeconds)
                    {
                        State.Remove(characterId);
                        return BaseSeconds;
                    }

                    return last.Grace;
                }
            }
        }

        /// <summary>
        /// Forgets where the character last stood on this playfield. A transfer must sample from
        /// the landing alone: a segment drawn from the spot they occupied before they left will
        /// cross the ring they just used and send them straight back.
        /// </summary>
        public void DropCharacterTriggerMemory(int characterId)
        {
            _playerTriggerState.Remove(characterId);
        }

        /// <summary>
        /// Runs a pad's rows on the character that walked into it: a player from the crossing pass, or an NPC from
        /// <see cref="TickNpcWalkIns"/> on a pad that fires on NPCs. Only its criteria decide what lands on an NPC; a
        /// scheduled AreaTrigger event is a player's static use and never runs for one.
        /// </summary>
        /// <summary>
        /// Once every <see cref="WhileInsideSeconds"/>, the nanos of a <see cref="ZoneTriggerVolume.WhileInside"/> pad on a
        /// player standing in it: one still running from it is renewed, any other is cast under its own criteria. Shivering
        /// Pete's dig spot (269490) marks the player for 1.8 s; cast only on crossing its ring, 9.7 m out, the mark was over
        /// before anyone reached the coordinates and dug (bug #1244), while retail still gave the tube 15 s after the beep.
        /// The mark takes the place of the attunement its criteria ask for (one nano line), so they cannot renew it; the
        /// shovel ends the mark the same way, so one attunement still digs once.
        /// </summary>
        void CastWhileInside(PlayfieldType playfield, Player player, PlayerTriggerState state, double now)
        {
            if (now < state.NextWhileInside || player.IsDead || player.Session == null
                || !ReferenceEquals(player.Playfield, playfield))
                return;

            foreach (ZoneTriggerVolume pad in _triggers.WhileInsidePads)
            {
                if (!state.Overlapping.Contains(pad.Id))
                    continue;
                state.NextWhileInside = now + WhileInsideSeconds;
                try
                {
                    ItemTemplate events = pad.WhileInside!;
                    IItemBuilder items = playfield.GetRequiredService<IItemBuilder>();
                    foreach (ItemSpell row in events.SpellList[EventType.OnEnter])
                    {
                        // EXPLOIT guard: a nano that does something as it lands (gives an item, heals, teleports) would do
                        // it every second. Only one that just runs, a mark others ask for, is cast again.
                        if (!row.TryReadInt(0, out int nanoId) || nanoId <= 0
                            || HasFunctions(items.CreateTemplate(nanoId, nanoId, 1)))
                            continue;
                        if (player.TryGetBuff(nanoId, out _))
                            Nanos.NanoCastFunctions.TryExecute(player, null, row, items,
                                playfield.GetRequiredService<IInventoryRepository>());
                        else
                            events.ExecuteStaticSpell(row, player, new SpellCriteria { SourceDoorInstance = pad.DynelInstance });
                    }
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                        "Pad {0} failed on character {1} standing in it on playfield {2}", pad.DynelInstance,
                        player.Identity.Instance, _playfieldId));
                }

                // One pad a second is enough: a spot laid again before the last one expired is the same spot twice.
                return;
            }
        }

        static bool HasFunctions(ItemTemplate nano)
        {
            foreach (List<ItemSpell> functions in nano.SpellList.Values)
                if (functions.Count > 0)
                    return true;
            return false;
        }

        void FireTargetVicinity(PlayfieldType playfield, Character character, ZoneTriggerVolume pad)
        {
            if (pad.Entered != null)
            {
                if (character is Player { Session: not null } entering)
                    pad.Entered(entering);
                return;
            }

            ItemTemplate? events = pad.VicinityEvents;
            if (events == null || character is Player { Session: null })
                return;

            var criteria = new SpellCriteria { SourceDoorInstance = pad.DynelInstance };
            if (events.SpellList.TryGetValue(pad.StaticEvent, out List<ItemSpell>? rows)
                && rows.Exists(DynelEventSpells.IsAreaTrigger))
            {
                // Never infer a placed owner from proximity or its instance number alone.
                if (character is Player player
                    && playfield.GetRequiredService<DynelRegistry>().TryGet(pad.DynelIdentity, out ZoneEngine_New.Core.Entities.Dynel? dynel)
                    && dynel is StaticDynel owner)
                {
                    playfield.GetRequiredService<AreaTriggerService>().BeginEvent(owner, player, pad.StaticEvent, criteria);
                }
                return;
            }

            if (rows == null || !rows.Exists(IsOwnerRow))
            {
                events.ExecuteSpells(
                    pad.StaticEvent,
                    character,
                    playfield.GetRequiredService<IInventoryRepository>(),
                    playfield.GetRequiredService<IItemBuilder>(),
                    criteria);
                return;
            }

            // On a vicinity or entry event ApplyOn Wearer (2) is the character in range and User (1) the item itself, as
            // AreaTriggerService resolves them. The Scheol spider trap (Collision Item GASD 228380) runs SpawnMonster2 and
            // its text on the player, then Set Health 0 and Set TimeExist 1 on itself: those end the trap, never the player.
            bool fired = false;
            bool destroysOwner = false;
            bool ownerRowPassed = false;
            foreach (ItemSpell row in rows)
            {
                if (IsOwnerRow(row))
                {
                    // An owner row with criteria of its own reads them from the character walking in, and ends the
                    // owner when they pass, whatever the other rows did: Unicorn Laser Fence 257468 opens for the Rookie
                    // Alien Hunter (NPCFamily 219), whom its player-killing row never touches (team request 156).
                    if (row.Requirements is { Count: > 0 })
                        ownerRowPassed |= IsSelfDestruct(row) && OwnerRowPasses(row, character);
                    else
                        destroysOwner |= IsSelfDestruct(row);
                    continue;
                }
                fired |= events.ExecuteStaticSpell(row, character, criteria);
            }

            // An owner row without criteria ends the owner only with a row that ran on the character (its criteria
            // failed: a GM, an NPC): the trap stays armed.
            if ((fired && destroysOwner) || ownerRowPassed)
                DestroyVicinityOwner(playfield, pad.DynelIdentity);
        }

        /// <summary>An owner row's criteria, every selector read from the character that walked in.</summary>
        internal static bool OwnerRowPasses(ItemSpell row, Character walker)
        {
            var subject = new RequirementSubject(stat => walker.Stats.Get(stat), walker.ResolveRequirement);
            return ItemTemplate.MeetsRequirements(row.Requirements, subject, subject, subject);
        }

        static bool IsOwnerRow(ItemSpell row) => row.Target == (int)AORebirth.Enums.ItemTarget.User;

        /// <summary>A Set that ends the dynel it runs on: Health to 0 or below, or a TimeExist countdown.</summary>
        internal static bool IsSelfDestruct(ItemSpell row)
            => row.Is(AORebirth.Enums.FunctionType.Set)
                && row.TryReadInt(0, out int stat)
                && (stat == (int)CharacterStat.TimeExist
                    || (stat == (int)CharacterStat.Health && row.TryReadInt(1, out int value) && value <= 0));

        /// <summary>
        /// Removes a vicinity pad's owner as if picked up (GM <c>.despawn</c>): a spawn point's static comes back on its
        /// own timer, a loose world item just goes. A placed playfield static is left alone.
        /// </summary>
        internal static void DestroyVicinityOwner(PlayfieldType playfield, Identity owner)
        {
            if (!playfield.GetRequiredService<DynelRegistry>().TryGet(owner, out ZoneEngine_New.Core.Entities.Dynel? dynel)
                || dynel is not StaticDynel staticDynel || !ReferenceEquals(staticDynel.Playfield, playfield))
                return;
            if (playfield.GetService<HashSpawnSystem>()?.TryDespawnStaticAsDeath(staticDynel) != true
                && staticDynel is WorldItem worldItem)
                playfield.GetRequiredService<SpawnService>().DespawnStatic(worldItem);
        }

        void BakeVicinityTriggers(PlayfieldDynels? dynels, IItemTemplateCatalog? itemTemplates)
        {
            if (dynels?.Dynels == null)
                return;

            for (int i = 0; i < dynels.Dynels.Count; i++)
            {
                PlayfieldDynel d = dynels.Dynels[i];
                // Placement spells win. Jobe teleporting rings leave the placement empty and keep
                // OnTargetInVicinity Teleport on the item template.
                ItemTemplate events = DynelEventSpells.WithOnUseFromDynel(
                    new ItemTemplate { Id = d.TemplateId },
                    d);
                if (!events.SpellList.ContainsKey(EventType.OnTargetInVicinity)
                    && itemTemplates != null
                    && itemTemplates.TryGet(d.TemplateId, out ItemTemplate? fromTemplate)
                    && fromTemplate.SpellList.ContainsKey(EventType.OnTargetInVicinity))
                    events = fromTemplate;

                if (!events.SpellList.TryGetValue(EventType.OnTargetInVicinity, out List<ItemSpell>? vicinityRows))
                    continue;
                // A disabled statel's teleporting pad is not there at all; a pad that only talks or casts stays.
                if (vicinityRows.Exists(IsTeleport) && IsRouteDisabled(d.IdentityType, d.IdentityInstance))
                    continue;

                PlacedLook(d, out int mesh, out int scale);
                bool routed = _gameData.TryGetTeleportLanding(
                    _playfieldId,
                    d.IdentityType,
                    unchecked((uint)d.IdentityInstance),
                    out int routedPlayfield,
                    out AoVector3 landing,
                    out bool setsSavePoint)
                    && routedPlayfield > 0
                    && routedPlayfield != _playfieldId;
                // UseOn / TeleportProxy2 lands 2.5 m from the beam; the 1 m default misses that spot.
                float minRadius = routed
                    ? PortalDoorLandingResolver.Proxy2EntryDoorClearance
                    : 0f;
                ZoneTriggerVolume pad = AddVicinityPad(
                    new Identity { Type = (IdentityType)d.IdentityType, Instance = d.IdentityInstance },
                    d.TemplateId,
                    events,
                    d.Position.X,
                    d.Position.Y,
                    d.Position.Z,
                    mesh,
                    scale,
                    minRadius);
                if (routed)
                {
                    pad.DestPlayfieldId = routedPlayfield;
                    pad.Landing = landing;
                    pad.SetsSavePoint = setsSavePoint;
                }
            }
        }

        void BakeStaticEntryTriggers(PlayfieldDynels? dynels, IItemTemplateCatalog? itemTemplates)
        {
            if (dynels?.Dynels == null)
                return;
            foreach (PlayfieldDynel dynel in dynels.Dynels)
            {
                // The established portal path owns transport and its criteria. Do not add a second
                // crossing or execute its Teleport again merely because it also has entry functions.
                if (PortalDoorLandingResolver.TryReadPortal(dynel, out _))
                    continue;
                ItemTemplate events = DynelEventSpells.WithOnUseFromDynel(new ItemTemplate { Id = dynel.TemplateId }, dynel);
                if (!events.SpellList.ContainsKey(EventType.OnEnter)
                    && itemTemplates != null && itemTemplates.TryGet(dynel.TemplateId, out ItemTemplate? template))
                {
                    events = template;
                }
                if (!events.SpellList.TryGetValue(EventType.OnEnter, out List<ItemSpell>? rows)
                    || !rows.Exists(DynelEventSpells.NeedsEntryPad)
                    || (rows.Exists(IsTeleport) && IsRouteDisabled(dynel.IdentityType, dynel.IdentityInstance)))
                    continue;
                PlacedLook(dynel, out int mesh, out int scale);
                AddVicinityPad(new Identity { Type = (IdentityType)dynel.IdentityType, Instance = dynel.IdentityInstance },
                    dynel.TemplateId, events, dynel.Position.X, dynel.Position.Y, dynel.Position.Z,
                    mesh, scale, eventType: EventType.OnEnter);
            }
        }

        /// <summary>
        /// Gives a dynel spawned after the bake (a hash-spawned static such as the Elysium teleporter 245613) the
        /// walk-in pad its OnTargetInVicinity spells need, and one for its OnEnter list. OnEnter needs no AreaTrigger:
        /// the DB1 altars (269535 / 269541 / 269544 / 269547, PF 6003) are SystemText and CastNano rows only, each run
        /// on the entering player under its own criteria (<see cref="FireTargetVicinity"/>). A list with a Teleport
        /// stays with the portal path. False when it has none or already has a pad. With <paramref name="whileInside"/> the
        /// OnEnter nanos go on being cast on a player who stays there (<see cref="CastWhileInside"/>).
        /// </summary>
        public bool RegisterVicinityDynel(Identity identity, ItemTemplate events, float x, float y, float z, bool whileInside = false)
        {
            ArgumentNullException.ThrowIfNull(events);
            bool added = false;
            foreach (EventType eventType in new[] { EventType.OnTargetInVicinity, EventType.OnEnter })
            {
                if (!events.SpellList.TryGetValue(eventType, out List<ItemSpell>? rows)
                    || (eventType == EventType.OnEnter && (rows.Count == 0 || rows.Exists(IsTeleport)))
                    || _triggers.HasStaticEvent(identity, eventType))
                    continue;
                AddVicinityPad(identity, events.Id, events, x, y, z, placedMesh: 0, placedScale: 0, eventType: eventType,
                    whileInside: whileInside && eventType == EventType.OnEnter ? NanosOf(events, rows) : null);
                added = true;
            }
            return added;
        }

        /// <summary>
        /// The CastNano rows of an OnEnter list as an event list of their own; null when it has none.
        /// EXPLOIT guard: only a nano may repeat. A row that gives an item, credits or a teleport fires once a visit.
        /// </summary>
        static ItemTemplate? NanosOf(ItemTemplate events, List<ItemSpell> rows)
        {
            List<ItemSpell> nanos = rows.FindAll(row => row.Is(AORebirth.Enums.FunctionType.CastNano) && !IsOwnerRow(row));
            if (nanos.Count == 0)
                return null;
            var repeated = new ItemTemplate { Id = events.Id, Quality = events.Quality, Name = events.Name };
            repeated.SpellList[EventType.OnEnter] = nanos;
            return repeated;
        }

        /// <summary>
        /// A walk-in pad on a spawned dynel that runs <paramref name="entered"/> for the character stepping in, shaped as a
        /// door's (its template's collision sphere): a city house's door into its inside. Dropped with the dynel's other
        /// pads (<see cref="UnregisterVicinityDynel"/>).
        /// </summary>
        public void RegisterEntryPad(Identity identity, int templateId, float x, float y, float z, Action<Player> entered)
        {
            ArgumentNullException.ThrowIfNull(entered);
            if (_triggers.HasStaticEvent(identity, EventType.OnTargetInVicinity))
                return;
            ZoneTriggerVolume pad = AddVicinityPad(identity, templateId, new ItemTemplate { Id = templateId }, x, y, z, placedMesh: 0, placedScale: 0);
            pad.Entered = entered;
        }

        /// <summary>Drops the pad <see cref="RegisterVicinityDynel"/> gave a dynel that has since despawned.</summary>
        public void UnregisterVicinityDynel(Identity identity)
            => _triggers.RemoveStaticEvents(identity);

        ZoneTriggerVolume AddVicinityPad(
            Identity identity,
            int templateId,
            ItemTemplate events,
            float x,
            float y,
            float z,
            int placedMesh,
            int placedScale,
            float minRadius = 0f,
            EventType eventType = EventType.OnTargetInVicinity,
            ItemTemplate? whileInside = null)
        {
            float r = TriggerVolumeCatalog.TargetVicinityRadius;
            bool explicitRange = events.Stats.TryGetValue(CharacterStat.VicinityRange, out int vicinityRange) && vicinityRange > 0;
            if (explicitRange)
                r = vicinityRange;
            if (minRadius > r)
                r = minRadius;
            var pad = new ZoneTriggerVolume
            {
                Kind = ZoneTriggerKind.TargetVicinity,
                Id = _nextTriggerId++,
                MinX = x - r,
                MaxX = x + r,
                MinZ = z - r,
                MaxZ = z + r,
                CenterX = x,
                CenterY = y,
                CenterZ = z,
                Radius = r,
                DynelInstance = identity.Instance,
                DynelIdentity = identity,
                StaticEvent = eventType,
                VicinityEvents = events,
                WhileInside = whileInside,
                FiresOnNpcs = events.SpellList.TryGetValue(eventType, out List<ItemSpell>? padRows)
                    && DynelEventSpells.TargetsNpcs(padRows)
            };
            float h = TriggerVolumeCatalog.HalfHeight(pad);
            pad.MinY = y - h;
            pad.MaxY = y + h;
            // Without a VicinityRange the pad is the ring's own collision sphere against the player's, as for a door:
            // the 1 m default made the Jobe rings (Harbour to Market 225784, sphere 3.96) fire only dead centre.
            if (!explicitRange)
            {
                int ownMesh = events.Stats.TryGetValue(CharacterStat.Mesh, out int mesh) && mesh > 0 ? mesh : 0;
                ApplyClientSphere(pad, templateId, x, y, z, placedMesh: placedMesh, placedScale: placedScale, ownMesh: ownMesh);
            }
            if (minRadius > pad.Radius)
            {
                pad.Radius = minRadius;
                pad.MinX = x - minRadius;
                pad.MaxX = x + minRadius;
                pad.MinZ = z - minRadius;
                pad.MaxZ = z + minRadius;
            }

            _triggers.Add(pad);
            return pad;
        }

        /// <summary>Doors as sight blockers: the playfield's static doors, plus quest dungeon doors as they spawn.</summary>
        public DoorOcclusion Doors => _doors;

        /// <summary>Shares a placed door's live stats with touch, sight and zone-in state publication.</summary>
        public void BindStaticDoor(StaticDynel door) => _doors.BindStaticDoor(door);

        /// <summary>Applies complete state-machine Flags to a bound door and publishes changed open/lock state.</summary>
        public bool ApplyDoorFlags(PlayfieldType playfield, StaticDynel door, int flags, bool? closeInhibit = null)
            => _doors.ApplyDoorFlags(playfield, door, flags, closeInhibit);

        public bool ApplyDoorFlags(PlayfieldType playfield, Entities.Dynel owner, int flags, bool? closeInhibit = null)
        {
            if (owner is Door door)
            {
                door.ApplyFlags(flags, closeInhibit);
                return true;
            }
            return owner is StaticDynel placed && ApplyDoorFlags(playfield, placed, flags, closeInhibit);
        }

        /// <summary>
        /// Makes a quest dungeon door block line of sight while closed (see <see cref="DoorOcclusion"/>). A template
        /// without a collision sphere does not block; false then.
        /// </summary>
        public bool RegisterDoorBlocker(Door door)
        {
            ArgumentNullException.ThrowIfNull(door);
            if (!_gameData.TryGetDynelCollisionSphere(door.TemplateId, out float radius, out float centerY))
                return false;
            _doors.Add(door, radius, centerY, DoorwayHeight(door.Position));
            return true;
        }

        /// <summary>The tallest doorway a dungeon door is measured against (the Alien Mothership's stand about 6 m).</summary>
        const float MaxDoorwayHeight = 12f;

        /// <summary>Where the doorway measurement starts above the door's base, clear of the floor it stands on.</summary>
        const float DoorwayProbeLift = 0.5f;

        /// <summary>
        /// How high the doorway through <paramref name="doorBase"/> stands open: the first surface straight above it (the
        /// lintel), up to <see cref="MaxDoorwayHeight"/>. 0 when nothing is above it. Surfaces are one-sided, so the
        /// line is cast both ways, as the sight test does.
        /// </summary>
        float DoorwayHeight(AoVector3 doorBase)
        {
            if (Surface == null)
                return 0f;

            float baseY = (float)doorBase.y;
            var low = new Vec3((float)doorBase.x, baseY + DoorwayProbeLift, (float)doorBase.z);
            var high = new Vec3(low.X, baseY + MaxDoorwayHeight, low.Z);
            if (Surface.GetLineIntersection(low, high, out Vec3 hit, out _, false, null)
                || Surface.GetLineIntersection(high, low, out hit, out _, false, null))
                return hit.Y - baseY;
            return 0f;
        }

        /// <summary>A door opened or closed: cached sight lines through it are stale.</summary>
        public void InvalidateLineOfSight() => _losCache.Clear();

        /// <summary>
        /// The doors placed in the playfield data, which every client creates itself: closed ones block sight until
        /// touched (see <see cref="DoorOcclusion"/>). Open and locked come from the template's Flags, which a placed
        /// door's own stats override.
        /// </summary>
        void BakeDoorBlockers(PlayfieldDynels? dynels, IItemTemplateCatalog? itemTemplates)
        {
            if (dynels?.Dynels == null)
                return;

            int skipped = 0;
            foreach (PlayfieldDynel d in dynels.Dynels)
            {
                if (d.IdentityType != (int)IdentityType.Door)
                    continue;

                PlacedLook(d, out int mesh, out int scale);
                if (!_gameData.TryGetDynelCollisionSphere(d.TemplateId, mesh, scale, out float radius, out float centerY))
                {
                    skipped++;
                    continue;
                }

                int flags = itemTemplates != null && itemTemplates.TryGet(d.TemplateId, out ItemTemplate? template)
                    && template != null && template.Stats.TryGetValue(CharacterStat.Flags, out int baseFlags)
                    ? baseFlags
                    : 0;
                if (TryPlacedStat(d, (int)CharacterStat.Flags, out int placedFlags))
                    flags = placedFlags;

                _doors.Add(d.IdentityInstance, new AoVector3(d.Position.X, d.Position.Y, d.Position.Z), d.Heading.Y, d.Heading.W,
                    radius, centerY, flags);
            }

            if (skipped > 0)
                _logger.Warn($"World bake playfield={_playfieldId}: {skipped} door(s) have no collision sphere and do not block sight");
        }

        /// <summary>
        /// Makes a quest dungeon's exit door a walk-out: stepping into it returns the character to
        /// <paramref name="landing"/> on <paramref name="exteriorPlayfieldId"/>, outside the ACG entrance. It records no
        /// way back (the entrance, with a key, is the way back in).
        /// </summary>
        public void RegisterDungeonExit(float x, float y, float z, int doorInstance, int exteriorPlayfieldId, AoVector3 landing, AoQuaternion landingHeading,
            int templateId = 0, AoQuaternion? doorRotation = null)
        {
            if (exteriorPlayfieldId <= 0 || _triggers.HasDynel(ZoneTriggerKind.DungeonExit, doorInstance))
                return;

            const float r = TriggerVolumeCatalog.PortalRadius;
            const float h = TriggerVolumeCatalog.PortalHalfHeight;
            var exit =
                new ZoneTriggerVolume
                {
                    Kind = ZoneTriggerKind.DungeonExit,
                    Id = _nextTriggerId++,
                    MinX = x - r,
                    MaxX = x + r,
                    MinZ = z - r,
                    MaxZ = z + r,
                    MinY = y - h,
                    MaxY = y + h,
                    CenterX = x,
                    CenterY = y,
                    CenterZ = z,
                    Radius = r,
                    DynelInstance = doorInstance,
                    DestPlayfieldId = exteriorPlayfieldId,
                    Landing = landing,
                    LandingHeading = landingHeading
                };
            ApplyClientSphere(exit, templateId, x, y, z, doorRotation);
            _triggers.Add(exit);
        }

        /// <summary>
        /// Gives a placed dynel's walk-in trigger the client's shape: its template's collision sphere against the player's
        /// (GameData DynelCollision.json). Templates without one keep the default disc.
        /// </summary>
        void ApplyClientSphere(ZoneTriggerVolume volume, PlayfieldDynel placed, float x, float y, float z, AoQuaternion? doorRotation = null)
        {
            PlacedLook(placed, out int mesh, out int scale);
            ApplyClientSphere(volume, placed.TemplateId, x, y, z, doorRotation, mesh, scale);
        }

        /// <summary>
        /// <paramref name="ownMesh"/> is the item's own Mesh stat, for a dynel with no placement (a hash-spawned static such
        /// as the Unicorn Laser Fence 278035, mesh 279351): the client builds its sphere from that mesh, so when the
        /// template itself has no sphere on file the mesh's is used.
        /// </summary>
        void ApplyClientSphere(ZoneTriggerVolume volume, int templateId, float x, float y, float z, AoQuaternion? doorRotation = null,
            int placedMesh = 0, int placedScale = 0, int ownMesh = 0)
        {
            if (templateId <= 0 || _gameData.PlayerCollisionSphere is not { } player)
                return;
            if (!_gameData.TryGetDynelCollisionSphere(templateId, placedMesh, placedScale, out float radius, out float centerY)
                && (placedMesh > 0 || ownMesh <= 0
                    || !_gameData.TryGetDynelCollisionSphere(templateId, ownMesh, placedScale, out radius, out centerY)))
                return;

            TriggerVolumeCatalog.MakeClientSphere(volume, x, y, z, radius, centerY, player.Radius, player.CenterY);
            if (doorRotation != null)
                TriggerVolumeCatalog.SetDoorPlane(volume, x, y, z, doorRotation);
        }

        static AoQuaternion DoorRotation(PlayfieldDynel d)
            => new AoQuaternion(d.Heading.X, d.Heading.Y, d.Heading.Z, d.Heading.W);

        /// <summary>
        /// Walking into a mission entrance. The quest dungeon service decides everything (carried key, the quest
        /// behind this entrance, range, cooldown); without a matching key the static dungeon service takes the
        /// entrance when a static dungeon is behind it, else nothing happens and the character walks on.
        /// The overlap memory keeps it from firing again until they step out and back in.
        /// </summary>
        void EnterMissionEntrance(PlayfieldType playfield, Player player, ZoneTriggerVolume entrance)
        {
            try
            {
                // An ACG entrance, or a door the ACG builds a dungeon behind (only a static dungeon is ever behind one).
                IdentityType type = entrance.DynelIdentity.Type == IdentityType.Door ? IdentityType.Door : IdentityType.ACGEntrance;
                var target = new LostEden.Protocol.GameData.Identity { Type = type, Instance = entrance.DynelInstance };
                if (type == IdentityType.Door || playfield.GetService<Quests.Dungeons.QuestDungeonService>()?.TryEnter(player, target) != true)
                    playfield.GetService<Quests.Dungeons.Static.StaticDungeonService>()?.TryEnter(player, target);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Mission entrance " + entrance.DynelInstance.ToString("X8", CultureInfo.InvariantCulture) + " entry failed");
            }
        }

        /// <summary>
        /// One walk-in trigger per MissionEntrance dynel (0xDAC6) in this playfield's Dynels.dat, and per door that
        /// carries its own ACG building (<see cref="Quests.Dungeons.Static.AcgBuildingDoors"/>): walking into either is
        /// how a static dungeon behind it is entered.
        /// </summary>
        void BakeMissionEntranceTriggers(PlayfieldDynels? dynels)
        {
            if (dynels?.Dynels == null)
                return;

            for (int i = 0; i < dynels.Dynels.Count; i++)
            {
                PlayfieldDynel d = dynels.Dynels[i];
                if (IsRouteDisabled(d.IdentityType, d.IdentityInstance))
                    continue;
                if (Quests.Dungeons.Static.AcgBuildingDoors.CarriesOwnBuilding(d))
                {
                    BakeBuildingDoorTrigger(d);
                    continue;
                }
                if (d.IdentityType != (int)IdentityType.ACGEntrance)
                    continue;
                if (BakeRoutedEntranceTrigger(d))
                    continue;

                float x = d.Position.X;
                float y = d.Position.Y;
                float z = d.Position.Z;
                const float r = TriggerVolumeCatalog.MissionEntranceRadius;
                const float h = TriggerVolumeCatalog.PortalHalfHeight;
                var entrance =
                    new ZoneTriggerVolume
                    {
                        Kind = ZoneTriggerKind.MissionEntrance,
                        Id = _nextTriggerId++,
                        MinX = x - r,
                        MaxX = x + r,
                        MinZ = z - r,
                        MaxZ = z + r,
                        MinY = y - h,
                        MaxY = y + h,
                        CenterX = x,
                        CenterY = y,
                        CenterZ = z,
                        Radius = r,
                        DynelInstance = d.IdentityInstance
                    };
                ApplyClientSphere(entrance, d, x, y, z);
                _triggers.Add(entrance);
            }
        }

        /// <summary>
        /// A mission entrance with a TeleportRoutes.json route (Type "ACGEntrance") to a door is a walk-in door to it
        /// instead: walking in moves the character to the routed door and records the entrance as their way back, as a
        /// routed door does. The player market's entrance can be one (it opens the character's market copy). True when
        /// the entrance became one; false leaves it a mission entrance.
        /// </summary>
        bool BakeRoutedEntranceTrigger(PlayfieldDynel d)
        {
            if (!HasRoute((int)IdentityType.ACGEntrance, d.IdentityInstance))
                return false;

            float x = d.Position.X;
            float y = d.Position.Y;
            float z = d.Position.Z;
            const float r = TriggerVolumeCatalog.MissionEntranceRadius;
            const float h = TriggerVolumeCatalog.PortalHalfHeight;
            var volume = new ZoneTriggerVolume
            {
                Kind = ZoneTriggerKind.ExitDoor,
                Id = _nextTriggerId++,
                MinX = x - r,
                MaxX = x + r,
                MinZ = z - r,
                MaxZ = z + r,
                MinY = y - h,
                MaxY = y + h,
                CenterX = x,
                CenterY = y,
                CenterZ = z,
                Radius = r,
                DynelInstance = d.IdentityInstance,
                DynelIdentity = new Identity { Type = IdentityType.ACGEntrance, Instance = d.IdentityInstance }
            };
            ApplyClientSphere(volume, d, x, y, z);
            if (!TryApplyDoorRoute(volume, (int)IdentityType.ACGEntrance, d.IdentityInstance))
                return false;
            volume.RecordsReturn = volume.LandingKind == PortalLandingKind.DoorDynel;
            _triggers.Add(volume);
            return true;
        }

        /// <summary>
        /// A door with an ACG building behind it walks in like a mission entrance, but through the door's own collision
        /// sphere and plane (as an exit door does). Whether a dungeon is behind it is the static dungeon service's call.
        /// </summary>
        void BakeBuildingDoorTrigger(PlayfieldDynel d)
        {
            float x = d.Position.X;
            float y = d.Position.Y;
            float z = d.Position.Z;
            const float r = TriggerVolumeCatalog.PortalRadius;
            const float h = TriggerVolumeCatalog.PortalHalfHeight;
            var volume = new ZoneTriggerVolume
            {
                Kind = ZoneTriggerKind.MissionEntrance,
                Id = _nextTriggerId++,
                MinX = x - r,
                MaxX = x + r,
                MinZ = z - r,
                MaxZ = z + r,
                MinY = y - h,
                MaxY = y + h,
                CenterX = x,
                CenterY = y,
                CenterZ = z,
                Radius = r,
                DynelInstance = d.IdentityInstance,
                DynelIdentity = new LostEden.Protocol.GameData.Identity { Type = IdentityType.Door, Instance = d.IdentityInstance }
            };
            ApplyClientSphere(volume, d, x, y, z, DoorRotation(d));
            _triggers.Add(volume);
        }

        void BakePortalTriggers(PlayfieldDynels? dynels, int playfieldId)
        {
            if (dynels?.Dynels == null)
                return;

            for (int i = 0; i < dynels.Dynels.Count; i++)
            {
                PlayfieldDynel d = dynels.Dynels[i];
                if (IsRouteDisabled(d.IdentityType, d.IdentityInstance)
                    || !PortalDoorLandingResolver.TryReadPortal(d, out PortalDestination portal))
                    continue;

                // A LineTeleport with no playfield of its own lands back in this one.
                int destPlayfieldId = portal.PlayfieldId == 0 ? playfieldId : portal.PlayfieldId;

                float x = d.Position.X;
                float y = d.Position.Y;
                float z = d.Position.Z;
                const float r = TriggerVolumeCatalog.PortalRadius;
                const float h = TriggerVolumeCatalog.PortalHalfHeight;
                var door =
                    new ZoneTriggerVolume
                    {
                        Kind = ZoneTriggerKind.PortalDynel,
                        Id = _nextTriggerId++,
                        MinX = x - r,
                        MaxX = x + r,
                        MinZ = z - r,
                        MaxZ = z + r,
                        MinY = y - h,
                        MaxY = y + h,
                        CenterX = x,
                        CenterY = y,
                        CenterZ = z,
                        Radius = r,
                        DynelInstance = d.IdentityInstance,
                        DestPlayfieldId = destPlayfieldId,
                        LandingKind = portal.Kind,
                        DestDoorInstance = portal.DoorInstance,
                        DoorClearance = portal.DoorClearance,
                        DestIndex = portal.DestinationIndex,
                        RecordsReturn = portal.RecordsReturn,
                        Landing = portal.Landing,
                        WalkIn = DynelEventSpells.ReadWalkIn(d)
                    };
                ApplyClientSphere(door, d, x, y, z,
                    d.IdentityType == (int)IdentityType.Door ? DoorRotation(d) : null);
                ApplyPortalRoute(door, d);
                _triggers.Add(door);
            }
        }

        /// <summary>
        /// A teleports route on a walk-in portal of any kind. A TeleportProxy's door route is already in its placed
        /// arguments (<see cref="TeleportDestinationCatalog.Apply"/>), so it keeps its own clearance and way back; a line
        /// or coordinate portal takes the routed door here. A landing replaces whatever the portal named.
        /// </summary>
        void ApplyPortalRoute(ZoneTriggerVolume door, PlayfieldDynel d)
        {
            if (_gameData.TryGetTeleportRoute(_playfieldId, d.IdentityType, unchecked((uint)d.IdentityInstance),
                    out int routedPlayfield, out _, out uint routedInstance))
            {
                bool alreadyThere = door.LandingKind == PortalLandingKind.DoorDynel
                    && door.DestPlayfieldId == routedPlayfield
                    && door.DestDoorInstance == unchecked((int)routedInstance);
                if (!alreadyThere)
                    TryApplyDoorRoute(door, d.IdentityType, d.IdentityInstance);
                return;
            }

            TryApplyLandingRoute(door, d.IdentityType, d.IdentityInstance);
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            if (SurfaceData != null)
            {
                SurfaceData.Dispose();
                NativeMemoryTrim.Shared.Request(_logger);
            }

            _losCache.Clear();
            _playerTriggerState.Clear();
            _zoneGraceUntil.Clear();
        }

        /// <summary>How long a lift ignores the character it has just moved.</summary>
        const double LiftRestSeconds = 0.5;

        /// <summary>How often a <see cref="ZoneTriggerVolume.WhileInside"/> pad casts again on a player standing in it.</summary>
        internal const double WhileInsideSeconds = 1.0;

        sealed class PlayerTriggerState
        {
            public HashSet<int> Overlapping { get; } = new();

            public float PreviousX { get; set; }

            public float PreviousZ { get; set; }

            public bool HasPrevious { get; set; }

            /// <summary>When a <see cref="ZoneTriggerVolume.WhileInside"/> pad next casts on this player.</summary>
            public double NextWhileInside { get; set; }

            /// <summary>Lifts ridden a moment ago, by trigger id, and when each works again.</summary>
            Dictionary<int, double>? _resting;

            public bool IsResting(int triggerId, double now)
                => _resting != null && _resting.TryGetValue(triggerId, out double until) && now < until;

            public void Rest(int triggerId, double now) => (_resting ??= new())[triggerId] = now + LiftRestSeconds;

            public void KeepResting(PlayerTriggerState before) => _resting = before._resting;
        }

        struct LosCacheEntry
        {
            public bool Clear;
            public long ExpireMs;
        }
    }
}
