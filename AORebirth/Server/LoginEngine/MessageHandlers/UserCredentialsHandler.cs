#region License

// Copyright (c) 2005-2014, CellAO Team
//
//
// All rights reserved.
//
//
// Redistribution and use in source and binary forms, with or without modification,
// are permitted provided that the following conditions are met:
//
//
//     * Redistributions of source code must retain the above copyright notice,
//       this list of conditions and the following disclaimer.
//     * Redistributions in binary form must reproduce the above copyright notice,
//       this list of conditions and the following disclaimer in the documentation
//       and/or other materials provided with the distribution.
//     * Neither the name of the CellAO Team nor the names of its contributors may
//       be used to endorse or promote products derived from this software without
//       specific prior written permission.
//
// THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
// AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
// IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE
// ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE
// LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR
// CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF
// SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS
// INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN
// CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE)
// ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF
// THE POSSIBILITY OF SUCH DAMAGE.
//

#endregion

namespace LoginEngine.MessageHandlers
{
    #region Usings ...

    using System;
    using System.Collections.Generic;
    using System.ComponentModel.Composition;
    using System.Linq;

    using AORebirth.Core.Components;
    using AORebirth.Database.Dao;

    using LoginEngine.CoreClient;
    using LoginEngine.CoreServer;
    using LoginEngine.Packets;
    using LoginEngine.QueryBase;

    using SmokeLounge.AOtomation.Messaging.GameData;
    using SmokeLounge.AOtomation.Messaging.Messages;
    using SmokeLounge.AOtomation.Messaging.Messages.SystemMessages;

    using Utility;

    #endregion

    /// <summary>
    /// </summary>
    [Export(typeof(IHandleMessage))]
    public class UserCredentialsHandler : IHandleMessage<UserCredentialsMessage>
    {
        #region Public Methods and Operators

        /// <summary>
        /// The error a login gets when the failed-login throttle refuses it, or null when the throttle lets it through.
        /// A locked-out player is told so, not that the password was wrong: the lockout is checked before the password,
        /// so the password they typed may well be right.
        /// </summary>
        internal static LoginError? ThrottleRefusal(
            Func<System.Net.IPAddress, string, bool> allow,
            System.Net.IPAddress address,
            string account)
        {
            return allow(address, account) ? (LoginError?)null : LoginError.TooManyFailedLogins;
        }

        /// <summary>
        /// </summary>
        /// <param name="sender">
        /// </param>
        /// <param name="message">
        /// </param>
        public void Handle(object sender, Message message)
        {
            var client = (Client)sender;
            var userCredentialsMessage = (UserCredentialsMessage)message.Body;
            var checkLogin = new CheckLogin();

            string challengedAccount;
            string challengedServerSalt;
            long challengedGeneration;

            if (!client.TryBeginAuthenticationAttempt(
                userCredentialsMessage.UserName,
                out challengedAccount,
                out challengedServerSalt,
                out challengedGeneration)
                || checkLogin.IsLoginAllowed(challengedAccount) == false)
            {
                Colouring.Push(ConsoleColor.Green);

                Console.WriteLine(
                    "Client '" + Client.ToLogValue(client.AccountName)
                    + "' banned, not a valid username, or sent a malformed Authentication Packet");

                Colouring.Pop();

                client.RejectAuthentication();
                return;
            }

            // Repeated wrong passwords lock the address and the account out for a while, before the hash is computed.
            LoginAttemptThrottle throttle = LoginAttemptThrottle.Shared;
            LoginError? lockedOut = ThrottleRefusal(throttle.Allow, client.ClientAddress, challengedAccount);
            if (lockedOut.HasValue)
            {
                Colouring.Push(ConsoleColor.Green);
                Console.WriteLine(
                    "Client '" + Client.ToLogValue(challengedAccount) + "' is locked out after repeated failed logins ("
                    + throttle.Describe(challengedAccount) + ").");
                Colouring.Pop();

                client.RejectAuthentication(lockedOut.Value);
                return;
            }

            if (checkLogin.IsLoginCorrect(
                challengedAccount,
                challengedServerSalt,
                userCredentialsMessage.Credentials) == false)
            {
                throttle.RecordFailure(client.ClientAddress, challengedAccount);
                Colouring.Push(ConsoleColor.Green);
                Console.WriteLine(
                    "Client '" + Client.ToLogValue(challengedAccount) + "' failed Authentication.");

                client.RejectAuthentication();
                Colouring.Pop();

                return;
            }

            throttle.RecordSuccess(client.ClientAddress, challengedAccount);


            DBLoginData loginData =
                LoginDataDao.Instance.GetByUsername(
                    challengedAccount);

            if (loginData == null
                || string.IsNullOrWhiteSpace(loginData.Username))
            {
                client.RejectAuthentication();
                return;
            }

            string authenticatedAccount =
                loginData.Username;

            int expansions =
                loginData.Expansions;

            // Every account receives at least fifty slots, including existing rows with older allowances;
            // login.AllowedCharacters can raise it for one account.
            int allowedCharacters =
                Math.Max(
                    loginData.AllowedCharacters,
                    Program.DefaultAllowedCharacters);

            IEnumerable<LoginCharacterInfo> characters =
                from c in CharacterList.LoadCharacters(
                    authenticatedAccount)
                select
                    new LoginCharacterInfo
                    {
                        Unknown1 = 4,

                        Id = c.Id,

                        PlayfieldProxyVersion = 0x61,

                        PlayfieldId =
                            new Identity
                            {
                                Type = IdentityType.Playfield,
                                Instance = c.Playfield
                            },

                        PlayfieldAttribute = 1,

                        ExitDoor = 0,

                        ExitDoorId = Identity.None,

                        Unknown2 = 1,

                        CharacterInfoVersion = 5,

                        CharacterId = c.Id,

                        Name = c.Name,

                        Breed = (Breed)c.Breed,

                        Gender = (Gender)c.Gender,

                        Profession = (Profession)c.Profession,

                        Level = c.Level,

                        AreaName = "area unknown",

                        Status = CharacterStatus.Active
                    };

            LoginCharacterInfo[] characterArray =
                characters.ToArray();

            string notReady;
            if (!client.CompleteAuthentication(
                authenticatedAccount,
                challengedGeneration,
                out notReady))
            {
                if (!string.IsNullOrEmpty(notReady))
                {
                    Colouring.Push(ConsoleColor.Yellow);
                    Console.WriteLine(
                        "Login of '" + Client.ToLogValue(authenticatedAccount)
                        + "' refused: server not ready (" + notReady + ").");
                    Colouring.Pop();
                    client.RejectAuthentication(invalidCredentials: false);
                    return;
                }

                client.RejectAuthentication();
                return;
            }

            var characterListMessage =
                new CharacterListMessage
                {
                    Characters = characterArray,

                    AllowedCharacters =
                        allowedCharacters,

                    Expansions =
                        expansions
                };

            client.Send(
                0x0000615B,
                characterListMessage);
        }

        #endregion
    }
}
