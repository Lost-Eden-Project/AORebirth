namespace ZoneEngine_New.Core.NpcScripts;

using System.Collections.Generic;
using System.Linq;

using AORebirth.Interfaces.Persistence.Characters;

using Dapper;

using MySqlConnector;

using ZoneEngine_New.Core.Data;

/// <summary>
/// Reads the timed flags of NPCs. They are written only with the items that pay for them
/// (<see cref="InventoryMutationBatch.NpcFlag"/>).
/// </summary>
public interface INpcFlagStore
{
    /// <summary>The playfield's flags that end after <paramref name="nowUtcTicks"/>.</summary>
    IReadOnlyList<NpcFlagData> Load(int playfieldId, long nowUtcTicks);

    /// <summary>Every playfield's flags that end after <paramref name="nowUtcTicks"/>: a handful of rows.</summary>
    IReadOnlyList<NpcFlagData> LoadAll(long nowUtcTicks);
}

/// <summary><c>npc_script_state</c>.</summary>
public sealed class MySqlNpcFlagStore : INpcFlagStore
{
    readonly string _connectionString = MySqlConnectionSettings.GetRequiredConnectionString();

    public IReadOnlyList<NpcFlagData> Load(int playfieldId, long nowUtcTicks)
    {
        using var connection = new MySqlConnection(_connectionString);
        return connection.Query<NpcFlagData>(
            "SELECT PlayfieldId,NpcHash,Name,ExpiresAtUtcTicks FROM npc_script_state WHERE PlayfieldId=@playfieldId AND ExpiresAtUtcTicks>@nowUtcTicks",
            new { playfieldId, nowUtcTicks }).ToList();
    }

    public IReadOnlyList<NpcFlagData> LoadAll(long nowUtcTicks)
    {
        using var connection = new MySqlConnection(_connectionString);
        return connection.Query<NpcFlagData>(
            "SELECT PlayfieldId,NpcHash,Name,ExpiresAtUtcTicks FROM npc_script_state WHERE ExpiresAtUtcTicks>@nowUtcTicks",
            new { nowUtcTicks }).ToList();
    }
}
