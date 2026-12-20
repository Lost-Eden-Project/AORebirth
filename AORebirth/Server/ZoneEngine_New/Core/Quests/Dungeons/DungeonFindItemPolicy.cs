namespace ZoneEngine_New.Core.Quests.Dungeons;

/// <summary>Editable item references in the existing dungeon generation policy.</summary>
public sealed class DungeonFindItemPolicy
{
    public string[] ItemHashes { get; set; } = [];
    public int Quality { get; set; }
    public int QuestInstanceStat { get; set; }
    public uint? WorldFlags { get; set; }
    public int? WorldScalePercent { get; set; }
}

/// <summary>Existing item-catalog references for a mission tool and its world target.</summary>
public sealed class DungeonRepairMachinePolicy
{
    public DungeonFindItemPolicy? Source { get; set; }
    public DungeonFindItemPolicy? Target { get; set; }
}

/// <summary>Objective candidates resolved through the existing NPC catalog.</summary>
public sealed class DungeonNpcObjectivePolicy
{
    public string[] NpcHashes { get; set; } = [];
    public string[] FindPersonNpcHashes { get; set; } = [];
    public int? KillPersonScalePercent { get; set; }

    /// <summary>
    /// The boss a team mission whose objective is not an NPC (an item to find, return or repair) gets in its boss room;
    /// null or empty: <see cref="NpcHashes"/>, the Kill Person pool.
    /// </summary>
    public string[]? TeamBossNpcHashes { get; set; }

    /// <summary>That boss's size as a percent of its template's; null: <see cref="KillPersonScalePercent"/>.</summary>
    public int? TeamBossScalePercent { get; set; }
}
