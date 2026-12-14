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

namespace LoginEngine.CoreServer
{
    #region Usings ...

    using System;
    using System.ComponentModel.Composition;
    using System.Net;

    using Cell.Core;

    using LoginEngine.Component;
    using LoginEngine.CoreClient;

    using Utility;

    #endregion

    /// <summary>
    /// </summary>
    [Export]
    public sealed class LoginServer : ServerBase
    {
        #region Static Fields

        /// <summary>
        /// </summary>
        public static readonly DateTime StartTime;

        #endregion

        #region Fields

        /// <summary>
        /// </summary>
        private readonly ClientFactory clientFactory;

        #endregion

        #region Constructors and Destructors

        /// <summary>
        /// </summary>
        static LoginServer()
        {
            StartTime = DateTime.Now;
            LogUtil.Debug(DebugInfoDetail.Engine, "Server is starting at " + StartTime.ToString());
        }

        /// <summary>
        /// </summary>
        /// <param name="clientfactory">
        /// </param>
        [ImportingConstructor]
        public LoginServer(ClientFactory clientfactory)
        {
            this.clientFactory = clientfactory;

            // A connection has this long to pass the password check; one address can only hold so many.
            this.MaxConnections = 8192;
            this.MaxConnectionsPerAddress = ResolveMaxConnectionsPerAddress(16);
            this.AdmissionTimeoutSeconds = 30;
            this.AdmittedIdleSeconds = ResolveAdmittedIdleSeconds();
            this.MaxClientSendQueueBytes = 1024 * 1024;
        }

        #endregion

        #region Public Properties

        /// <summary>
        /// Operator override, in seconds, for how long an admitted login connection may sit on character select without
        /// starting its zone handoff before the sweep disconnects it (team request #113: such connections held a
        /// per-address slot for as long as the socket lived, locking out players behind the same address).
        /// </summary>
        public const string AdmittedIdleSecondsVariable = "AO_REBIRTH_LOGIN_ADMITTED_IDLE_SECONDS";

        public const int DefaultAdmittedIdleSeconds = 600;

        public const int MinAdmittedIdleSeconds = 30;

        public const int MaxAdmittedIdleSeconds = 86400;

        /// <summary>Seconds an admitted connection may wait on character select before it is disconnected. 0 = never.</summary>
        public int AdmittedIdleSeconds { get; set; }

        /// <summary>
        /// </summary>
        public static TimeSpan RunTime
        {
            get
            {
                return DateTime.Now - StartTime;
            }
        }

        #endregion

        #region Methods

        /// <summary>
        /// The admitted idle limit to use: the operator's override when it is a whole number of seconds from
        /// <see cref="MinAdmittedIdleSeconds"/> to <see cref="MaxAdmittedIdleSeconds"/>, else the default.
        /// </summary>
        public static int ResolveAdmittedIdleSeconds()
        {
            return ResolveAdmittedIdleSeconds(Environment.GetEnvironmentVariable(AdmittedIdleSecondsVariable));
        }

        public static int ResolveAdmittedIdleSeconds(string configured)
        {
            int seconds;
            if (string.IsNullOrWhiteSpace(configured) || !int.TryParse(configured.Trim(), out seconds)
                || seconds < MinAdmittedIdleSeconds || seconds > MaxAdmittedIdleSeconds)
            {
                return DefaultAdmittedIdleSeconds;
            }

            return seconds;
        }

        /// <summary>
        /// Whether an admitted login connection is idle: admitted for more than <paramref name="idleSeconds"/> without
        /// having started its zone handoff. A connection in handoff is the handoff timer's; a limit of 0 never drops.
        /// </summary>
        public static bool IsIdleOnCharacterSelect(bool admitted, bool handoffStarted, double secondsSinceAdmitted, int idleSeconds)
        {
            return admitted && !handoffStarted && idleSeconds > 0 && secondsSinceAdmitted > idleSeconds;
        }

        /// <summary>
        /// The sweep's view of an admitted connection: one still on character select past <see cref="AdmittedIdleSeconds"/>
        /// is dropped, freeing its per-address slot. Logged once, here, as the sweep disconnects it.
        /// </summary>
        protected override bool IsAdmittedIdle(ClientBase client)
        {
            Client login = client as Client;
            if (login == null)
            {
                return false;
            }

            double age = login.SecondsSinceAdmitted;
            if (!IsIdleOnCharacterSelect(login.IsAdmitted, login.HandoffStarted, age, this.AdmittedIdleSeconds))
            {
                return false;
            }

            log.Info("Disconnecting idle login connection from {0}: admitted {1:F0} s ago without a zone handoff (limit {2} s)",
                login.AcceptedAddress, age, this.AdmittedIdleSeconds);
            return true;
        }

        /// <summary>
        /// </summary>
        /// <returns>
        /// </returns>
        protected override IClient CreateClient(IPAddress address)
        {
            return this.clientFactory.Create(this);
        }

        /// <summary>
        /// </summary>
        /// <param name="num_bytes">
        /// </param>
        /// <param name="buf">
        /// </param>
        /// <param name="ip">
        /// </param>
        protected override void OnReceiveUDP(int num_bytes, byte[] buf, IPEndPoint ip)
        {
        }

        /// <summary>
        /// </summary>
        /// <param name="clientIP">
        /// </param>
        /// <param name="num_bytes">
        /// </param>
        protected override void OnSendTo(IPEndPoint clientIP, int num_bytes)
        {
            Console.WriteLine("Sending to " + clientIP.Address);
        }

        #endregion
    }
}