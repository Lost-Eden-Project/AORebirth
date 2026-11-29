namespace ZoneEngine_New.Core.Quests.Dungeons;

using System;
using System.Collections.Generic;

/// <summary>A dungeon quest's objective kind, as stored in its frozen parameters (MissionType).</summary>
internal enum MissionRollType { Unknown = -1, KillPerson = 0, FindPerson = 1, FindItem = 2, RepairMachine = 3, FindItemReturn = 4 }

/// <summary>One DungeonGeneration.json MissionTypes row: the journal action and icon for an objective kind.</summary>
public sealed class DungeonMissionTypeRow
{
    public string Type { get; set; } = string.Empty;
    public int Icon { get; set; }
    public int Action { get; set; }
}

/// <summary>
/// The journal action and icon per dungeon objective kind, from DungeonGeneration.json MissionTypes. Set by
/// <see cref="DungeonLayoutGenerator"/> when the policy loads or reloads; the journal is static, so the rows are swapped
/// whole and a reader on a tick sees the old rows or the new ones.
/// </summary>
internal static class DungeonMissionTypes
{
    static volatile Dictionary<MissionRollType, DungeonMissionTypeRow> _rows = new();

    /// <summary>The rows <paramref name="rows"/> names, by objective kind; nothing is swapped in.</summary>
    internal static Dictionary<MissionRollType, DungeonMissionTypeRow> Parse(IEnumerable<DungeonMissionTypeRow> rows)
    {
        var parsed = new Dictionary<MissionRollType, DungeonMissionTypeRow>();
        foreach (DungeonMissionTypeRow row in rows)
            if (row != null && Enum.TryParse(row.Type, ignoreCase: true, out MissionRollType type) && type != MissionRollType.Unknown)
                parsed[type] = row;
        return parsed;
    }

    /// <summary>True when <paramref name="rows"/> names all five objective kinds.</summary>
    internal static bool IsComplete(IReadOnlyDictionary<MissionRollType, DungeonMissionTypeRow> rows) => rows.Count == 5;

    internal static void Configure(Dictionary<MissionRollType, DungeonMissionTypeRow> rows) => _rows = rows;

    internal static int Icon(MissionRollType type) => _rows.TryGetValue(type, out DungeonMissionTypeRow? row) ? row.Icon : 0;

    internal static int Action(MissionRollType type) => _rows.TryGetValue(type, out DungeonMissionTypeRow? row) ? row.Action : 0;
}
