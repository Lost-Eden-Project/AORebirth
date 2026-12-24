using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using Cell.Core.Exceptions;
using Cell.Core.Localization;
using NLog;

namespace Cell.Core
{
    public class UDPSendToArgs
    {
        private readonly ServerBase server;
        private readonly IPEndPoint client;

        public UDPSendToArgs(ServerBase srvr, IPEndPoint client)
        {
            server = srvr;
            this.client = client;
        }

        public ServerBase Server
        {
            get { return server; }
        }

        public IPEndPoint ClientIP
        {
            get { return client; }
        }
    }

    public delegate void ClientConnectedHandler(IClient client);
    public delegate void ClientDisconnectedHandler(IClient client, bool forced);

    /// <summary>
    /// Base class for AO Rebirth TCP/UDP engine listeners.
    /// </summary>
    public abstract class ServerBase : IDisposable
    {
        protected static readonly Logger log = LogManager.GetCurrentClassLogger();

        protected HashSet<IClient> _clients = new HashSet<IClient>();
        protected IPEndPoint _tcpEndpoint;
        protected IPEndPoint _udpEndpoint;
        protected Socket _tcpListen;
        protected Socket _udpListen;
        protected int _maxPendingCon = 100;
        protected bool _running;
        protected bool TcpEnabledEnabled;
        protected bool UdpEnabledEnabled;

        private readonly byte[] udpBuffer = new byte[1024];
        private System.Threading.Timer _admissionSweep;

        /// <summary>Per address, the Stopwatch timestamp of the last per-address refusal warned about (one a minute).</summary>
        private readonly Dictionary<IPAddress, long> _refusalWarnedAt = new Dictionary<IPAddress, long>();
        private const int RefusalWarnIntervalSeconds = 60;
        private const int RefusalWarnTableLimit = 4096;

        /// <summary>Most TCP clients held at once; further connections are closed at accept. 0 = unlimited.</summary>
        public int MaxConnections { get; set; }

        /// <summary>Most TCP clients held at once from one non-loopback address. 0 = unlimited.</summary>
        public int MaxConnectionsPerAddress { get; set; }

        /// <summary>
        /// Operator override for the per-address limit of every engine listener. Set it to 0 where a proxy or NAT in
        /// front of the engines makes all players arrive from one address.
        /// </summary>
        public const string MaxConnectionsPerAddressVariable = "AO_REBIRTH_MAX_CONNECTIONS_PER_ADDRESS";

        /// <summary>The per-address limit to use: the operator's override when set and valid, else the default.</summary>
        public static int ResolveMaxConnectionsPerAddress(int defaultLimit)
        {
            string configured = Environment.GetEnvironmentVariable(MaxConnectionsPerAddressVariable);
            int limit;
            return !string.IsNullOrWhiteSpace(configured) && int.TryParse(configured.Trim(), out limit) && limit >= 0
                ? limit
                : defaultLimit;
        }

        /// <summary>
        /// Seconds a connection may stay open without <see cref="ClientBase.MarkAdmitted"/> before it is dropped.
        /// 0 = no limit.
        /// </summary>
        public int AdmissionTimeoutSeconds { get; set; }

        /// <summary>Most bytes one client may have queued for sending before it is disconnected. 0 = unlimited.</summary>
        public long MaxClientSendQueueBytes { get; set; }

        public event ClientConnectedHandler ClientConnected;
        public event ClientDisconnectedHandler ClientDisconnected;

        public virtual bool IsRunning
        {
            get { return _running; }
            set { _running = value; }
        }

        public virtual int MaximumPendingConnections
        {
            get { return _maxPendingCon; }
            set
            {
                if (value > 0)
                {
                    _maxPendingCon = value;
                }
            }
        }

        public virtual int TcpPort
        {
            get { return _tcpEndpoint.Port; }
            set { _tcpEndpoint.Port = value; }
        }

        public virtual int UdpPort
        {
            get { return _udpEndpoint.Port; }
            set { _udpEndpoint.Port = value; }
        }

