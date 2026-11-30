namespace ZoneEngine_New.Core.Quests.Dungeons;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

using AORebirth.Core.GameData;
using AORebirth.DungeonGenerator;
using AORebirth.World.Collision;
using LostEden.Protocol.GameData;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;

/// <summary>
/// A place a chest can stand: a style district spawn point in an eligible room that nothing else uses, or a site pool
/// spot (<paramref name="FromPool"/>: the chest stands exactly there, at <paramref name="HeadingDegrees"/> when the spot has one,
/// drawn as <paramref name="Template"/> when the pool rolled one).
/// </summary>
public sealed record MissionChestSite(int RoomIndex, AORebirth.Core.Vector.Vector3 Position, int? HeadingDegrees = null, bool FromPool = false,
    int? Template = null);

/// <summary>
/// Chest placement on the style's authored district spawn points. The points are on the floor and reachable by
/// construction, the same way the NPC population is placed, so no geometry probing is needed. Everything here is a
/// pure function of the layout seed, so a rebuilt dungeon puts its chests back where they were.
/// </summary>
public static class MissionChestPlacement
{
    /// <summary>Rooms a chest may stand in: not the entrance, start, main hall or a floor-transition room, and not a room the chest block excludes by name.</summary>
    public static HashSet<int> EligibleRooms(DungeonWorldLayout dungeon, DungeonLayout layout, string gameDataRoot, DungeonChestBlock chests)
    {
        ArgumentNullException.ThrowIfNull(dungeon);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(chests);
        StyleRoomSet styles = StyleRoomSet.Load(gameDataRoot, layout.Generator.TemplatePlayfield);
        var shapes = new Dictionary<int, RoomShape>();
        foreach (RoomShape shape in styles.All)
            shapes[shape.RoomId] = shape;
        var transitions = new HashSet<int>();
        foreach (var link in layout.FloorTransitions)
        {
            transitions.Add(link.From.RoomIndex);
            transitions.Add(link.To.RoomIndex);
        }
        string[] excluded = chests.ExcludedRooms ?? [];
        var eligible = new HashSet<int>();
        foreach (DungeonRoomPlacement placed in dungeon.Placements)
        {
            if (!shapes.TryGetValue(placed.Template.InstanceId, out RoomShape? shape)
                || shape.Role is RoomRole.Entrance or RoomRole.Start || styles.IsMainHall(shape) || transitions.Contains(placed.Index))
                continue;
            if (excluded.Any(part => shape.Name.Contains(part, StringComparison.OrdinalIgnoreCase)))
                continue;
            eligible.Add(placed.Index);
        }
        return eligible;
    }

    /// <summary>
    /// Picks the chests' sites: the chest block's count from the number of eligible rooms, spread one per room before any
    /// room gets a second, in the seeded <paramref name="random"/>'s order.
    /// </summary>
    public static IReadOnlyList<MissionChestSite> Plan(IReadOnlyList<MissionChestSite> sites, DungeonChestBlock chests, Random random)
    {
        ArgumentNullException.ThrowIfNull(sites);
        ArgumentNullException.ThrowIfNull(chests);
        ArgumentNullException.ThrowIfNull(random);
        var byRoom = new List<List<MissionChestSite>>();
        var roomOrder = new Dictionary<int, List<MissionChestSite>>();
        foreach (MissionChestSite site in sites)
        {
            if (!roomOrder.TryGetValue(site.RoomIndex, out List<MissionChestSite>? room))
            {
                room = [];
                roomOrder[site.RoomIndex] = room;
                byRoom.Add(room);
            }
            room.Add(site);
        }
        var result = new List<MissionChestSite>();
        int wanted = chests.RollCount(byRoom.Count, random);
        if (wanted <= 0 || byRoom.Count == 0)
            return result;
        random.Shuffle(CollectionsMarshal.AsSpan(byRoom));
        foreach (List<MissionChestSite> room in byRoom)
            random.Shuffle(CollectionsMarshal.AsSpan(room));
        for (int pass = 0; result.Count < wanted; pass++)
        {
            bool any = false;
            foreach (List<MissionChestSite> room in byRoom)
            {
                if (pass >= room.Count)
                    continue;
                result.Add(room[pass]);
                any = true;
                if (result.Count >= wanted)
                    break;
            }
            if (!any)
                break;
        }
        return result;
    }

    /// <summary>
    /// The chest dynel's collision sphere from its spawn definition's template, mesh and scale. A template drawn as a CAT
    /// body (CATMesh, no Mesh: the Mothership cocoon 10000002) is sized as the client sizes a character, CharRadius * Scale
    /// / 100, with the CharRadius the MonsterData records give that body; the sphere stands on the floor.
    /// </summary>
    public static bool TryGetChestSphere(IGameData gameData, IItemTemplateCatalog templates,
        ChestSpawnDefinition appearance, out CollisionSphereData sphere)
    {
        ArgumentNullException.ThrowIfNull(appearance);
        sphere = null!;
        appearance.Validate();
        uint rawId = appearance.Stats.Single(stat => stat.StatId == (int)CharacterStat.StaticInstance).Value;
        if (rawId == 0 || rawId > int.MaxValue || !templates.TryGet((int)rawId, out ItemTemplate template))
            return false;
        int Stat(CharacterStat stat, int fallback)
        {
            ChestSpawnStat? placed = appearance.Stats.FirstOrDefault(value => value.StatId == (int)stat);
            return placed != null ? unchecked((int)placed.Value)
                : template.Stats.TryGetValue(stat, out int value) ? value : fallback;
        }
        int mesh = Stat(CharacterStat.Mesh, 0);
        int scale = Stat(CharacterStat.Scale, 100);
        if (!gameData.TryGetDynelCollisionSphere((int)rawId, mesh, scale, out float radius, out float centerY))
        {
            int catMesh = Stat(CharacterStat.CATMesh, 0);
            if (mesh > 0 || catMesh <= 0 || !gameData.TryGetCatMeshCharRadius(catMesh, out int charRadius))
                return false;
            radius = charRadius * Math.Max(1, scale) / 100f;
            centerY = radius;
        }
        if (!float.IsFinite(radius) || !float.IsFinite(centerY) || radius <= 0 || centerY <= 0)
            return false;
        sphere = new CollisionSphereData { Radius = radius, CenterY = centerY };
        return true;
    }
}
