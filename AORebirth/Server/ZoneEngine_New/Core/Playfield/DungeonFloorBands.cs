namespace ZoneEngine_New.Core.Playfield;

using System;
using System.Collections.Generic;

using AORebirth.World.Collision;

using LostEden.Protocol.GameData;

/// <summary>
/// The storeys of a generated dungeon whose floors stand on top of each other (FloorHeight above 0). The generator
/// places floor d FloorHeight x d above the lowest one, so each floor owns one storey of height: from a quarter storey
/// below its rooms' level (a room template set a few metres lower still belongs to it) up to a quarter storey below the
/// next floor's (the tallest room, the Mothership hangar at 93 of 128, stays its own floor's). Floors are joined only by
/// lifts, which move their rider on the server (a warp), so a character's floor changes only when the server puts it
/// there. Built once with the dungeon's rooms; immutable.
/// </summary>
public sealed class DungeonFloorBands
{
    readonly float _base;
    readonly float _height;
    readonly int _lowest;
    readonly int _highest;

    DungeonFloorBands(float baseY, float height, int lowest, int highest)
    {
        _base = baseY;
        _height = height;
        _lowest = lowest;
        _highest = highest;
    }

    /// <summary>Floors stacked here.</summary>
    public int Count => _highest - _lowest + 1;

    /// <summary>
    /// The storeys of <paramref name="dungeon"/>'s rooms, each room on its <paramref name="generator"/> room's floor. Null
    /// when the floors do not stack (FloorHeight 0 lays them side by side) or there is only one.
    /// </summary>
    public static DungeonFloorBands? TryCreate(DungeonWorldLayout dungeon, AcgBuildingGenerator generator)
    {
        ArgumentNullException.ThrowIfNull(dungeon);
        ArgumentNullException.ThrowIfNull(generator);
        if (generator.Rooms is not { Count: > 0 } rooms)
            return null;

        var placed = new List<(int Floor, float MinY)>(dungeon.Rooms.Count);
        foreach (DungeonRoomBounds room in dungeon.Rooms)
        {
            if (room.Index >= 0 && room.Index < rooms.Count && rooms[room.Index] is { } source)
                placed.Add((source.Floor, room.Min.Y));
        }

        return FromRooms(generator.FloorHeight, placed);
    }

    /// <summary>
    /// Storeys <paramref name="floorHeight"/> apart from each room's floor and the bottom of its box. The lowest floor's
    /// level is the middle of the rooms' bottoms taken down to it, so one template set lower does not move it. Null with
    /// no stacking or fewer than two floors.
    /// </summary>
    internal static DungeonFloorBands? FromRooms(float floorHeight, IReadOnlyCollection<(int Floor, float MinY)> rooms)
    {
        ArgumentNullException.ThrowIfNull(rooms);
        if (floorHeight <= 0f || rooms.Count == 0)
            return null;

        int lowest = int.MaxValue, highest = int.MinValue;
        foreach ((int floor, _) in rooms)
        {
            lowest = Math.Min(lowest, floor);
            highest = Math.Max(highest, floor);
        }

        if (highest == lowest)
            return null;

        var bases = new List<float>(rooms.Count);
        foreach ((int floor, float minY) in rooms)
            bases.Add(minY - ((floor - lowest) * floorHeight));
        bases.Sort();
        return new DungeonFloorBands(bases[bases.Count / 2], floorHeight, lowest, highest);
    }

    /// <summary>The floor whose storey holds height <paramref name="y"/>; false below the lowest and above the highest.</summary>
    public bool TryGetFloor(float y, out int floor)
    {
        double storey = Math.Floor((y - _base + (_height / 4f)) / _height);
        floor = 0;
        if (double.IsNaN(storey) || storey < 0 || storey > _highest - _lowest)
            return false;

        floor = _lowest + (int)storey;
        return true;
    }

    /// <summary>Height <paramref name="y"/> lies in <paramref name="floor"/>'s storey.</summary>
    public bool Holds(int floor, float y) => TryGetFloor(y, out int at) && at == floor;
}
