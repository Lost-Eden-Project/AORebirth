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

namespace ChatEngine.CoreClient
{
    #region Usings ...

    using System;

    using AORebirth.Database.Dao;
    using AORebirth.Enums;

    using SmokeLounge.AOtomation.Messaging.GameData;

    using Utility;

    #endregion

    /// <summary>
    /// The character.
    /// </summary>
    public class Character : CharacterBase
    {
        #region Fields

        /// <summary>The account's GM roles, read once per chat login; null until first asked.</summary>
        private AORebirth.Core.Security.StaffAccess access;

        /// <summary>
        /// </summary>
        private int characterSide = -1;

        #endregion

        #region Constructors and Destructors

        /// <summary>
        /// Initializes a new instance of the <see cref="Character"/> class. 
        /// The character.
        /// </summary>
        /// <param name="characterId">
        /// </param>
        /// <param name="client">
        /// </param>
        public Character(uint characterId, Client client)
            : base(characterId)
        {
            this.Client = client;

            if (characterId != 0)
            {
                this.characterName = CharacterDao.Instance.GetCharacterNameById((int)characterId);
            }
        }

        #endregion

        #region Public Properties

        /// <summary>
        /// The GM role definitions in force (ChatServer keeps them current), which every character's account roles resolve
        /// against.
        /// </summary>
        public static AORebirth.Core.Security.StaffRoleCatalog RoleCatalog { get; set; } = AORebirth.Core.Security.StaffRoleCatalog.Empty;

        /// <summary>
        /// The account's GM roles (account_gm_roles) resolved against <see cref="RoleCatalog"/>: read once per chat login,
        /// so a role granted or revoked meanwhile applies to chat at the next login. Changed role definitions apply at once:
        /// ChatServer replaces this. While the account's PIN is needed and this connection has not entered it, they give nothing.
        /// </summary>
        public AORebirth.Core.Security.StaffAccess Access
        {
            get
            {
                AORebirth.Core.Security.StaffAccess current = System.Threading.Volatile.Read(ref this.access);
                if (current == null)
                {
                    current = RoleCatalog.Resolve(LoginDataDao.Instance.GetRolesByCharacterId((int)this.CharacterId),
                        this.Client == null ? AORebirth.Core.Security.StaffPin.Required : this.Client.StaffRolesLocked);
                    System.Threading.Volatile.Write(ref this.access, current);
                }

                return current;
            }

            set
            {
                System.Threading.Volatile.Write(ref this.access, value);
            }
        }

        /// <summary><see cref="Access"/> when something has already asked for it, else null; never reads the database.</summary>
        internal AORebirth.Core.Security.StaffAccess ResolvedAccess => System.Threading.Volatile.Read(ref this.access);

        /// <summary>The highest GM level among the account's roles; above 0 marks the character a GM in chat.</summary>
        public int CharacterGMLevel => this.Access.GmLevel;

        /// <summary>
        /// </summary>
        public int CharacterSide
        {
            // TODO: This does need to be transferred into Stats class
            get
            {
                if (this.characterSide == -1)
                {
                    try
                    {
                        this.characterSide =
                            StatDao.Instance.GetById(50000, (int)this.CharacterId, (int)StatIds.side).StatValue;
                    }
                    catch (Exception)
                    {
                        // Has no side in database yet
                        this.characterSide = (int)Side.Neutral;
                        StatDao.Instance.Add(
                            new DBStats()
                            {
                                Type = 50000,
                                Instance = (int)this.CharacterId,
                                StatId = (int)StatIds.side,
                                StatValue = (int)Side.Neutral
                            });
                    }
                }

                return this.characterSide;
            }
        }

        /// <summary>
        /// The client.
        /// </summary>
        public Client Client { get; set; }

        /// <summary>
        /// </summary>
        public int orgId
        {
            get
            {
                return StatDao.Instance.GetById(50000, (int)this.CharacterId, 5).StatValue;
            }
        }

        #endregion
    }
}
