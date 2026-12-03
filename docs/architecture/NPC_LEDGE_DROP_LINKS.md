# NPC Ledge Drop Links (design)

Status: IMPLEMENTED 2026-11-28 (bake pass, load side, generator report and spawn audit, tests). Owner: Windows/public master.
Live verification of the descent itself is pending (see Movement). Decision record: `docs/project/KNOWN_DECISIONS.md`.

## Problem

Spawn points authored on ledges, rock tops and tree bases stand on navmesh
polygons that are not connected to the ground the players walk on. The NPC
spawns fine (`Playfield.SnapNpcSpawn` keeps the authored spot when collision
floor is under it), but when a player below aggroes it:

1. `NpcBrain.CanPathTo` asks the target's `ReachMap` whether the NPC's polygon
   was flooded. The ledge polygon never is, so the answer is `Unreachable`.
2. The NPC has no chance against that target, loses it after the grace period
   and stands on its ledge, or leashes.

Measured on the current private meshes (scratch probe, every `position` in
`Spawns.json` + `Districts.json`, feet snapped down 3 m onto the mesh, then a
2000 m reach flood: `TooLarge` = connected to the main mesh, `Flooded` =
isolated island):

| Playfield | Spawn points | On main mesh | On an island | Perched, no polygon | Islands in mesh |
| --- | --- | --- | --- | --- | --- |
| 4311 | 404 | 337 | 64 | 2 | 8354 |
| 4310 | 303 | 284 | 10 | 8 | 11057 |

Drop from the island to the nearest main-mesh landing, 4311 (ring search up
to 15 m around the spawn): 0 under 3 m, 4 at 3-6 m, 27 at 6-12 m, 3 over 12 m,
30 not found within 15 m (those are large islands, over 500 polygons, whose
edge is farther than 15 m from the spawn).

The reported spawns:

| Live NPC | Playfield | Island size | Drop to main | Horizontal |
| --- | --- | --- | --- | --- |
| CIOG cell 1867 (682, 17, 1518) | 4311 | 20 polys | 4.6 m | 4 m |
| CIOG cell 1767 (706, 17, 1424) | 4311 | 2 polys | 7.2 m | 1 m |
| SNOW cell 1767 (703, 17, 1403) | 4311 | 3 polys | 6.9 m | 2 m |
| ATHL cell 2264 (591, 85, 1819) | 4310 | 11 polys | 2.6 m | 2 m |
| MOOT cell 2277 (591, 23, 1243) | 4540 | 8 polys | (district point) | |

These are real ledges 2.6-7.2 m high over 1-4 m of horizontal gap. No bake
parameter connects them: `agentMaxClimb` would have to be metres, and a
steeper `agentMaxSlope` would let ground mobs walk up cliffs.

## Decision

Bake one-way **drop links** into every playfield navmesh as standard Detour
off-mesh connections, generated automatically from the mesh and the collision
geometry after the Recast bake, and teach the reach/island layer to read them.
A route from a ledge to the ground then comes out of the ordinary `TryFindPath`
corridor search with one extra hop; the ground never routes up the ledge.

Why baked: the mesh is already baked offline and streamed; the data needed
(connected components, boundary edges, a clear fall line) is static; the
result is inspectable in the generator output and deterministic per release.
Why one-way: retail mobs come down from ledges and do not climb cliffs; a
bidirectional link would let every ground mob reach a ledge camper.

Preference order checked (`AGENTS.md`): existing mechanism (Detour off-mesh
connections, already tolerated by `NavMeshTileIndex.HasOffMeshConnections`) >
configuration (ruled out by the drop heights above) > targeted change.

## Bake side (`AORebirth.World.Pathfinding`, new `NavMeshDropLinks`)

Runs inside `NavMeshBaker.Bake` after the first `DtNavMesh` is assembled,
before tile data is written. The baker keeps every `RcBuilderResult`, so the
second tile creation is `DtNavMeshBuilder.CreateNavMeshData` only, no second
voxelisation.

1. **Components.** Breadth-first over all polygons of the in-memory mesh via
   Detour links. The largest component by polygon count is `main`; every
   other one is an island.
2. **Boundary samples.** For each island, every polygon edge with no neighbour
   (`neis[j] == 0`) is a mesh border. Sample along it every
   `dropLinks.sampleStepMeters` (default 1.0; at least the midpoint), inset
   0.1 m into the polygon, with the edge's outward 2D normal.
