#region License

// Copyright (c) 2005-2014, CellAO Team
// 
// 
// All rights reserved.
// 
// 
// Redistribution and use in source and binary forms, with or without modification, are permitted provided that the following conditions are met:
// 
// 
//     * Redistributions of source code must retain the above copyright notice, this list of conditions and the following disclaimer.
//     * Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following disclaimer in the documentation and/or other materials provided with the distribution.
//     * Neither the name of the CellAO Team nor the names of its contributors may be used to endorse or promote products derived from this software without specific prior written permission.
// 
// 
// THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
// "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
// LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
// A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR
// CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL,
// EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO,
// PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR
// PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF
// LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING
// NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
// SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
// 

#endregion

namespace AORebirth.Database.Dao
{
    #region Usings ...

    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Linq;
    using AORebirth.Database.Entities;
    using AORebirth.Interfaces.Persistence.Accounts;

    using Dapper;

    using Utility;

    #endregion

    /// <summary>
    /// Data access object for LoginData
    /// </summary>
    public class LoginDataDao : Dao<DBLoginData, LoginDataDao>
    {
        #region Public Methods and Operators

        /// <summary>
        /// </summary>
        /// <param name="charId">
        /// </param>
        /// <returns>
        /// </returns>
        public DBLoginData GetByCharacterId(int charId)
        {
            return ToLegacy(DatabaseDaoFactory.CreateAccountDao().LoadByCharacterId(charId).Account);
        }

        /// <summary>
        /// Get login data by username
        /// </summary>
        /// <param name="username">
        /// Name of the user
        /// </param>
        /// <returns>
        /// DBLogindata object
        /// </returns>
        public DBLoginData GetByUsername(string username)
        {
            return ToLegacy(DatabaseDaoFactory.CreateAccountDao().LoadByUsername(username));
        }

        /// <summary>
        /// Returns the count of registered users.
        /// </summary>
        /// <param name="">
        /// </param>
        /// <returns>
        /// long count
        /// </returns>
        public long GetRegisteredCount()
        {
            return DatabaseDaoFactory.CreateAccountDao().CountRegisteredAccounts();
        }


        /// <summary>
        /// </summary>
        /// <param name="user">
        /// </param>
        public void LogoffChars(string user)
        {
            var characters = DatabaseDaoFactory.CreateCharacterDao();
            foreach (var character in characters.ListForAccount(user))
            {
                CharacterOnlineOwnershipGuard.TryClearLoginOwnership(
                    character.CharacterId, id => characters.MarkOffline(id));
            }
        }

        /// <summary>
        /// </summary>
        /// <param name="user">
        /// </param>
        /// <param name="gmlevel">
        /// </param>
        /// <summary>
        /// Sets one account's legacy login.GM column. True when that account now holds the level; false when there is no
        /// such account or the write failed (logged). The update is scoped to the account: an unscoped update once set
        /// every account's level at once. The engines no longer read login.GM: GM access and GmLevel come from the
        /// account's roles (<see cref="GrantRole"/>).
        /// </summary>
        public static bool SetGM(string user, int gmlevel)
        {
            if (string.IsNullOrWhiteSpace(user))
            {
                return false;
            }

            try
            {
                using (IDbConnection conn = Connector.GetConnection())
                {
                    conn.Execute("UPDATE login SET GM=@gm WHERE Username=@user", new { gm = gmlevel, user });
                    // Affected-row counts depend on the connection's matched/changed setting: read the result back.
                    return conn.ExecuteScalar<long>(
                        "SELECT COUNT(*) FROM login WHERE Username=@user AND GM=@gm", new { gm = gmlevel, user }) == 1;
                }
            }
            catch (Exception e)
            {
                LogUtil.ErrorException(e);
                return false;
            }
        }

        /// <summary>The GM roles (account_gm_roles) of the account owning <paramref name="characterId"/>, sorted; empty when none.</summary>
        public IReadOnlyList<string> GetRolesByCharacterId(int characterId)
        {
            using (IDbConnection conn = Connector.GetConnection())
            {
                return conn.Query<string>(
                    "SELECT r.Role FROM characters c INNER JOIN login l ON l.Username=c.Username "
                    + "INNER JOIN account_gm_roles r ON r.AccountId=l.Id WHERE c.Id=@characterId ORDER BY r.Role",
                    new { characterId }).ToList();
            }
        }

        /// <summary>The GM roles of account <paramref name="user"/>, sorted; empty when none or no such account.</summary>
        public static IReadOnlyList<string> GetRoles(string user)
        {
            using (IDbConnection conn = Connector.GetConnection())
            {
                return conn.Query<string>(
                    "SELECT r.Role FROM account_gm_roles r INNER JOIN login l ON l.Id=r.AccountId WHERE l.Username=@user ORDER BY r.Role",
                    new { user }).ToList();
            }
        }

        /// <summary>
        /// Gives account <paramref name="user"/> the GM role <paramref name="role"/>. True when added; false when the account
        /// already had it or does not exist. The caller checks the role exists in Config/GmRoles.json.
        /// </summary>
        public static bool GrantRole(string user, string role, string grantedBy)
        {
            using (IDbConnection conn = Connector.GetConnection())
            {
                return conn.Execute(
                    "INSERT IGNORE INTO account_gm_roles (AccountId, Role, GrantedAtUtc, GrantedBy) "
                    + "SELECT Id, @role, UTC_TIMESTAMP(6), @grantedBy FROM login WHERE Username=@user LIMIT 1",
                    new { user, role, grantedBy }) == 1;
            }
        }