        public virtual IPAddress TcpIP
        {
            get { return _tcpEndpoint.Address; }
            set { _tcpEndpoint.Address = value; }
        }

        public virtual IPAddress UdpIP
        {
            get { return _udpEndpoint.Address; }
            set { _udpEndpoint.Address = value; }
        }

        public virtual IPEndPoint TcpEndPoint
        {
            get { return _tcpEndpoint; }
            set { _tcpEndpoint = value; }
        }

        public virtual IPEndPoint UdpEndPoint
        {
            get { return _udpEndpoint; }
            set { _udpEndpoint = value; }
        }

        public int ClientCount
        {
            get
            {
                lock (_clients)
                {
                    return _clients.Count;
                }
            }
        }

        public string RootPath
        {
            get { return Directory.GetParent(Assembly.GetExecutingAssembly().Location).FullName; }
        }

        public bool TCPEnabled
        {
            get { return TcpEnabledEnabled; }
            set
            {
                if (_running && TcpEnabledEnabled != value)
                {
                    if (value)
                    {
                        StartTCP();
                    }
                    else
                    {
                        StopTCP();
                    }
                }
            }
        }

        public bool UDPEnabled
        {
            get { return UdpEnabledEnabled; }
            set
            {
                if (UdpEnabledEnabled && !value && _running)
                {
                    if (_udpListen != null)
                    {
                        _udpListen.Close();
                    }

                    UdpEnabledEnabled = false;
                }
                else if (!UdpEnabledEnabled && value && _running)
                {
                    StartUDP();
                }
            }
        }

        public ushort UdpCounter { get; set; }

        public virtual void Start(bool useTcp, bool useUdp)
        {
            try
            {
                if (_running)
                {
                    return;
                }

                log.Info(Resources.BaseStart);
                IsRunning = true;

                if (useTcp)
                {
                    StartTCP();
                }

                if (useUdp)
                {
                    StartUDP();
                }

                log.Info(Resources.ReadyForConnections, this);
            }
            catch (InvalidEndpointException ex)
            {
                log.Fatal(Resources.InvalidEndpoint, ex.Endpoint);
                Stop();
            }
            catch (NoAvailableAdaptersException)
            {
                log.Fatal(Resources.NoNetworkAdapters);
                Stop();
            }
        }

        public virtual void Stop()
        {
            log.Info(Resources.BaseStop);

            if (!IsRunning)
            {
                return;
            }

            IsRunning = false;
            System.Threading.Timer sweep = _admissionSweep;
            _admissionSweep = null;
            if (sweep != null)
            {
                sweep.Dispose();
            }

            RemoveAllClients();

            if (_tcpListen != null)
            {
                _tcpListen.Close(60);
                _tcpListen = null;
            }

            if (_udpListen != null)
            {
                _udpListen.Close();
                _udpListen = null;
            }

            TcpEnabledEnabled = false;
            UdpEnabledEnabled = false;
        }

        public void DisconnectClient(IClient client, bool forced)
        {
            RemoveClient(client);

            try
            {
                OnClientDisconnected(client, forced);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception e)
            {
#if AOREBIRTH_LINUX
                LogManager.GetLogger(CellDef.CORE_LOG_FNAME).Error(e, "Could not disconnect client");
#else
                LogManager.GetLogger(CellDef.CORE_LOG_FNAME).ErrorException("Could not disconnect client", e);
#endif
            }
        }

        public void DisconnectClient(IClient client)
        {
            DisconnectClient(client, true);
        }

        public void RemoveAllClients()
        {
            IClient[] clients;
            lock (_clients)
            {
                clients = _clients.ToArray();
                _clients.Clear();
            }

            foreach (IClient client in clients)
            {
                try
                {
                    OnClientDisconnected(client, true);
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception e)
                {
                    LogManager.GetLogger(CellDef.CORE_LOG_FNAME).Error(e.ToString());
                }
            }
        }