3. **Landing probe.** For each sample and each horizontal reach in
   `{0.5, 1, 1.5, 2, 3, 4, 5}` m (cap `dropLinks.maxHorizontalMeters`, default 5;
   must stay under the 6.24 m tile width so Detour can link into the same or
   an adjacent tile): column query straight down from `sample.y + climb` to
   `sample.y - dropLinks.maxDropMeters` (default 20). Take the highest
   polygon surface found. Require it to be at least `agentMaxClimb` lower
   than the sample and on a different component than the island.
4. **Fall line.** Both legs are checked against the real collision surface
   (`PlayfieldSurfaceFactory.Build(collision).Root.GetLineIntersection`),
   not the navmesh: the detail mesh sits up to a metre off the terrain
   (`detailSampleMaxError` 1), and rays started from the mesh surface read the
   ground itself as a wall (the first 4311 bake rejected 87% of samples that
   way). The edge and landing heights are first re-read from the surface with
   a vertical probe; a landing that is not really `agentMaxClimb` lower is a
   mesh artifact and is skipped (`notLower` in the report). The outward leg
   runs 1 m above the real edge height to above the landing, so a knee-high
   lip or kerb does not block a slide but a parapet, wall or canopy does; the
   drop leg runs from there down to agent height above the real landing.
5. **Selection.** Per sample, keep only the shortest valid drop (smallest
   reach, then smallest height). Along the boundary, keep one link per
   `dropLinks.linkSpacingMeters` (default 1.0) of edge length, choosing the
   lowest drop within each span; the spacing, not a per-island count, bounds
   the result, so a 60 m cliff edge gets about 60 starts and a 4 m rock top
   three or four. Each link is one Detour polygon in its start tile, so the
   generator fails the bake if any tile would exceed `MaxPolysPerTile` with
   its links added. Link radius `max(agentRadius, 0.5)`, area
   `NavMeshAreas.Ground` (water landing keeps the water area), flags
   `WalkablePolyFlags | DropLinkPolyFlag`, `dir = 0` (one way), `userId = 0`.

   Granularity for the walker: the corridor search routes the NPC over the
   island mesh to a link start and charges the walk plus the drop length, so
   it takes the start that minimises the whole route. With 1.0 m spacing and a
   0.5 m link radius the capture discs touch, so a body that reaches the edge
   anywhere along a linked stretch drops there; the NPC never walks more than
   0.5 m sideways to find a start. Sides of a ledge with no valid landing (a
   sheer face past `maxDropMeters`, an overhang) get no starts; the NPC crosses
   the ledge to a side that does.

   Cost of that granularity. Runtime: a link is one polygon, two vertices and
   two or three Detour links, about 100 bytes in the tile and in memory;
   floods never expand link polygons (flag filter below); a corridor search
   only expands link polygons adjacent to island polygons it already reached,
   and islands are small; the drop graph is one edge per link, and the BFS
   over it is memoised per island. 20 000 links on a 94 MB mesh add about
   2 MB and nothing measurable on the tick. Bake: each boundary sample costs
   up to six column queries and two collision raycasts, tens of microseconds;
   8354 islands at a guessed 10 m average perimeter are about 84 000 samples
   at `sampleStepMeters` 1.0, seconds on one core, run once per rebake. The
   bake step and the per-tile polygon budget are the only ceilings; finer than
   1.0 m spacing changes nothing a player can see because the discs already
   overlap. The generator prints link count, bytes added and bake seconds so
   the defaults can be checked on 4540, the largest mesh.
   Tall cliffs descend as a ladder. The slope under a high ledge is usually
   meshed as a chain of small shelf islands, and each shelf is itself an
   island the pass links to the next one down. Per sample the shortest valid
   drop wins, so where a shelf exists the ledge links to the shelf, not past
   it, and the route steps down shelf by shelf through the directed drop
   graph. Measured on 4542, Shunpike Dryad spawn (502.9, 34.4, 800.5), player
   at (533.7, 16.0, 787.0): the ledge is a 12-polygon island at y 34.8; below
   it the mesh has shelf islands at y 30.0 (4.4 m drop, 5 m out), 26.4
   (8.0 m, 2 m), 25.1, 23.8, 21.1, 18.7, 17.2 and 16.1, and the main mesh at
   16.6, 17.8 m under the ledge and 5 m out. The baked result is a ladder of
   hops of 1.3-4.4 m. `maxDropMeters` 20 is a safety net for a sheer face with
   nothing meshed between top and bottom, where one long drop beats a stranded
   mob; the shortest-drop rule keeps it from being used where a shelf exists.
