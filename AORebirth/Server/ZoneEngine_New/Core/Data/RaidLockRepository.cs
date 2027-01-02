namespace ZoneEngine_New.Core.Data
{
    using System.Collections.Generic;
    using System.Linq;

    using Dapper;

    using MySqlConnector;

    /// <summary>
    /// One raid lock of a character (characterraidlocks): on <paramref name="PlayfieldId"/>, the playfield the raid's copy
    /// copies, it may only be in raid <paramref name="RaidId"/> until <paramref name="ExpiresAtUtcTicks"/>. Absolute, so
    /// logging out does not pause it.
    /// </summary>
    public sealed record RaidLockRecord(int PlayfieldId, int RaidId, long ExpiresAtUtcTicks);

    public interface IRaidLockRepository
    {
        IReadOnlyList<RaidLockRecord> GetForCharacter(int characterId);

        /// <summary>Replaces the character's stored raid locks with <paramref name="locks"/>.</summary>
        void Save(int characterId, IReadOnlyList<RaidLockRecord> locks);
    }

    /// <summary><c>characterraidlocks</c>.</summary>
    public sealed class MySqlRaidLockRepository : IRaidLockRepository
    {
        readonly string _connectionString = MySqlConnectionSettings.GetRequiredConnectionString();

        public IReadOnlyList<RaidLockRecord> GetForCharacter(int characterId)
        {
            if (characterId <= 0)
                return [];
            using var connection = new MySqlConnection(_connectionString);
            return connection.Query<RaidLockRecord>(
                "SELECT PlayfieldId,RaidId,ExpiresAtUtcTicks FROM characterraidlocks WHERE CharacterId=@characterId ORDER BY PlayfieldId",
                new { characterId }).ToList();
        }

        public void Save(int characterId, IReadOnlyList<RaidLockRecord> locks)
        {
            System.ArgumentOutOfRangeException.ThrowIfNegativeOrZero(characterId);
            System.ArgumentNullException.ThrowIfNull(locks);
            using var connection = new MySqlConnection(_connectionString);
            connection.Open();
            using MySqlTransaction transaction = connection.BeginTransaction();
            connection.Execute("DELETE FROM characterraidlocks WHERE CharacterId=@characterId", new { characterId }, transaction);
            foreach (RaidLockRecord held in locks)
                connection.Execute(
                    "INSERT INTO characterraidlocks (CharacterId,PlayfieldId,RaidId,ExpiresAtUtcTicks) VALUES (@characterId,@PlayfieldId,@RaidId,@ExpiresAtUtcTicks)",
                    new { characterId, held.PlayfieldId, held.RaidId, held.ExpiresAtUtcTicks }, transaction);
            transaction.Commit();
        }
    }
}