        public static void VerifyEndpointAddress(IPEndPoint endPoint)
        {
            if (endPoint.Address.Equals(IPAddress.Any) || endPoint.Address.Equals(IPAddress.Loopback))
            {
                return;
            }

            NetworkInterface[] interfaces = NetworkInterface.GetAllNetworkInterfaces();
            if (interfaces.Length == 0)
            {
                throw new NoAvailableAdaptersException();
            }

            foreach (NetworkInterface iface in interfaces)
            {
                UnicastIPAddressInformationCollection addresses = iface.GetIPProperties().UnicastAddresses;
                if (addresses.Any(ipInfo => ipInfo.Address.Equals(endPoint.Address)))
                {
                    return;
                }
            }

            throw new InvalidEndpointException(endPoint);
        }

        public static IPAddress GetDefaultExternalIPAddress()
        {
            return IPAddress.Loopback;
        }

        public void StartUDP()
        {
            if (UdpEnabledEnabled || !_running)
            {
                return;
            }

            IPEndPoint udpEndpoint = new IPEndPoint(UdpIP, UdpPort);
            VerifyEndpointAddress(udpEndpoint);

            _udpListen = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _udpListen.Bind(udpEndpoint);

            StartReceivingUdp(null);

            UdpEnabledEnabled = true;
            Info(null, Resources.ListeningUDPSocket, UdpEndPoint);
        }

        public void Error(IClient client, Exception e)
        {
            Error(client, "Exception raised: " + e);
        }

        public virtual void Error(IClient client, string msg, params object[] parms)
        {
            log.Error(FormatLogString(client, msg, parms));
        }

        public virtual void Warning(IClient client, Exception e)
        {
            if (log.IsWarnEnabled)
            {
                log.Warn("{0} - {1}", client, e);
            }
        }

        public virtual void Warning(IClient client, string msg, params object[] parms)
        {
            if (log.IsWarnEnabled)
            {
                log.Warn(FormatLogString(client, msg, parms));
            }
        }

        public virtual void Info(IClient client, string msg, params object[] parms)
        {
            if (log.IsInfoEnabled)
            {
                log.Info(FormatLogString(client, msg, parms));
            }
        }

