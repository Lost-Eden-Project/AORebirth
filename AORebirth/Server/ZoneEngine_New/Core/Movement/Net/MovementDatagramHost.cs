namespace ZoneEngine_New.Core.Movement.Net
{
    using System;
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
    /// client got over its own TCP connection, and nothing is ever answered to a sender that has not proven it has one:
    /// the port cannot be used to flood somebody else or to take over a character.
    /// </summary>
    public sealed class MovementDatagramHost : IAsyncDisposable
    {
        const int SioUdpConnectionReset = -1744830452;

        readonly ConcurrentDictionary<uint, MovementDatagramPeer> _peers = new();
        readonly CancellationTokenSource _stop = new();
        readonly IZoneLogger _logger;
        readonly Func<double> _nowMs;
        readonly ushort _advertisedPort;
        readonly Socket _socket;
        readonly Task _loop;
        long _nextSweepMs;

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
            while (true)
            {
                uint number = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));
                var peer = new MovementDatagramPeer(number, RandomNumberGenerator.GetBytes(MovementSetupMessage.KeyLength),
                    _advertisedPort, _socket, player, session);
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
            switch (kind)
            {
                case MovementDatagramKind.Ping when length == 4:
                    peer.Pong(payload[..4], unchecked((uint)(long)now));
                    break;
                case MovementDatagramKind.Commands:
                    var commands = new MovementCommandsMessage { Identity = peer.Player.Identity };
                    var reader = new SpanReader(payload[..length]);
                    commands.ReadPayload(ref reader);
                    if (!reader.Failed && peer.Session.State == SessionState.InPlay && ReferenceEquals(peer.Session.Player, peer.Player))
                        peer.Player.Playfield?.TryEnqueue(new GameplayInboundItem { Session = peer.Session, Body = commands });
                    break;
            }
        }

        /// <summary>Forgets the ways of closed connections, and of a character's earlier ones.</summary>
        void Sweep()
        {
            long now = Environment.TickCount64;
            if (now < _nextSweepMs)
                return;
            _nextSweepMs = now + 5000;
            foreach ((uint number, MovementDatagramPeer peer) in _peers)
                if (peer.Session.IsClosed || peer.Player.Movement is { } link && !ReferenceEquals(link.Datagrams, peer))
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

        readonly MovementDatagramCodec _codec;
        readonly Socket _socket;
        readonly object _sending = new();
        readonly byte[] _datagram = new byte[MovementNetcode.MaxDatagramBytes];
        readonly PacketWriter _writer = new(MovementNetcode.MaxDatagramBytes);
        // A flood of true datagrams costs the opening and nothing more. Checked on the socket's thread only.
        readonly Helpers.RateLimit _limit = new(200, 120);
        SocketAddress? _client;
        long _heardMs = long.MinValue;

        internal MovementDatagramPeer(uint number, byte[] key, ushort advertisedPort, Socket socket, Player player, IZoneSession session)
        {
            ConnectionNumber = number;
            Key = key;
            AdvertisedPort = advertisedPort;
            Player = player;
            Session = session;
            _socket = socket;
            _codec = new MovementDatagramCodec(number, key, isServer: true);
        }

        internal uint ConnectionNumber { get; }

        internal byte[] Key { get; }

        internal ushort AdvertisedPort { get; }

        internal Player Player { get; }

        internal IZoneSession Session { get; }

        internal bool IsAlive(double nowMs)
            => Volatile.Read(ref _client) != null && nowMs - Interlocked.Read(ref _heardMs) < AliveMs;

        /// <summary>
        /// Opens a datagram that proves itself. The newest one also says where to send: a player's router may give the
        /// connection another port at any time.
        /// </summary>
        internal bool TryOpen(ReadOnlySpan<byte> datagram, Span<byte> payload, SocketAddress from, double nowMs,
            out MovementDatagramKind kind, out int length)
        {
            if (!_codec.TryOpen(datagram, payload, out kind, out length, out bool newest))
                return false;
            Interlocked.Exchange(ref _heardMs, (long)nowMs);
            if (newest && !from.Equals(_client))
            {
                var copy = new SocketAddress(from.Family, from.Size);
                from.Buffer.Span[..from.Size].CopyTo(copy.Buffer.Span);
                Volatile.Write(ref _client, copy);
            }

            return _limit.TryTake();
        }

        internal void Pong(ReadOnlySpan<byte> clientTime, uint serverTime)
        {
            lock (_sending)
            {
                _writer.Reset();
                _writer.WriteBytes(clientTime);
                _writer.WriteUInt32(serverTime);
                SendWritten(MovementDatagramKind.Pong);
            }
        }

        /// <summary>False when it did not go out: the caller sends it by TCP.</summary>
        internal bool Send(MovementDatagramKind kind, Action<PacketWriter> write)
        {
            lock (_sending)
            {
                _writer.Reset();
                write(_writer);
                return SendWritten(kind);
            }
        }

        bool SendWritten(MovementDatagramKind kind)
        {
            SocketAddress? client = Volatile.Read(ref _client);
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