6. **Rebuild tiles** with the full link list in `DtNavMeshCreateParams`
   (`offMeshConVerts/Rad/Dir/Areas/Flags/UserID/Count`); Detour stores each
   connection in the tile containing its start point. Write as today through
   `NavMeshFile.Write`; the file layout is unchanged (tile bytes already carry
   the connection records, `offMeshConCount` is already read by the index).
7. **Report** to the generator console: components, islands with at least one
   link, islands with none (enclosed plateaus, roofs), link count, drop height
   histogram. Nothing but `Navmesh.dat` is written under GameData.
8. **Spawn coverage check.** The generator also reads the playfield's
   `Spawns.json` and `Districts.json` (every `position`, snapped down 3 m onto
   the mesh) and lists each spawn point whose island has no link, with the
   island size and the nearest landing it rejected and why (over max drop,
   fall line blocked, no polygon below). Snapping tolerates the authored or
   live point sitting up to 1 m under the mesh surface (the 4542 Dryad stands
   0.4 m below its polygon on the collision floor). The pass itself is mesh-wide, so this
   is a fail-loud audit, not the thing that decides where links go: a
   spawn-bearing island without a link is either a content problem or a
   generator gap, and the report says which. `generate_navmeshes.cmd` exits
   non-zero when `--require-spawn-coverage` is passed and the list is not
   empty.

Config: `NavAgent.json` gains an optional `dropLinks` block
(`enabled`, `maxDropMeters`, `maxHorizontalMeters`, `sampleStepMeters`,
`linkSpacingMeters`) with the defaults above; `NavMeshBuildSettings` stays
schema version 1 and validates the ranges. Generated dungeons
(`DungeonNavMeshCache`, `NavMeshBaker.Bake(collision, settings)`) take the
same path; the pass is proportional to boundary length and runs on the thread
pool like the bake itself. Measure it on a five-floor team dungeon before
leaving it enabled there.

## Load side

### Islands keep working with connections

`NavMeshIslands.Build` currently returns null when any tile has off-mesh
connections, which would turn off the disconnected-island pre-check on every
outdoor playfield. Replace that with resolution:

- Walkable links are unioned exactly as today.
- For each tile with `offMeshConCount > 0`, read its connection records
  (`DtMeshDataReader` for those few tiles only; the allocation-free row pass
  stays for the rest). The start point lies in the same tile: resolve its
  polygon by 2D point-in-polygon with vertical tolerance `climb`. Queue the end
  point; after the row pass, read each landing tile (tile coordinates from the
  mesh origin and tile width) and resolve the landing polygon the same way.
  The generator placed both points on polygon surfaces, so this matches what
  Detour's own base/ext off-mesh linking finds.
- Produce a directed **drop graph** over island ids: `fromIsland -> (toIsland,
  startGlobalPoly, endGlobalPoly, dropLength)`.

`AreDisconnected(a, b)` becomes: same island, or `b`'s island is reachable from
`a`'s island over drop edges (memoised BFS; a few thousand edges at most).
`IslandCheckEnabled` stays true on meshes with links.

### Reach maps see one-way links

A `ReachMap` floods outward from the target along Detour links. From a ground
target, a one-way link is invisible (the ground polygon has no link into it).
From a ledge target, the flood would run down the link and flood the ground,
telling every ground mob it can reach a ledge camper it cannot route to. Link
polygons therefore carry their own flag bit (`DropLinkPolyFlag`), the route
filter includes it and the flood filter (`_distanceFilter`) excludes it, so
floods never cross links in either direction and all directional reasoning
lives in the drop graph below.
`NavMeshPathfinder.Reaches(map, start)` adds one step when the
walker's polygon is not in the flood: BFS from the walker's island over the
drop graph; for each landing polygon reached, if its tile is loaded and the
flood contains it, the answer is `Reachable`. `TryGetWalkDistance` returns the
landing cost plus the drop lengths crossed. Floods from a ledge target stay as
today: ground walkers remain `Unreachable`, which is the intended one-way
rule.

### Routes

`TryFindPath` needs no change to find the corridor: Detour follows the
connection polygon and `FindStraightPath` emits the hop as two consecutive
points, the start flagged `DT_STRAIGHTPATH_OFFMESH_CONNECTION`. Record the
hop count in `PathDiag` (outcome `Found`, new counter `drops`).

## Movement