        public virtual void Debug(IClient client, string msg, params object[] parms)
        {
            if (log.IsDebugEnabled)
            {
                log.Debug(FormatLogString(client, msg, parms));
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected abstract IClient CreateClient(IPAddress address);
        protected abstract void OnReceiveUDP(int numBytes, byte[] buf, IPEndPoint ip);
        protected abstract void OnSendTo(IPEndPoint clientIP, int numBytes);

        protected void RemoveClient(IClient client)
        {
            lock (_clients)
            {
                _clients.Remove(client);
            }
        }

        protected virtual bool OnClientConnected(IClient client)
        {
            Info(client, Resources.ClientConnected);

            ClientConnectedHandler handler = ClientConnected;
            if (handler != null)
            {
                handler(client);
            }

            return true;
        }

        protected virtual void OnClientDisconnected(IClient client, bool forced)
        {
            Info(client, Resources.ClientDisconnected);

            ClientDisconnectedHandler handler = ClientDisconnected;
            try
            {
                if (handler != null)
                {
                    handler(client, forced);
                }
            }
            finally
            {
                // A disconnect must close the socket even when a handler fails (database, World link): a client left
                // half-alive keeps reading a stream the server has given up on.
                client.Dispose();
            }
        }

        protected void StartTCP()
        {
            if (TcpEnabledEnabled || !_running)
            {
                return;
            }

            VerifyEndpointAddress(TcpEndPoint);
            _tcpListen = new Socket(TcpEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

            try
            {
                _tcpListen.Bind(TcpEndPoint);
            }
            catch (Exception ex)
            {
                log.Error("Could not bind to Address {0}: {1}", TcpEndPoint, ex);
                return;
            }

            _tcpListen.Listen(MaximumPendingConnections);
            SocketHelpers.SetListenSocketOptions(_tcpListen);
            StartAccept(null);

            if (_admissionSweep == null)
            {
                _admissionSweep = new System.Threading.Timer(SweepClients, null, 5000, 5000);
            }

            TcpEnabledEnabled = true;
            Info(null, Resources.ListeningTCPSocket, TcpEndPoint);
        }

        protected void StopTCP()
        {
            if (!TcpEnabledEnabled)
            {
                return;
            }

            try
            {
                if (_tcpListen != null)
                {
                    _tcpListen.Close();
                }
            }
            catch (Exception ex)
            {
                log.Warn("Exception occurred while closing TCP listener {0}: {1}", TcpEndPoint, ex);
            }

            _tcpListen = null;
            TcpEnabledEnabled = false;
            Info(null, Resources.ListeningTCPSocketStopped, TcpEndPoint);
        }

        /// <summary>
        /// Accepts until an accept has to wait for a connection. A connection already waiting completes the accept at once;
        /// it is handled from this loop, never from inside the previous one, so a burst of connections cannot overflow the
        /// stack.
        /// </summary>
        protected void StartAccept(SocketAsyncEventArgs acceptEventArg)
        {
            if (acceptEventArg == null)
            {
                acceptEventArg = new SocketAsyncEventArgs();
                acceptEventArg.Completed += AcceptEventCompleted;
            }

            for (int accepts = 0; accepts < MaxInlineAccepts; accepts++)
            {
                Socket listener = _tcpListen;
                if (listener == null)
                {
                    return;
                }

                acceptEventArg.AcceptSocket = null;
                if (listener.AcceptAsync(acceptEventArg))
                {
                    return;
                }

                if (!_running)
                {
                    CloseRefused(acceptEventArg.AcceptSocket);
                    return;
                }

                if (acceptEventArg.SocketError != SocketError.Success)
                {
                    // Out of sockets or the like: the next accept would fail at once too. Wait instead of spinning.
                    System.Threading.Thread.Sleep(AcceptErrorDelayMilliseconds);
                }

                HandleAccepted(acceptEventArg.AcceptSocket, acceptEventArg.SocketError);
            }

            // Still busy: go on from another thread, so a flood of connections never holds the caller (startup, or a
            // connection waiting to be handled).
            System.Threading.ThreadPool.UnsafeQueueUserWorkItem(state =>
            {
                try
                {
                    StartAccept((SocketAsyncEventArgs)state);
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception e)
                {
                    LogAcceptFailure(e);
                }
            }, acceptEventArg);
        }

        private const int MaxInlineAccepts = 32;

        private const int AcceptErrorDelayMilliseconds = 50;

        protected void StartReceivingUdp(SocketAsyncEventArgs args)
        {
            if (_udpListen == null)
            {
                return;
            }

            if (args == null)
            {
                args = new SocketAsyncEventArgs();
                args.Completed += UdpRecvEventCompleted;
            }

            args.RemoteEndPoint = new IPEndPoint(IPAddress.Any, 0);
            args.SetBuffer(udpBuffer, 0, udpBuffer.Length);

            bool willRaiseEvent = _udpListen.ReceiveAsync(args);
            if (!willRaiseEvent)
            {
                ProcessUdpReceive(args);
            }
        }

        protected void SendUDP(byte[] buf, IPEndPoint client)
        {
            if (_udpListen != null)
            {
                _udpListen.BeginSendTo(buf, 0, buf.Length, SocketFlags.None, client, SendToCallback, new UDPSendToArgs(this, client));
            }
        }

        protected static string FormatLogString(IClient client, string msg, params object[] parms)
        {
            msg = parms == null ? msg : string.Format(msg, parms);
            return client == null ? msg : string.Format("({0}) -> {1}", client, msg);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_running)
            {
                Stop();
            }
        }

        ~ServerBase()
        {
            Dispose(false);
        }

        private void AcceptEventCompleted(object sender, SocketAsyncEventArgs e)
        {
            ProcessAccept(e);
        }

        private void ProcessAccept(SocketAsyncEventArgs args)
        {
            try
            {
                if (!_running)
                {
                    LogManager.GetLogger(CellDef.CORE_LOG_FNAME).Info(Resources.ServerNotRunning);
                    return;
                }

                Socket accepted = args.AcceptSocket;
                SocketError acceptError = args.SocketError;

                // Never throws or waits on the client, so the listener is always armed again.
                HandleAccepted(accepted, acceptError);
                StartAccept(args);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception e)
            {
                LogAcceptFailure(e);
            }
        }

        /// <summary>Admits or refuses one accepted connection. Never throws: the accept loop goes on after it.</summary>
        private void HandleAccepted(Socket accepted, SocketError acceptError)
        {
            try
            {
                if (acceptError != SocketError.Success || accepted == null)
                {
                    CloseRefused(accepted);
                    return;
                }

                IPAddress address;
                try
                {
                    address = ((IPEndPoint)accepted.RemoteEndPoint).Address;
                }
                catch (Exception)
                {
                    CloseRefused(accepted);
                    return;
                }

                // Refuse before a client object and its receive buffer exist.
                if (!HasCapacityFor(address))
                {
                    // Operators see the first refusal of an address each minute; a flood logs once, not per socket.
                    if (ShouldWarnRefusal(address))
                    {
                        log.Warn("Refused connection from {0}: connection limit reached (per address {1}, total {2}); raise {3} for players sharing an address",
                            address, MaxConnectionsPerAddress, MaxConnections, MaxConnectionsPerAddressVariable);
                    }
                    else
                    {
                        log.Debug("Refused connection from {0}: connection limit reached", address);
                    }

                    CloseRefused(accepted);
                    return;
                }

                IClient client = CreateClient(address);
                ClientBase clientBase = client as ClientBase;
                if (clientBase != null)
                {
                    clientBase.AcceptedAddress = address;
                }

                // Tracked before any I/O starts, so a disconnect racing the accept still finds and removes it.
                client.TcpSocket = accepted;
                lock (_clients)
                {
                    _clients.Add(client);
                }

                // On another thread: what a new client sends first must not hold up the next connection.
                System.Threading.ThreadPool.UnsafeQueueUserWorkItem(state => ((IClient)state).BeginReceive(), client);

                if (!OnClientConnected(client))
                {
                    RemoveClient(client);
                    client.Dispose();
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception e)
            {
                LogAcceptFailure(e);
            }
        }

        private static void LogAcceptFailure(Exception e)
        {
            Logger logger = LogManager.GetLogger(CellDef.CORE_LOG_FNAME);
            if (e is SocketException)
            {
#if AOREBIRTH_LINUX
                logger.Warn(e, Resources.SocketExceptionAsyncAccept);
#else
                logger.WarnException(Resources.SocketExceptionAsyncAccept, e);
#endif
                return;
            }

#if AOREBIRTH_LINUX
            logger.Fatal(e, Resources.FatalAsyncAccept);
#else
            logger.FatalException(Resources.FatalAsyncAccept, e);
#endif
        }

        /// <summary>True for the first refusal of <paramref name="address"/> in a minute.</summary>
        private bool ShouldWarnRefusal(IPAddress address)
        {
            if (address == null)
            {
                return true;
            }

            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long interval = System.Diagnostics.Stopwatch.Frequency * RefusalWarnIntervalSeconds;
            lock (_refusalWarnedAt)
            {
                long last;
                if (_refusalWarnedAt.TryGetValue(address, out last) && now - last < interval)
                {
                    return false;
                }

                if (_refusalWarnedAt.Count >= RefusalWarnTableLimit)
                {
                    List<IPAddress> expired = new List<IPAddress>();
                    foreach (KeyValuePair<IPAddress, long> entry in _refusalWarnedAt)
                    {
                        if (now - entry.Value >= interval)
                        {
                            expired.Add(entry.Key);
                        }
                    }

                    foreach (IPAddress key in expired)
                    {
                        _refusalWarnedAt.Remove(key);
                    }

                    if (_refusalWarnedAt.Count >= RefusalWarnTableLimit)
                    {
                        _refusalWarnedAt.Clear();
                    }
                }

                _refusalWarnedAt[address] = now;
                return true;
            }
        }

        private static void CloseRefused(Socket socket)
        {
            if (socket == null)
            {
                return;
            }

            try
            {
                socket.Close(0);
            }
            catch (Exception)
            {
            }
        }

        private bool HasCapacityFor(IPAddress address)
        {
            int total = MaxConnections;
            int perAddress = IPAddress.IsLoopback(address) ? 0 : MaxConnectionsPerAddress;
            if (total <= 0 && perAddress <= 0)
            {
                return true;
            }

            lock (_clients)
            {
                if (total > 0 && _clients.Count >= total)
                {
                    return false;
                }

                if (perAddress > 0)
                {
                    int sameAddress = 0;
                    foreach (IClient existing in _clients)
                    {
                        ClientBase existingBase = existing as ClientBase;
                        if (existingBase != null && address.Equals(existingBase.AcceptedAddress)
                            && ++sameAddress >= perAddress)
                        {
                            return false;
                        }
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// Whether an admitted <paramref name="client"/> has sat idle long enough for the sweep to disconnect it. The base
        /// never drops an admitted connection; a listener whose admitted clients can go stale (the login server's character
        /// select) overrides it. Called under the client lock, every sweep, so it must be cheap and must not disconnect.
        /// </summary>
        protected virtual bool IsAdmittedIdle(ClientBase client)
        {
            return false;
        }

        // Drops connections that never authenticated in time, and admitted ones the listener finds idle.
        private void SweepClients(object state)
        {
            try
            {
                if (!_running)
                {
                    return;
                }

                int timeout = AdmissionTimeoutSeconds;
                List<IClient> stale = null;
                lock (_clients)
                {
                    foreach (IClient client in _clients)
                    {
                        ClientBase clientBase = client as ClientBase;
                        if (clientBase == null)
                        {
                            continue;
                        }

                        if ((!clientBase.IsAdmitted && timeout > 0 && clientBase.SecondsSinceAccept > timeout)
                            || (clientBase.IsAdmitted && IsAdmittedIdle(clientBase)))
                        {
                            if (stale == null)
                            {
                                stale = new List<IClient>();
                            }

                            stale.Add(client);
                        }
                    }
                }

                if (stale == null)
                {
                    return;
                }

                foreach (IClient client in stale)
                {
                    DisconnectClient(client, true);
                }
            }
            catch (Exception e)
            {
                log.Warn("Client sweep failed: {0}", e);
            }
        }

        private void UdpRecvEventCompleted(object sender, SocketAsyncEventArgs e)
        {
            ProcessUdpReceive(e);
        }

        private void ProcessUdpReceive(SocketAsyncEventArgs args)
        {
            try
            {
                int numBytes = args.BytesTransferred;
                IPEndPoint endpoint = args.RemoteEndPoint as IPEndPoint;

                OnReceiveUDP(numBytes, udpBuffer, endpoint);
                StartReceivingUdp(args);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException e)
            {
#if AOREBIRTH_LINUX
                LogManager.GetLogger(CellDef.CORE_LOG_FNAME).Warn(e, Resources.SocketExceptionAsyncAccept);
#else
                LogManager.GetLogger(CellDef.CORE_LOG_FNAME).WarnException(Resources.SocketExceptionAsyncAccept, e);
#endif
            }
            catch (Exception e)
            {
#if AOREBIRTH_LINUX
                LogManager.GetLogger(CellDef.CORE_LOG_FNAME).Fatal(e, Resources.FatalAsyncAccept);
#else
                LogManager.GetLogger(CellDef.CORE_LOG_FNAME).FatalException(Resources.FatalAsyncAccept, e);
#endif
            }
        }

        private static void SendToCallback(IAsyncResult ar)
        {
            UDPSendToArgs args = ar.AsyncState as UDPSendToArgs;
            try
            {
                if (args != null)
                {
                    int numBytes = args.Server._udpListen.EndSendTo(ar);
                    args.Server.OnSendTo(args.ClientIP, numBytes);
                }
            }
            catch (Exception e)
            {
                if (args != null)
                {
                    args.Server.Error(null, e);
                }
            }
        }
    }
}
