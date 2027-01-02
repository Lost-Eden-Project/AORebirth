namespace ZoneEngine_New.Core.Movement.Net
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Concurrent;
    using System.Globalization;
    using System.Net;
    using System.Net.Sockets;
    using System.Security.Cryptography;
    using System.Threading;
    using System.Threading.Tasks;

    using LostEden.Protocol;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;
    using LostEden.Protocol.Netcode;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>
    /// The UDP port beside the zone's TCP port. A lost TCP packet holds up everything sent after it until it is sent again;
    /// movement repeats itself anyway, so by UDP a lost packet costs nothing. Every datagram is sealed with a key the
    /// client got over its own TCP connection, and nothing is ever answered to a sender that has not proven it has one. An
    /// address is sent nothing but a few small pongs before it has named the token that went there: neither a stranger nor
    /// a player can turn the port on somebody else.
    /// </summary>
    public sealed class MovementDatagramHost : IAsyncDisposable
    {
        const int SioUdpConnectionReset = -1744830452;
        const double SweepIntervalMs = 5000.0;

        readonly ConcurrentDictionary<uint, MovementDatagramPeer> _peers = new();
        readonly CancellationTokenSource _stop = new();
        readonly IZoneLogger _logger;
        readonly Func<double> _nowMs;
        readonly ushort _advertisedPort;
        readonly Socket _socket;
        readonly Task _loop;
        long _sweptMs;

        public MovementDatagramHost(IPAddress address, int port, int advertisedPort, Func<double> nowMs, IZoneLogger logger)
        {
            ArgumentNullException.ThrowIfNull(address);
            ArgumentNullException.ThrowIfNull(nowMs);
            ArgumentNullException.ThrowIfNull(logger);
            _nowMs = nowMs;
            _logger = logger;
            _socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                _socket.ReceiveBufferSize = 1 << 20;
                _socket.SendBufferSize = 1 << 20;
                // Windows reports a client's closed port as an error of the next receive, which concerns nobody else.
                if (OperatingSystem.IsWindows())
                    _socket.IOControl(SioUdpConnectionReset, [0, 0, 0, 0], null);
                _socket.Bind(new IPEndPoint(address, port));
            }
            catch
            {
                _socket.Dispose();
                throw;
            }

            Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
            _advertisedPort = (ushort)(advertisedPort > 0 ? advertisedPort : Port);
            _loop = Task.Run(() => ReceiveLoopAsync(_stop.Token));
            _logger.Info(string.Format(CultureInfo.InvariantCulture, "Movement datagrams listening on {0}:{1}", address, Port));
        }

        public int Port { get; }

        /// <summary>
        /// Opens the port Gameplay.json names on the address the zone listens on. Without one, or when it cannot be opened (a
        /// second zone process with the same settings), everything goes by TCP and the zone runs on.
        /// </summary>
        public static MovementDatagramHost? Start(MovementService movement, IZoneLogger logger)
        {
            ArgumentNullException.ThrowIfNull(movement);
            ArgumentNullException.ThrowIfNull(logger);
            if (movement.Settings.UdpPort == 0)
                return null;
            try
            {
                IPAddress address = Utility.Network.EngineBindPolicy.ResolveFromEnvironment().Address;
                return movement.Datagrams = new MovementDatagramHost(address, movement.Settings.UdpPort,
                    movement.Settings.UdpAdvertisedPort, () => movement.NowMs, logger);
            }
            catch (SocketException exception)
            {
                logger.Error("Movement datagrams not started, movement goes by TCP: UDP port "
                    + movement.Settings.UdpPort.ToString(CultureInfo.InvariantCulture) + ": " + exception.Message);
                return null;
            }
        }

        /// <summary>A way for this connection's movement packets; its number and key go to the client in the setup.</summary>
        internal MovementDatagramPeer Open(Player player, IZoneSession session)
        {
            Sweep();
            while (true)
            {
                uint number = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));
                var peer = new MovementDatagramPeer(number, RandomNumberGenerator.GetBytes(MovementSetupMessage.KeyLength),
                    _advertisedPort, _socket, player, session, _nowMs());
                if (number != 0 && _peers.TryAdd(number, peer))
                    return peer;
            }
        }

        async Task ReceiveLoopAsync(CancellationToken cancellation)
        {
            byte[] datagram = new byte[MovementNetcode.MaxDatagramBytes + 1];
            byte[] payload = new byte[MovementNetcode.MaxDatagramBytes];
            var any = new SocketAddress(_socket.AddressFamily);
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    int length = await _socket.ReceiveFromAsync(datagram, SocketFlags.None, any, cancellation).ConfigureAwait(false);
                    Take(datagram.AsSpan(0, length), payload, any);
                    Sweep();
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    // One datagram's trouble (too long, a port closed at the other end) is not the port's.
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Movement datagram failed.");
                }
            }
        }

        void Take(ReadOnlySpan<byte> datagram, Span<byte> payload, SocketAddress from)
        {
            if (!MovementDatagramCodec.TryReadConnection(datagram, out uint number) || !_peers.TryGetValue(number, out MovementDatagramPeer? peer))
                return;
            double now = _nowMs();
            if (!peer.TryOpen(datagram, payload, from, now, out MovementDatagramKind kind, out int length))
                return;
            if (kind != MovementDatagramKind.Commands)
                return;
            var commands = new MovementCommandsMessage { Identity = peer.Player.Identity };
            var reader = new SpanReader(payload[..length]);
            commands.ReadPayload(ref reader);
            if (!reader.Failed && peer.Session.State == SessionState.InPlay && ReferenceEquals(peer.Session.Player, peer.Player))
                peer.Player.Phase.EnqueueInput(new GameplayInboundItem { Session = peer.Session, Body = commands });
        }

        /// <summary>
        /// Forgets the ways of closed connections, and of a character's earlier ones. From the socket's thread and from every
        /// playfield that opens one: datagrams may never come. One just opened is not yet its player's and is left alone.
        /// </summary>
        void Sweep()
        {
            double now = _nowMs();
            long swept = Interlocked.Read(ref _sweptMs);
            if (now - swept < SweepIntervalMs || Interlocked.CompareExchange(ref _sweptMs, (long)now, swept) != swept)
                return;
            foreach ((uint number, MovementDatagramPeer peer) in _peers)
                if (peer.Session.IsClosed || peer.Session.State == SessionState.Closed
                    || (now - peer.OpenedMs > SweepIntervalMs && !peer.Player.IsPhasing && !ReferenceEquals(peer.Player.Movement?.Datagrams, peer)))
                    _peers.TryRemove(number, out _);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _socket.Dispose();
            await _loop.ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    /// <summary>One connection's datagrams. Opened on the socket's thread, sealed on whichever thread sends.</summary>
    internal sealed class MovementDatagramPeer
    {
        /// <summary>With nothing heard for this long everything goes by TCP; the client pings every second.</summary>
        const double AliveMs = 3000.0;

        /// <summary>An address that has not proven itself gets a pong this often and nothing else.</summary>
        const double ChallengeIntervalMs = 250.0;

        readonly MovementDatagramCodec _codec;
        readonly Socket _socket;
        // Known to nobody: with it the token of an address is told apart from one made up.
        readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
        readonly object _sending = new();
        readonly byte[] _datagram = new byte[MovementNetcode.MaxDatagramBytes];
        readonly PacketWriter _writer = new(MovementNetcode.MaxDatagramBytes);
        // A flood of true datagrams costs the opening and nothing more. Checked on the socket's thread only.
        readonly Helpers.RateLimit _limit = new(200, 120);
        // The address the client has proven to be at; everything goes there.
        SocketAddress? _client;
        long _heardMs = long.MinValue / 2;
        double _nextChallengeMs = double.NegativeInfinity;

        internal MovementDatagramPeer(uint number, byte[] key, ushort advertisedPort, Socket socket, Player player, IZoneSession session,
            double nowMs)
        {
            OpenedMs = nowMs;
            ConnectionNumber = number;
            Key = key;
            AdvertisedPort = advertisedPort;
            Player = player;
            Session = session;
            _socket = socket;
            _codec = new MovementDatagramCodec(number, key, isServer: true);
        }

        internal double OpenedMs { get; }

        internal uint ConnectionNumber { get; }

        internal byte[] Key { get; }

        internal ushort AdvertisedPort { get; }

        internal Player Player { get; }

        internal IZoneSession Session { get; }

        internal bool IsAlive(double nowMs)
            => Volatile.Read(ref _client) != null && nowMs - Interlocked.Read(ref _heardMs) < AliveMs;

        /// <summary>
        /// Opens a datagram that proves itself, and answers a ping. A player's router may give the connection another
        /// address at any time; EXPLOIT guard: the sender's address on a datagram is anything its sender likes, so the
        /// server sends there only once a ping from there names the token it was sent. Otherwise a player could have the
        /// server send its snapshots to somebody else.
        /// </summary>
        internal bool TryOpen(ReadOnlySpan<byte> datagram, Span<byte> payload, SocketAddress from, double nowMs,
            out MovementDatagramKind kind, out int length)
        {
            if (!_codec.TryOpen(datagram, payload, out kind, out length, out bool newest))
                return false;
            bool proven = from.Equals(_client);
            if (proven)
                Interlocked.Exchange(ref _heardMs, (long)nowMs);
            if (!_limit.TryTake())
                return false;

            bool ping = kind == MovementDatagramKind.Ping && length == MovementDatagramPings.PingLength;
            if (ping && newest && !proven && BinaryPrimitives.ReadUInt32BigEndian(payload[4..]) == TokenOf(from))
            {
                var copy = new SocketAddress(from.Family, from.Size);
                from.Buffer.Span[..from.Size].CopyTo(copy.Buffer.Span);
                Interlocked.Exchange(ref _heardMs, (long)nowMs);
                Volatile.Write(ref _client, copy);
                proven = true;
            }

            if (proven)
            {
                if (ping)
                    Pong(from, BinaryPrimitives.ReadUInt32BigEndian(payload), nowMs);
            }
            else if (newest && nowMs >= _nextChallengeMs)
            {
                _nextChallengeMs = nowMs + ChallengeIntervalMs;
                Pong(from, ping ? BinaryPrimitives.ReadUInt32BigEndian(payload) : 0, nowMs);
            }

            return true;
        }

        /// <summary>What a client can only know by receiving what is sent to this address. Never 0, which is a client's "none yet".</summary>
        uint TokenOf(SocketAddress address)
        {
            Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
            HMACSHA256.HashData(_secret, address.Buffer.Span[..address.Size], hash);
            return Math.Max(1, BinaryPrimitives.ReadUInt32BigEndian(hash));
        }

        void Pong(SocketAddress to, uint clientTime, double nowMs)
        {
            lock (_sending)
            {
                _writer.Reset();
                _writer.WriteUInt32(clientTime);
                _writer.WriteUInt32(unchecked((uint)(long)nowMs));
                _writer.WriteUInt32(TokenOf(to));
                SendWritten(MovementDatagramKind.Pong, to);
            }
        }

        /// <summary>False when it did not go out: the caller sends it by TCP.</summary>
        internal bool Send(MovementDatagramKind kind, Action<PacketWriter> write)
        {
            lock (_sending)
            {
                _writer.Reset();
                write(_writer);
                return SendWritten(kind, Volatile.Read(ref _client));
            }
        }

        bool SendWritten(MovementDatagramKind kind, SocketAddress? client)
        {
            int length = client == null ? 0 : _codec.Seal(kind, _writer.WrittenSpan, _datagram);
            if (length == 0)
                return false;
            try
            {
                return _socket.SendTo(_datagram.AsSpan(0, length), SocketFlags.None, client!) == length;
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                return false;
            }
        }
    }
}
