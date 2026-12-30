// --------------------------------------------------------------------------------------------------------------------
// <copyright file="NameInUseMessage.cs" company="SmokeLounge">
//   Copyright © 2013 SmokeLounge.
//   This program is free software. It comes without any warranty, to
//   the extent permitted by applicable law. You can redistribute it
//   and/or modify it under the terms of the Do What The Fuck You Want
//   To Public License, Version 2, as published by Sam Hocevar. See
//   http://www.wtfpl.net/ for more details.
// </copyright>
// <summary>
//   Defines the NameInUseMessage type.
// </summary>
// --------------------------------------------------------------------------------------------------------------------

namespace SmokeLounge.AOtomation.Messaging.Messages.SystemMessages
{
    using SmokeLounge.AOtomation.Messaging.Serialization.MappingAttributes;

    [AoContract((int)SystemMessageType.NameInUse)]
    public class NameInUseMessage : SystemMessage
    {
        #region Constructors and Destructors

        /// <summary>The client shows "Nickname is already in use."</summary>
        public const int NameTaken = 0x0000001E;

        /// <summary>The client shows "Nickname is invalid or reserved."</summary>
        public const int NameNotAllowed = 0x0000001F;

        public NameInUseMessage()
        {
            this.SystemMessageType = SystemMessageType.NameInUse;
            this.Reason = NameTaken;
        }

        #endregion

        #region AoMember Properties

        /// <summary>Why the name was refused; picks the message the client shows.</summary>
        [AoMember(0)]
        public int Reason { get; set; }

        #endregion
    }
}