`CharacterMotor.FollowPath` hands the waypoints to N3Lite's `CharMovement`
follower, which simulates the body the way an observing client does, with
surface and gravity. Walking from the edge sample toward the landing takes the
body off the ledge and down the slope or through the air to the landing
waypoint. First live check: a CIOG on 4311 cell 1767 (7.2 m drop, 1 m
horizontal) must arrive at the player without the stuck-warp fallback firing
(`get_npc_brain` path state, `diag_path` outcomes).

Contingency, only if the vehicle refuses to leave the edge: expose the hop flag
from `TryFindPath` (parallel flag list on the waypoint output) and let the
motor drive the two hop points as a direct descent segment with floor snap
off until the landing is reached.

Leash: a dropped NPC's walk home is `Disconnected` at plan time (its island is
not drop-reachable from the ground). `NpcBrain.ReturnHome` already asks
`CanWalkTo(Home)` before walking and returns false when no route exists, so the
caller's `WarpHome` snaps it home at once, the same reset retail mobs show.
No brain change was needed (`LedgeDropTests.ADroppedNpcWarpsHomeInsteadOfWalkingUp`).

## Fallback for islands the bake could not link: the direct drop attempt

Implemented 2026-11-28 in `NpcBrain` (`NpcAiRules.DropAttempt*`). When the reach check says unreachable and the
hated target stands at least 1 m lower, in the NPC's line of sight and within its leash range, the NPC gets one
attempt instead of "no chance": the brain reports the target reachable, `PlanRoute` returns the straight line to it,
and the body runs at the target off its edge. Each think the brain re-judges by what the body did:

- it now stands where the target is reachable by flood or drop graph: the attempt ends and the next route is a
  normal navmesh route (`ADropAttemptThatLandsSwitchesBackToTheNavmesh`);
- it is still moving (0.5 m since its last progress, across the ledge or down): the attempt continues, up to 10 s in
  all, so a long slide down shelves keeps going;
- it has not moved for 3 s, or the stuck detector fires: the attempt is given up, the target goes on a 30 s
  cooldown, and the existing no-chance handling takes over (switch target or leash; a mob that cannot walk home warps
  home). A stuck drop attempt is never warped along its line, which would teleport the NPC down to the target.

A target above the NPC, out of sight, past the leash range, not on the hate list, or judged by a flood that could not
be built is never a drop case.

Two engagement rules changed with it, both found live on the 4542 Weaver of Decay speck:

- A taunt makes the taunter the NPC's current target when it has none (`NpcBrain.AddThreat`, `SocialCall.Taunt`),
  so it is judged at the current target's engage range (the leash range) instead of the 30 m a quietly noticed enemy
  gets. A taunt from 38 m used to be put on the hate list and dropped again in the same think as "nobody engageable".
- Hostile item uses now check reach (`UseTargetRules.CheckHostileReach`, called from `ItemUseService`): the
  template's AttackRange when it names one, and line of sight always, as friendly uses, perk actions and nanos
  already did. An aggro tool could pull a mob through a cliff from any distance before. This covers the WROD tree-top specks on 4542 and the perched spawns without touching the bake;
the sealed terraces fail fast and leash.

## Out of scope, recorded

- **Perched spawns** (floor under the NPC but no polygon within 3 m): 2 of 404
  on 4311, 8 of 303 on 4310, mostly eroded edges under 1.5 m. Their start
  already resolves to the ground polygon within 8 m and they walk straight.
  Revisit only if live testing shows them stuck.
- **Enclosed islands** (no valid drop anywhere): listed by the generator
  report; they are content questions (roofs, sealed plateaus), not navigation.
