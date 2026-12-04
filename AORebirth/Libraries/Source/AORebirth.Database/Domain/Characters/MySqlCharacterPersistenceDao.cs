namespace AORebirth.Database.Domain.Characters
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Globalization;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using AORebirth.Interfaces.Persistence.Characters;
#if AOREBIRTH_ZONE_NEW
    using LostEden.Protocol.GameData;
#else
    using SmokeLounge.AOtomation.Messaging.GameData;
#endif

    /// <summary>Storage for full NewEngine hydration and its existing atomic save boundaries.</summary>
    public sealed partial class MySqlCharacterPersistenceDao : ICharacterPersistenceDao
    {
        private readonly Func<IDbConnection> connectionFactory;
        private readonly IDbConnection callerConnection;
        private readonly IDbTransaction callerTransaction;

        public MySqlCharacterPersistenceDao(Func<IDbConnection> connectionFactory)
        {
            this.connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        }

        public MySqlCharacterPersistenceDao(IDbConnection connection, IDbTransaction transaction)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            if (transaction == null) throw new ArgumentNullException(nameof(transaction));
            if (connection.State != ConnectionState.Open || !ReferenceEquals(transaction.Connection, connection))
                throw new ArgumentException("An open connection and its active transaction are required.");
            callerConnection = connection;
            callerTransaction = transaction;
        }

        private T Read<T>(Func<IDbConnection, T> action, bool committedWrite = false)
        {
            if (callerConnection != null) return action(callerConnection);
            IDbConnection connection = null;
            Exception failure = null;
            try
            {
                connection = connectionFactory() ?? throw new InvalidOperationException("Connection factory returned null.");
                if (connection.State != ConnectionState.Open) connection.Open();
                return action(connection);
            }
            catch (Exception exception) { failure = exception; throw; }
            finally { DisposePreserving(connection, failure, committedWrite); }
        }

        /// <summary>Attempts a transaction gets before an InnoDB deadlock (ER_LOCK_DEADLOCK, 1213) reaches the caller.</summary>
        public const int DeadlockAttempts = 3;
        private const int DeadlockRetryPauseMilliseconds = 25;
        private static long deadlockRetries;

        /// <summary>Transactions re-run here after InnoDB chose them as a deadlock victim, since the process started.</summary>
        public static long DeadlockRetries => Interlocked.Read(ref deadlockRetries);

        /// <summary>
        /// ER_LOCK_DEADLOCK: InnoDB rolled the whole transaction back before anything was committed and asks for it to
        /// be restarted. A hard flush (mission accept, trade) has no retry of its own, and the lane's retry waits a
        /// second and logs an error; a restart here keeps a rare deadlock invisible to the player.
        /// </summary>
        internal static bool IsDeadlock(Exception exception) => exception is MySqlConnector.MySqlException { Number: 1213 };

        private T Transaction<T>(Func<IDbConnection, IDbTransaction, T> action,
            IsolationLevel isolation = IsolationLevel.Unspecified)
        {
            if (callerTransaction != null)
            {
                if (isolation != IsolationLevel.Unspecified && callerTransaction.IsolationLevel != isolation)
                    throw new InvalidOperationException("The caller transaction does not provide the required isolation level.");
                return action(callerConnection, callerTransaction);
            }
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return OwnTransaction(action, isolation);
                }
                catch (Exception exception) when (attempt < DeadlockAttempts && IsDeadlock(exception))
                {
                    // Only a failure before COMMIT surfaces as the raw MySqlException: a commit failure is wrapped as
                    // outcome-unknown below and is never retried here.
                    Interlocked.Increment(ref deadlockRetries);
                    Thread.Sleep(DeadlockRetryPauseMilliseconds * attempt);
                }
            }
        }

        private T OwnTransaction<T>(Func<IDbConnection, IDbTransaction, T> action, IsolationLevel isolation)
        {
            return Read(connection =>
            {
                IDbTransaction transaction = null;
                Exception failure = null;
                bool commitAttempted = false;
                try
                {
                    transaction = isolation == IsolationLevel.Unspecified
                        ? connection.BeginTransaction() : connection.BeginTransaction(isolation);
                    T result = action(connection, transaction);
                    commitAttempted = true;
                    try { transaction.Commit(); }
                    catch (Exception exception) { throw new CharacterPersistenceCommitOutcomeUnknownException(exception); }
                    return result;
                }
                catch (Exception exception)
                {
                    failure = exception;
                    // After COMMIT is sent a rollback cannot establish whether the write persisted.
                    if (!commitAttempted && transaction != null)
                    {
                        try { transaction.Rollback(); }
                        catch (Exception rollback) { exception.Data["CharacterPersistence.RollbackFailure"] = rollback; }
                        // ER_DUP_ENTRY before COMMIT: the rows contradict what the caller believes is stored. A deadlock
                        // or timeout is retryable; this is not, and is reported as such so the caller stops retrying.
                        if (exception is MySqlConnector.MySqlException { Number: 1062 })
                            throw new CharacterPersistenceStateConflictException(exception);
                    }
                    throw;
                }
                finally { DisposePreserving(transaction, failure, commitAttempted); }
            }, committedWrite: true);
        }

        private static void DisposePreserving(IDisposable resource, Exception failure, bool commitAttempted = false)
        {
            if (resource == null) return;
            try { resource.Dispose(); }
            catch (Exception exception)
            {
                if (failure == null)
                {
                    // A cleanup failure after success must not become a safely retryable write failure.
                    if (commitAttempted) throw new CharacterPersistenceCommitOutcomeUnknownException(exception);
                    throw;
                }
                failure.Data["CharacterPersistence.DisposeFailure." + resource.GetType().Name] = exception;
            }
        }

        private static IDbCommand Command(IDbConnection connection, IDbTransaction transaction,
            string sql, params object[] parameters)
        {
            IDbCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            for (int i = 0; i < parameters.Length; i += 2)
            {
                IDbDataParameter parameter = command.CreateParameter();
                parameter.ParameterName = (string)parameters[i];
                parameter.Value = parameters[i + 1] ?? DBNull.Value;
                command.Parameters.Add(parameter);
            }
            return command;
        }

        private static int Execute(IDbConnection connection, IDbTransaction transaction,
            string sql, params object[] parameters)
        {
            using (IDbCommand command = Command(connection, transaction, sql, parameters))
                return command.ExecuteNonQuery();
        }

        private IList<T> Query<T>(string sql, Func<IDataRecord, T> map, params object[] parameters)
        {
            return Read<IList<T>>(connection =>
            {
                var rows = new List<T>();
                using (IDbCommand command = Command(connection, callerTransaction, sql, parameters))
                using (IDataReader reader = command.ExecuteReader())
                    while (reader.Read()) rows.Add(map(reader));
                return rows;
            });
        }

        public CharacterStateData LoadCharacter(int characterId)
        {
            if (characterId <= 0) return null;
            var rows = Query("SELECT c.Id,c.Name,c.FirstName,c.LastName,c.Playfield,c.X,c.Y,c.Z,"
                + "c.HeadingW,c.HeadingX,c.HeadingY,c.HeadingZ,COALESCE(l.AccountFlags,0),"
                + "(SELECT GROUP_CONCAT(r.Role ORDER BY r.Role SEPARATOR ',') FROM account_gm_roles r WHERE r.AccountId=l.Id) "
                + "FROM characters c LEFT JOIN login l ON l.Username=c.Username WHERE c.Id=@Id LIMIT 1",
                r => new CharacterStateData
                {
                    Id = r.GetInt32(0), Name = r.IsDBNull(1) ? null : r.GetString(1),
                    FirstName = r.IsDBNull(2) ? null : r.GetString(2), LastName = r.IsDBNull(3) ? null : r.GetString(3),
                    Playfield = r.GetInt32(4), X = r.GetFloat(5), Y = r.GetFloat(6), Z = r.GetFloat(7),
                    HeadingW = r.GetFloat(8), HeadingX = r.GetFloat(9), HeadingY = r.GetFloat(10), HeadingZ = r.GetFloat(11),
                    AccountFlags = r.GetInt32(12), Roles = r.IsDBNull(13) ? null : r.GetString(13)
                }, "@Id", characterId);
            return rows.Count == 0 ? null : rows[0];
        }

        public IList<CharacterStatData> LoadStats(int characterId)
        {
            if (characterId <= 0) return new List<CharacterStatData>();
            return Query("SELECT StatId,StatValue FROM stats WHERE Type=@Type AND Instance=@Instance",
                r => new CharacterStatData { StatId = r.GetInt32(0), StatValue = r.GetInt32(1) },
                "@Type", (int)IdentityType.SimpleChar, "@Instance", characterId);
        }

        public IDictionary<int, string> LoadItemNames()
        {
            var result = new Dictionary<int, string>();
            foreach (var row in Query("SELECT Id,Name FROM itemnames", r =>
                new KeyValuePair<int, string>(r.GetInt32(0), r.IsDBNull(1) ? string.Empty : r.GetString(1))))
                result[row.Key] = row.Value;
            return result;
        }

        public IList<int> LoadUploadedNanos(int characterId)
        {
            if (characterId <= 0) return new List<int>();
            return Query("SELECT NanoId FROM charactersuploadednanos WHERE CharacterId=@Id", r => r.GetInt32(0), "@Id", characterId);
        }

        public IList<int> LoadTrainedPerks(int characterId)
        {
            if (characterId <= 0) return new List<int>();
            return Query("SELECT DISTINCT PacketId FROM charactersperks WHERE CharacterId=@Id ORDER BY PacketId", r => r.GetInt32(0), "@Id", characterId);
        }

        public void SaveTrainedPerks(int characterId, IList<int> perkIds)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            if (perkIds == null) throw new ArgumentNullException(nameof(perkIds));
            if (perkIds.Any(id => id <= 0) || perkIds.Distinct().Count() != perkIds.Count)
                throw new ArgumentException("Invalid or duplicate perk id.", nameof(perkIds));
            Transaction((c, t) =>
            {
                Execute(c, t, "DELETE FROM charactersperks WHERE CharacterId=@Id", "@Id", characterId);
                foreach (int perkId in perkIds)
                    Execute(c, t, "INSERT INTO charactersperks (CharacterId,PacketId) VALUES (@Id,@Perk)", "@Id", characterId, "@Perk", perkId);
                return 0;
            });
        }

        public void SaveTrainedPerkChanges(int characterId, IList<int> trained, IList<int> removed)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            if (trained == null) throw new ArgumentNullException(nameof(trained));
            if (removed == null) throw new ArgumentNullException(nameof(removed));
            if (trained.Any(id => id <= 0) || trained.Distinct().Count() != trained.Count)
                throw new ArgumentException("Invalid or duplicate perk id.", nameof(trained));
            if (removed.Any(id => id <= 0) || removed.Intersect(trained).Any())
                throw new ArgumentException("Invalid removed perk id, or one that is also trained.", nameof(removed));
            if (trained.Count == 0 && removed.Count == 0) return;
            Transaction((c, t) =>
            {
                foreach (int perkId in removed.Distinct())
                    Execute(c, t, "DELETE FROM charactersperks WHERE CharacterId=@Id AND PacketId=@Perk", "@Id", characterId, "@Perk", perkId);
                // The table has no unique key on the pair: lock the character's rows and insert only what is missing.
                var stored = new HashSet<int>();
                using (IDbCommand command = Command(c, t, "SELECT PacketId FROM charactersperks WHERE CharacterId=@Id FOR UPDATE", "@Id", characterId))
                using (IDataReader reader = command.ExecuteReader())
                    while (reader.Read()) stored.Add(reader.GetInt32(0));
                foreach (int perkId in trained)
                    if (!stored.Contains(perkId))
                        Execute(c, t, "INSERT INTO charactersperks (CharacterId,PacketId) VALUES (@Id,@Perk)", "@Id", characterId, "@Perk", perkId);
                return 0;
            });
        }

        public IList<PersistedPerkLockData> LoadPerkLocks(int characterId)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            return Query("SELECT PerkId,ExpiresAtUtcTicks FROM characterperklocks WHERE CharacterId=@Id ORDER BY PerkId",
                r => new PersistedPerkLockData { PerkId = r.GetInt32(0), ExpiresAtUtcTicks = r.GetInt64(1) }, "@Id", characterId);
        }

        public void SavePerkLocks(int characterId, IList<PersistedPerkLockData> perkLocks)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            if (perkLocks == null) throw new ArgumentNullException(nameof(perkLocks));
            if (perkLocks.Any(l => l.PerkId <= 0 || l.ExpiresAtUtcTicks <= 0)
                || perkLocks.Select(l => l.PerkId).Distinct().Count() != perkLocks.Count)
                throw new ArgumentException("Invalid or duplicate perk lock.", nameof(perkLocks));
            Transaction((c, t) =>
            {
                Execute(c, t, "DELETE FROM characterperklocks WHERE CharacterId=@Id", "@Id", characterId);
                foreach (var perkLock in perkLocks)
                    Execute(c, t, "INSERT INTO characterperklocks (CharacterId,PerkId,ExpiresAtUtcTicks) VALUES (@Id,@Perk,@Expiry)",
                        "@Id", characterId, "@Perk", perkLock.PerkId, "@Expiry", perkLock.ExpiresAtUtcTicks);
                return 0;
            });
        }

        public IList<PersistedNanoLineLockData> LoadNanoLineLocks(int characterId)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            return Query("SELECT NanoStrain,ExpiresAtUtcTicks FROM characternanolinelocks WHERE CharacterId=@Id ORDER BY NanoStrain",
                r => new PersistedNanoLineLockData { NanoStrain = r.GetInt32(0), ExpiresAtUtcTicks = r.GetInt64(1) }, "@Id", characterId);
        }

        public void SaveNanoLineLocks(int characterId, IList<PersistedNanoLineLockData> nanoLineLocks)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            if (nanoLineLocks == null) throw new ArgumentNullException(nameof(nanoLineLocks));
            if (nanoLineLocks.Any(l => l.NanoStrain <= 0 || l.ExpiresAtUtcTicks <= 0)
                || nanoLineLocks.Select(l => l.NanoStrain).Distinct().Count() != nanoLineLocks.Count)
                throw new ArgumentException("Invalid or duplicate nano line lock.", nameof(nanoLineLocks));
            Transaction((c, t) =>
            {
                Execute(c, t, "DELETE FROM characternanolinelocks WHERE CharacterId=@Id", "@Id", characterId);
                foreach (var lineLock in nanoLineLocks)
                    Execute(c, t, "INSERT INTO characternanolinelocks (CharacterId,NanoStrain,ExpiresAtUtcTicks) VALUES (@Id,@Strain,@Expiry)",
                        "@Id", characterId, "@Strain", lineLock.NanoStrain, "@Expiry", lineLock.ExpiresAtUtcTicks);
                return 0;
            });
        }

        public IList<PersistedPetNameData> LoadPetNames(int characterId)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            return Query("SELECT PetType,Name FROM characterpetnames WHERE CharacterId=@Id ORDER BY PetType",
                r => new PersistedPetNameData { PetType = r.GetInt32(0), Name = r.GetString(1) }, "@Id", characterId);
        }

        public void SavePetNames(int characterId, IList<PersistedPetNameData> petNames)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            if (petNames == null) throw new ArgumentNullException(nameof(petNames));
            if (petNames.Any(n => string.IsNullOrEmpty(n.Name) || n.Name.Length > 32)
                || petNames.Select(n => n.PetType).Distinct().Count() != petNames.Count)
                throw new ArgumentException("Invalid or duplicate pet name.", nameof(petNames));
            Transaction((c, t) =>
            {
                Execute(c, t, "DELETE FROM characterpetnames WHERE CharacterId=@Id", "@Id", characterId);
                foreach (var petName in petNames)
                    Execute(c, t, "INSERT INTO characterpetnames (CharacterId,PetType,Name) VALUES (@Id,@Type,@Name)",
                        "@Id", characterId, "@Type", petName.PetType, "@Name", petName.Name);
                return 0;
            });
        }

        public IList<PersistedBagNameData> LoadBagNames(int characterId)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            return Query("SELECT BagInstanceId,Name FROM characterbagnames WHERE CharacterId=@Id ORDER BY BagInstanceId",
                r => new PersistedBagNameData { BagInstanceId = r.GetInt32(0), Name = r.GetString(1) }, "@Id", characterId);
        }

        public void SaveBagNames(int characterId, IList<PersistedBagNameData> bagNames)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            if (bagNames == null) throw new ArgumentNullException(nameof(bagNames));
            if (bagNames.Any(n => n.BagInstanceId <= 0 || string.IsNullOrEmpty(n.Name) || n.Name.Length > 32)
                || bagNames.Select(n => n.BagInstanceId).Distinct().Count() != bagNames.Count)
                throw new ArgumentException("Invalid or duplicate bag name.", nameof(bagNames));
            Transaction((c, t) =>
            {
                Execute(c, t, "DELETE FROM characterbagnames WHERE CharacterId=@Id", "@Id", characterId);
                foreach (var bagName in bagNames)
                    Execute(c, t, "INSERT INTO characterbagnames (CharacterId,BagInstanceId,Name) VALUES (@Id,@Bag,@Name)",
                        "@Id", characterId, "@Bag", bagName.BagInstanceId, "@Name", bagName.Name);
                return 0;
            });
        }

        public IList<PersistedResearchData> LoadResearch(int characterId)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            return Query("SELECT ResearchId,RemainingXp FROM characterresearch WHERE CharacterId=@Id ORDER BY ResearchId",
                r => new PersistedResearchData { ResearchId = r.GetInt32(0), RemainingXp = r.GetInt32(1) }, "@Id", characterId);
        }

        public void SaveResearch(int characterId, IList<PersistedResearchData> research)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            if (research == null) throw new ArgumentNullException(nameof(research));
            if (research.Any(r => r.ResearchId <= 0 || r.RemainingXp <= 0)
                || research.Select(r => r.ResearchId).Distinct().Count() != research.Count)
                throw new ArgumentException("Invalid or duplicate research progress.", nameof(research));
            Transaction((c, t) =>
            {
                Execute(c, t, "DELETE FROM characterresearch WHERE CharacterId=@Id", "@Id", characterId);
                foreach (var row in research)
                    Execute(c, t, "INSERT INTO characterresearch (CharacterId,ResearchId,RemainingXp) VALUES (@Id,@Research,@Remaining)",
                        "@Id", characterId, "@Research", row.ResearchId, "@Remaining", row.RemainingXp);
                return 0;
            });
        }

        public void SaveResearchChanges(int characterId, IList<PersistedResearchData> research, IList<int> removedResearchIds)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            if (research == null) throw new ArgumentNullException(nameof(research));
            if (removedResearchIds == null) throw new ArgumentNullException(nameof(removedResearchIds));
            if (research.Any(r => r.ResearchId <= 0 || r.RemainingXp <= 0)
                || research.Select(r => r.ResearchId).Distinct().Count() != research.Count)
                throw new ArgumentException("Invalid or duplicate research progress.", nameof(research));
            if (removedResearchIds.Any(id => id <= 0) || removedResearchIds.Intersect(research.Select(r => r.ResearchId)).Any())
                throw new ArgumentException("Invalid removed research id, or one that is also in progress.", nameof(removedResearchIds));
            if (research.Count == 0 && removedResearchIds.Count == 0) return;
            Transaction((c, t) =>
            {
                foreach (int researchId in removedResearchIds.Distinct())
                    Execute(c, t, "DELETE FROM characterresearch WHERE CharacterId=@Id AND ResearchId=@Research",
                        "@Id", characterId, "@Research", researchId);
                foreach (var row in research)
                    Execute(c, t, "INSERT INTO characterresearch (CharacterId,ResearchId,RemainingXp) VALUES (@Id,@Research,@Remaining) "
                        + "ON DUPLICATE KEY UPDATE RemainingXp=VALUES(RemainingXp)",
                        "@Id", characterId, "@Research", row.ResearchId, "@Remaining", row.RemainingXp);
                return 0;
            });
        }

        public void SaveLocation(CharacterStateData character, int online)
        {
            ValidateCharacter(character);
            Transaction((c, t) => { WriteLocation(c, t, character, online); return 0; });
        }

        public void SaveSnapshot(CharacterStateData character, int online, IList<CharacterStatData> stats)
        {
            ValidateCharacter(character);
            if (stats == null) throw new ArgumentNullException(nameof(stats));
            Transaction((c, t) => { WriteLocation(c, t, character, online); WriteStats(c, t, character.Id, stats); return 0; });
        }

        private static void ValidateCharacter(CharacterStateData character)
        {
            if (character == null) throw new ArgumentNullException(nameof(character));
            if (character.Id <= 0 || character.Playfield <= 0) throw new ArgumentOutOfRangeException(nameof(character));
        }

        private static void WriteLocation(IDbConnection c, IDbTransaction t, CharacterStateData v, int online)
        {
            if (Execute(c, t, "UPDATE characters SET Playfield=@Playfield,X=@X,Y=@Y,Z=@Z,"
                + "HeadingW=@W,HeadingX=@HX,HeadingY=@HY,HeadingZ=@HZ,Online=@Online WHERE Id=@Id",
                "@Playfield", v.Playfield, "@X", v.X, "@Y", v.Y, "@Z", v.Z,
                "@W", v.HeadingW, "@HX", v.HeadingX, "@HY", v.HeadingY, "@HZ", v.HeadingZ,
                "@Online", online, "@Id", v.Id) != 1)
                throw new InvalidOperationException("Character row is missing during snapshot persistence.");
        }

        public void SaveStats(int characterId, IList<CharacterStatData> stats)
        {
            if (stats == null) throw new ArgumentNullException(nameof(stats));
            if (characterId <= 0 || stats.Count == 0) return;
            Transaction((c, t) => { WriteStats(c, t, characterId, stats); return 0; });
        }

        public bool SaveOnlineCheckpoint(int characterId, CharacterStateData location, IList<CharacterStatData> stats)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            if (stats == null) throw new ArgumentNullException(nameof(stats));
            if (location != null)
            {
                ValidateCharacter(location);
                if (location.Id != characterId) throw new ArgumentException("Checkpoint location belongs to another character.", nameof(location));
            }
            if (location == null && stats.Count == 0) return true;

            return Transaction((c, t) =>
            {
                object online;
                using (var command = Command(c, t, "SELECT Online FROM characters WHERE Id=@Id FOR UPDATE", "@Id", characterId))
                    online = command.ExecuteScalar();
                if (online == null) throw new InvalidOperationException("Character row is missing during checkpoint persistence.");
                if (online == DBNull.Value || Convert.ToInt32(online, CultureInfo.InvariantCulture) == 0) return false;

                if (location != null)
                    Execute(c, t, "UPDATE characters SET Playfield=@Playfield,X=@X,Y=@Y,Z=@Z,"
                        + "HeadingW=@W,HeadingX=@HX,HeadingY=@HY,HeadingZ=@HZ WHERE Id=@Id",
                        "@Playfield", location.Playfield, "@X", location.X, "@Y", location.Y, "@Z", location.Z,
                        "@W", location.HeadingW, "@HX", location.HeadingX, "@HY", location.HeadingY, "@HZ", location.HeadingZ,
                        "@Id", characterId);
                WriteStats(c, t, characterId, stats);
                return true;
            });
        }

        // Well under MySQL's 65535 placeholder limit while keeping each statement a single round trip.
        private const int StatRowsPerStatement = 256;

        /// <summary>
        /// Writes a character's stats as UPDATEs of the rows it already has and INSERTs of only the new ones. A
        /// multi-row INSERT ... ON DUPLICATE KEY UPDATE that hits existing rows leaves next-key locks at the end of
        /// the auto-increment primary index, so two characters saving at the same moment deadlocked each other even
        /// though they touch different rows (seen live: ~1,400 deadlocks in 10 hours, all in this path). Updating
        /// through the unique (Type,Instance,StatId) key locks only the character's own records.
        /// </summary>
        private static void WriteStats(IDbConnection c, IDbTransaction t, int characterId, IList<CharacterStatData> stats)
        {
            if (stats.Count == 0) return;

            // Last value wins for a stat listed twice, as the single ON DUPLICATE KEY UPDATE statement did.
            var values = new Dictionary<int, int>(stats.Count);
            foreach (CharacterStatData stat in stats) values[stat.StatId] = stat.StatValue;

            // A consistent (non-locking) read: it takes no gap locks. A checkpoint already serializes a character's
            // writers on its characters row; any other racing insert of the same stat is absorbed by the ON DUPLICATE
            // KEY UPDATE on the (rare) insert path below.
            var existing = new HashSet<int>();
            using (IDbCommand command = Command(c, t, "SELECT StatId FROM stats WHERE Type=@Type AND Instance=@Instance",
                "@Type", (int)IdentityType.SimpleChar, "@Instance", characterId))
            using (IDataReader reader = command.ExecuteReader())
                while (reader.Read()) existing.Add(reader.GetInt32(0));

            var updates = new List<KeyValuePair<int, int>>(values.Count);
            var inserts = new List<KeyValuePair<int, int>>();
            foreach (KeyValuePair<int, int> value in values)
                (existing.Contains(value.Key) ? updates : inserts).Add(value);

            for (int start = 0; start < updates.Count; start += StatRowsPerStatement)
            {
                int count = Math.Min(StatRowsPerStatement, updates.Count - start);
                var cases = new StringBuilder("UPDATE stats SET StatValue=CASE StatId");
                var list = new StringBuilder();
                var parameters = new object[4 + count * 4];
                parameters[0] = "@Type";
                parameters[1] = (int)IdentityType.SimpleChar;
                parameters[2] = "@Instance";
                parameters[3] = characterId;
                for (int i = 0; i < count; i++)
                {
                    KeyValuePair<int, int> stat = updates[start + i];
                    string index = i.ToString(CultureInfo.InvariantCulture);
                    cases.Append(" WHEN @S").Append(index).Append(" THEN @V").Append(index);
                    if (i > 0) list.Append(',');
                    list.Append("@S").Append(index);
                    parameters[4 + i * 4] = "@S" + index;
                    parameters[5 + i * 4] = stat.Key;
                    parameters[6 + i * 4] = "@V" + index;
                    parameters[7 + i * 4] = stat.Value;
                }
                cases.Append(" ELSE StatValue END WHERE Type=@Type AND Instance=@Instance AND StatId IN (").Append(list).Append(')');
                Execute(c, t, cases.ToString(), parameters);
            }

            for (int start = 0; start < inserts.Count; start += StatRowsPerStatement)
            {
                int count = Math.Min(StatRowsPerStatement, inserts.Count - start);
                var sql = new StringBuilder("INSERT INTO stats (Type,Instance,StatId,StatValue) VALUES ");
                var parameters = new object[4 + count * 4];
                parameters[0] = "@Type";
                parameters[1] = (int)IdentityType.SimpleChar;
                parameters[2] = "@Instance";
                parameters[3] = characterId;
                for (int i = 0; i < count; i++)
                {
                    KeyValuePair<int, int> stat = inserts[start + i];
                    string index = i.ToString(CultureInfo.InvariantCulture);
                    if (i > 0) sql.Append(',');
                    sql.Append("(@Type,@Instance,@S").Append(index).Append(",@V").Append(index).Append(')');
                    parameters[4 + i * 4] = "@S" + index;
                    parameters[5 + i * 4] = stat.Key;
                    parameters[6 + i * 4] = "@V" + index;
                    parameters[7 + i * 4] = stat.Value;
                }
                // VALUES() rather than the "AS alias" row reference: the alias form needs MySQL 8.0.19+ and fails on
                // MariaDB and older MySQL; VALUES() works on all of them (newer MySQL only flags it as deprecated).
                sql.Append(" ON DUPLICATE KEY UPDATE StatValue=VALUES(StatValue)");
                Execute(c, t, sql.ToString(), parameters);
            }
        }

        private static void LockCharacter(IDbConnection c, IDbTransaction t, int characterId)
        {
            if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId));
            using (var command = Command(c, t, "SELECT Id FROM characters WHERE Id=@Id FOR UPDATE", "@Id", characterId))
                if (command.ExecuteScalar() == null) throw new InvalidOperationException("Transaction participant no longer exists.");
        }

        private static void WriteUploadedNanos(IDbConnection c, IDbTransaction t, int characterId, IList<int> nanos)
        {
            if (characterId <= 0) return;
            foreach (int nano in nanos)
            {
                if (nano <= 0) continue;
                Execute(c, t, "INSERT INTO charactersuploadednanos (CharacterId,NanoId) SELECT @Id,@Nano FROM DUAL "
                    + "WHERE NOT EXISTS (SELECT 1 FROM charactersuploadednanos WHERE CharacterId=@Id AND NanoId=@Nano)",
                    "@Id", characterId, "@Nano", nano);
            }
        }
    }
}
