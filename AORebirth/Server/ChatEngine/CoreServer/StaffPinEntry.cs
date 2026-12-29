namespace ChatEngine.CoreServer
{
    using System;
    using System.Threading.Tasks;

    using AORebirth.Core.Security;
    using AORebirth.Database;
    using AORebirth.Database.Dao;

    using ChatEngine.CoreClient;
    using ChatEngine.Packets;

    using Utility;

    /// <summary>
    /// The GM PIN on chat connections. Chat needs only the account's password and shares nothing with the login playing the
    /// character, so each connection enters the PIN itself, in any tell or channel; until then the account's roles give it
    /// nothing here, and the zone runs none of the GM commands it relays.
    /// </summary>
    internal static class StaffPinEntry
    {
        /// <summary>Checks an account's PIN, or makes it its first, set by the third argument; a test names its own.</summary>
        internal static Func<string, string, string, StaffPinResult> Check = (account, pin, setBy) =>
            new StaffPins(new SqlStaffPinStore(Connector.GetConnection)).Enter(account, pin, null, setBy);

        /// <summary>Whether the account has a PIN; a test names its own.</summary>
        internal static Func<string, bool> HasPin = account =>
            new StaffPins(new SqlStaffPinStore(Connector.GetConnection)).HasPin(account);

        /// <summary>Whether the PIN with this stored hash is still the account's; a test names its own.</summary>
        internal static Func<string, string, bool> IsCurrent = (account, pinHash) =>
            new StaffPins(new SqlStaffPinStore(Connector.GetConnection)).IsCurrent(account, pinHash);

        /// <summary>The account's roles now, by character; a test names its own.</summary>
        internal static Func<int, System.Collections.Generic.IReadOnlyList<string>> RolesOf =
            characterId => LoginDataDao.Instance.GetRolesByCharacterId(characterId);

        /// <summary>
        /// Takes a line that enters a PIN, or looks like one gone wrong, before anything logs, relays or delivers it. True
        /// when the line went no further. An account without GM roles is never held up: its line goes on as any other.
        /// </summary>
        public static bool TryHandle(Client client, string text)
        {
            string[] args;
            bool command = StaffPin.TryReadCommand(text, out args);
            if (!command && !StaffPin.LooksLikePin(text))
            {
                return false;
            }

            StaffAccess access;
            try
            {
                access = client.Character.Access;
                if (command)
                {
                    // A role granted since this connection logged in counts.
                    access = Character.RoleCatalog.Resolve(RolesOf((int)client.Character.CharacterId), client.StaffRolesLocked);
                }
            }
            catch (Exception exception)
            {
                LogUtil.ErrorException(exception);
                Tell(client, "The PIN could not be checked. Try again.");
                return true;
            }

            if (!access.Locked && access.Roles.Count == 0)
            {
                return false;
            }

            if (!command)
            {
                Tell(client, "Not sent: that looked like your PIN. Type .pin and your PIN.");
                return true;
            }

            if (args.Length == 0)
            {
                Task.Run(() => Ask(client, text));
                return true;
            }

            if (args.Length != 1)
            {
                // Changing or setting a PIN is the zone's, which refuses it from a connection still locked.
                ChatServer.SendToZone(client, text.TrimStart());
                return true;
            }

            string pin = args[0];
            Task.Run(() => Enter(client, access, pin));
            return true;
        }

        /// <summary>A bare .pin: asks an account without a PIN to choose one; for any other the zone gives the usage.</summary>
        private static void Ask(Client client, string text)
        {
            try
            {
                if (HasPin(client.AccountName))
                {
                    ChatServer.SendToZone(client, text.TrimStart());
                }
                else
                {
                    Tell(client, StaffPin.ChooseText);
                }
            }
            catch (Exception exception)
            {
                LogUtil.ErrorException(exception);
                Tell(client, "The PIN could not be checked. Try again.");
            }
        }

        /// <summary>Off the network thread: the hash is slow on purpose.</summary>
        internal static void Enter(Client client, StaffAccess access, string pin)
        {
            try
            {
                string by = "gm:" + client.Character.characterName + " (chat)";
                StaffPinResult result = Check(client.AccountName, pin, by);
                if (result.IsFirst)
                {
                    // A warning, so one nobody expected is noticed.
                    client.Server.Warning(client, "GM PIN first set by its own account={0} character={1} by={2}",
                        client.AccountName, client.Character.CharacterId, by);
                }

                client.Server.Info(client, "GM PIN {0} on chat account={1} character={2} failures={3} waitSeconds={4}",
                    result.Outcome, client.AccountName, client.Character.CharacterId, result.Failures, result.WaitSeconds);
                if (result.Outcome != StaffPinOutcome.Correct)
                {
                    Tell(client, result.Message);
                    return;
                }

                client.StaffPinHash = result.PinHash;
                client.ChatServer().RefreshAccess(client, Character.RoleCatalog, access.Held);
                Tell(client, (result.IsFirst ? result.Message : "PIN accepted.") + " Your GM roles are unlocked in chat.");

                // The same line unlocks the character in play. The zone checks the PIN itself.
                ChatServer.SendToZone(client, "." + StaffPin.CommandName + " " + pin);
            }
            catch (Exception exception)
            {
                LogUtil.ErrorException(exception);
                Tell(client, "The PIN could not be checked. Try again.");
            }
        }

        private static void Tell(Client client, string text)
        {
            client.Send(MsgAnonymousVicinity.Create(string.Empty, text, string.Empty));
        }
    }
}