        /// <summary>Takes the GM role <paramref name="role"/> from account <paramref name="user"/>. False when it did not have it.</summary>
        public static bool RevokeRole(string user, string role)
        {
            using (IDbConnection conn = Connector.GetConnection())
            {
                return conn.Execute(
                    "DELETE r FROM account_gm_roles r INNER JOIN login l ON l.Id=r.AccountId WHERE l.Username=@user AND r.Role=@role",
                    new { user, role }) > 0;
            }
        }

        public static void SetExpansions(string user, int expansions)
        {
            SetExpansions(user, expansions, DatabaseDaoFactory.CreateAccountDao());
        }

        internal static void SetExpansions(string user, int expansions, IAccountDao accounts)
        {
            try
            {
                accounts.SetExpansions(user, expansions);
            }
            catch (Exception e)
            {
                LogUtil.ErrorException(e);
            }
        }

        /// <summary>
        /// Write login data to table
        /// </summary>
        /// <param name="login">
        /// Login data to write
        /// </param>
        public static void WriteLoginData(DBLoginData login)
        {
            WriteLoginData(login, DatabaseDaoFactory.CreateAccountDao());
        }

        internal static void WriteLoginData(DBLoginData login, IAccountDao accounts)
        {
            try
            {
                accounts.CreateGameAccount(new NewGameAccountData
                {
                    Email = login.Email,
                    FirstName = login.FirstName,
                    LastName = login.LastName,
                    Username = login.Username,
                    PasswordHash = login.Password,
                    AllowedCharacters = login.AllowedCharacters,
                    Flags = login.Flags,
                    AccountFlags = login.AccountFlags,
                    Expansions = login.Expansions,
                    GmLevel = login.GM
                });
            }
            catch (Exception e)
            {
                LogUtil.ErrorException(e);
                throw;
            }
        }

        /// <summary>
        /// Write new password to table
        /// </summary>
        /// <param name="login">
        /// DBLoginData object
        /// </param>
        /// <returns>
        /// </returns>
        public static int WriteNewPassword(DBLoginData login)
        {
            return WriteNewPassword(login, DatabaseDaoFactory.CreateAccountDao());
        }

        internal static int WriteNewPassword(DBLoginData login, IAccountDao accounts)
        {
            try
            {
                return accounts.ChangePassword(login.Username, login.Password);
            }
            catch (Exception e)
            {
                LogUtil.ErrorException(e);
                return 0;
            }
        }

        /// <summary>
        /// Replaces a stored password hash with a stronger hash of the same password. Only if the stored value is still
        /// <paramref name="currentHash"/>: a password changed meanwhile must not be put back.
        /// </summary>
        public bool UpgradePasswordHash(string username, string currentHash, string upgradedHash)
        {
            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(currentHash) || string.IsNullOrEmpty(upgradedHash))
            {
                return false;
            }

            try
            {
                using (IDbConnection conn = Connector.GetConnection())
                {
                    return conn.Execute(
                        "UPDATE login SET Password=@upgradedHash WHERE Username=@username AND Password=@currentHash",
                        new { username, currentHash, upgradedHash }) == 1;
                }
            }
            catch (Exception e)
            {
                // The login already succeeded; the upgrade is retried at the next one.
                LogUtil.ErrorException(e);
                return false;
            }
        }

        public bool Exists(string username)
        {
            return DatabaseDaoFactory.CreateAccountDao().UsernameExists(username);
        }

        /// <summary>
        /// True when the account has an active row in account_sanctions: not lifted, and permanent (EndsAtUtc NULL) or
        /// not yet ended. A suspension needs no job to expire: once EndsAtUtc passes it stops matching.
        /// </summary>
        public bool IsSanctioned(string username)
        {
            using (IDbConnection conn = Connector.GetConnection())
            {
                return conn.Query<long>(
                    "SELECT EXISTS(SELECT 1 FROM account_sanctions s INNER JOIN login l ON l.Id=s.AccountId "
                    + "WHERE l.Username=@username AND s.LiftedAtUtc IS NULL "
                    + "AND (s.EndsAtUtc IS NULL OR s.EndsAtUtc > UTC_TIMESTAMP(6)))",
                    new { username }).FirstOrDefault() != 0;
            }
        }

        /// <summary>
        /// Which of <paramref name="usernames"/> may not log in now: an active sanction as <see cref="IsSanctioned"/> reads
        /// it, or a set account flag.
        /// </summary>
        public string[] GetBlocked(System.Collections.Generic.IReadOnlyCollection<string> usernames)
        {
            if (usernames == null || usernames.Count == 0) return new string[0];
            using (IDbConnection conn = Connector.GetConnection())
            {
                return conn.Query<string>(
                    "SELECT l.Username FROM login l WHERE l.Username IN @usernames AND (l.Flags<>0 OR EXISTS("
                    + "SELECT 1 FROM account_sanctions s WHERE s.AccountId=l.Id AND s.LiftedAtUtc IS NULL "
                    + "AND (s.EndsAtUtc IS NULL OR s.EndsAtUtc > UTC_TIMESTAMP(6))))",
                    new { usernames }).ToArray();
            }
        }

        // Existing engine callers still receive the complete legacy account representation.
        // Authentication, hashing and authorization remain in those callers.
        private static DBLoginData ToLegacy(GameAccountData account)
        {
            if (account == null) return null;
            return new DBLoginData
            {
                Id = account.AccountId,
                CreationDate = account.CreationDate,
                Email = account.Email,
                FirstName = account.FirstName,
                LastName = account.LastName,
                Username = account.Username,
                Password = account.PasswordHash,
                AllowedCharacters = account.AllowedCharacters,
                Flags = account.Flags,
                AccountFlags = account.AccountFlags,
                Expansions = account.Expansions,
                GM = account.GmLevel
            };
        }

        #endregion
    }
}