- **Agent profile.** The live bake uses radius 0.25, height 0.5, climb 0.8.
  The climb was 0.3 until 2026-12-03 (team request #79), which is why outdoor
  meshes had 8-11 thousand islands. It now matches the movement body's step:
  N3Lite's `VehicleSim` sweeps a 0.4 m probe from 0.4 m above the last
  position, so the body steps up 0.8 m. Recast floors the climb to whole
  voxels: 5 x 0.15 = 0.75 m. `NpcNavigationTests` walks an NPC up Alappaa's
  tunnel staircase on the baked mesh.
- **Perch links from spawn data.** Not needed: islands are found from the mesh,
  so every ledge gets links whether or not a spawn stands on it today.

## Alternatives rejected

- Raising `agentMaxClimb` past the body's 0.8 m step, or `agentMaxSlope`:
  drops are 2.6-7.2 m; a climb or slope that connects them lets ground mobs
  climb cliffs.
- Bidirectional connections: simpler for the reach flood, but ground mobs
  would climb to ledge campers. The flood direction problem is solved in the
  island layer instead.
- Runtime drop search in the brain: the probe's ring search is exactly the
  per-NPC cost it would add to the tick; baked links are free at runtime.
- Moving spawn points to the ground: 60+ points per playfield are placed
  deliberately; retail mobs come down from them.
- Warping the NPC down to the player: visible popping; nothing to tune.

## Exploit review

No inventory, trade, loot, reward or persistence path is touched. Ledge
camping (a player on a ledge that ground mobs cannot reach) exists today and
is unchanged: links are one-way downward, and a flood from a ledge target
still denies ground walkers. A player pulling a ledge mob down and running
cannot gain anything the same mob on flat ground would not give. A mob that
drops and then leashes snaps home exactly as the existing stuck fallback does.

## Tests (ship with the change)

`AORebirth.World.Pathfinding.Tests`, synthetic scenes through
`NavMeshBaker.Bake(PlayfieldCollisionSet, settings)`:

- Plateau 6x6 m at y=5 with vertical walls on a 20x20 m floor: at least one
  link; `TryFindPath` top -> floor `Found` with a descending hop; floor -> top
  `Disconnected`; `IslandCheckEnabled` true; `Reaches` plateau walker vs floor
  target `Reachable`, floor walker vs plateau target `Unreachable`;
  `NavMeshFile.ToBytes` -> `FromBytes` keeps the links and island graph.
- Roof slab between ledge and landing: no link (fall line blocked).
- Plateau at 15 m: no link (over `maxDropMeters`).
- Two-step: plateau -> shelf -> floor: route and `Reaches` cross both hops.
- Packaged mesh, `Inconclusive` without private GameData: the three 4311
  spawns above route to a ground point near them after rebake.

`AORebirth/Server/ZoneEngine_New.Tests` (player path): NPC spawned on the
synthetic plateau through `SpawnService`, player on the floor hits it; the
brain reports a chance, announces a path whose last point is on the floor, and
reaches attack range within the follow budget. Player on the plateau, NPC on
the floor: no chase, no exception, grace expires and the NPC leashes. Run with
`AO_REBIRTH_GAMEDATA_PATH` set to the private GameData.

## Measured on the first rebakes (2026-11-28, defaults above)

| Playfield | Bake | Islands | Linked | Links | File | Load | Spawn points on linked islands | Still unlinked |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 4311 | 89 s | 10091 | 5670 | 55026 | 55.2 -> 60.0 MB | 0.6 s | 42 | 2 (a 65-poly mountain top at y 157, a 17-poly top) |
| 4310 | 81 s | 13160 | 7195 | 64406 | 55.6 -> 61.2 MB | 0.7 s | 9 | 0 |
| 4542 | 87 s | 9730 | 5762 | 45082 | 66.9 -> 70.8 MB | | 44 | 15 (a sealed 71-poly area at 1282,54,1119 holds 10 of them) |

Verified on the rebaked meshes with the probe: CIOG 1767, SNOW 1767, CIOG 1867 (4311), ATHL (4310) and the
Shunpike Dryad (4542, 18 m ladder) all route to the ground below and `Reaches` answers `Reachable` for a target
there. About 3% of links resolve to no polygon at load (`UnresolvedDropLinks`) and are ignored; the rest form the
island graph.

Detour detail found while baking: `CreateNavMeshData` budgets link slots only for connection ends inside the tile,
but the link to a landing in a neighbouring tile is allocated in the start tile too, and DotRecast indexes past the
table when the slots run out (4310 and 4311 crashed with the 5 m reach). The baker adds two spare slots per link to
the tile header; the serialized header carries them to the streamer.

## Rollout

1. Implement bake pass + settings + generator report; bake 4311 and 4310 into
   a scratch GameData copy; compare the probe's island counts before and after.
2. Load side (`NavMeshIslands`, `Reaches`, `AreDisconnected`, diag counters)
   with the tests above.
3. Live check on 4311 cells 1767/1867 and 4310 cell 2264 (CIOG, SNOW, ATHL),
   then the motor contingency decision.
4. Rebake every playfield (`Tools\generate_navmeshes.cmd --overwrite` against
   the private GameData; it needs `--config` pointing at `AORebirth\Config\NavAgent.json`
   because the private GameData has no Config folder). 4311, 4310 and 4542 are done. Every `Navmesh.dat` changes (55-94 MB each); this is a
   GameData-only content change for release purposes.
5. Record the decision in `docs/project/KNOWN_DECISIONS.md` when it ships.
