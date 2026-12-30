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

namespace LoginEngine.MessageHandlers
{
    #region Usings ...

    using System;
    using System.ComponentModel.Composition;

    using AORebirth.Core.Components;

    using LoginEngine.CoreClient;
    using LoginEngine.Packets;

    using NLog;

    using SmokeLounge.AOtomation.Messaging.Messages;
    using SmokeLounge.AOtomation.Messaging.Messages.SystemMessages;

    #endregion

    /// <summary>
    /// </summary>
    [Export(typeof(IHandleMessage))]
    public class CreateCharacterHandler : IHandleMessage<CreateCharacterMessage>
    {
        #region Public Methods and Operators

        /// <summary>
        /// </summary>
        /// <param name="sender">
        /// </param>
        /// <param name="message">
        /// </param>
        public void Handle(object sender, Message message)
        {
            var client = (Client)sender;
            var createCharacterMessage = (CreateCharacterMessage)message.Body;
            string authenticatedAccount;
            if (!client.TryGetAuthenticatedAccountName(out authenticatedAccount))
            {
                client.RejectAuthentication();
                return;
            }

            var characterName = new CharacterName
                                {
                                    AccountName = authenticatedAccount,
                                    Name = createCharacterMessage.Name,
                                    Breed = (int)createCharacterMessage.Breed,
                                    Gender = (int)createCharacterMessage.Gender,
                                    Profession = (int)createCharacterMessage.Profession,
                                    Level = createCharacterMessage.Level,
                                    HeadMesh = createCharacterMessage.HeadMesh,
                                    MonsterScale = createCharacterMessage.MonsterScale,
                                    Fatness = (int)createCharacterMessage.Fatness
                                };
            if (!IsNameAllowed(createCharacterMessage.Name,
                    AORebirth.Core.Text.NameFilter.For(AORebirth.Core.GameData.GameDataPaths.ResolveRuntimeRoot())))
            {
                client.Send(0x0000FFFF, new NameInUseMessage { Reason = NameInUseMessage.NameNotAllowed });
                return;
            }

            int characterId;
            try
            {
                characterId = characterName.CheckAgainstDatabase(
                    createCharacterMessage.StarterArea == StarterArea.Shadowlands);
            }
            catch (Exception exception)
            {
                LogManager.GetCurrentClassLogger().Error(exception,
                    "Character creation failed before completion. Check LoginEngine's GameData and database error details; creation success was not sent.");
                client.Server.DisconnectClient(client);
                return;
            }

            if (characterId < 1)
            {
                client.Send(0x0000FFFF, new NameInUseMessage());
                return;
            }

            client.Send(0x0000FFFF, new CharacterCreatedMessage { CharacterId = characterId });
        }

        /// <summary>
        /// False for a name nobody may have: one that breaks the stock client's rule (4-12 ASCII letters/digits, letters
        /// first, digits only trailing) or that Config/NameFilter.json bars. The player is told it is not allowed, not that
        /// it is taken (bug #29).
        /// </summary>
        public static bool IsNameAllowed(string name, AORebirth.Core.Text.NameFilter filter)
            => CharacterName.IsValidNameFormat(name) && filter.IsAllowed(name);

        #endregion
    }
}
