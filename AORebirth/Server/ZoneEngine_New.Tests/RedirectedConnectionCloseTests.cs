namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using LostEden.Protocol.GameData;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Pets;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.Trade;
using ZoneEngine_New.Core.World;
using ZoneEngine_New.Core.WorldSimulation;

using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug 1326 (Lost Eden, 2026-12-29): every zone change moves the client to a new connection. The old one was left for
/// the client to close; one player's closes never arrived, so after 32 zone changes their address was at the zone
/// server's connection limit and every login ended in "Connection lost" until the dead connections were dropped by hand.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class RedirectedConnectionCloseTests
{
    const int ConnectionsPerAddress = 32;

    [TestMethod]
    public async Task ZoningPastTheConnectionLimitLeavesOnlyTheCurrentConnectionOpen()
    {
        TimeSpan delay = ZoneSession.RedirectedCloseDelay;
        ZoneSession.RedirectedCloseDelay = TimeSpan.FromMilliseconds(200);
        using var stop = new CancellationTokenSource();
        var clients = new List<Socket>();
        var sessions = new List<ZoneSession>();
        var loops = new List<Task>();
        try
        {
            using var world = new Worlds();
            Playfield here = world.Create(500), there = world.Create(501);
            Player player = world.Player(here, 1);

            async Task<ZoneSession> Connect()
            {
                (Socket client, Socket server) = await SocketPair();
                var session = new ZoneSession(Guid.NewGuid(), server, new ZoneMessageCodec(), Blank<ZoneMessageDispatcher>(), new StubLogger());
                session.BindZoneHandoff(1, 11, 22, world.Redirects);
                player.EnterOnline(session);
                session.State = SessionState.InPlay;
                clients.Add(client);
                sessions.Add(session);
                loops.Add(session.RunAsync(stop.Token));
                return session;
            }

            ZoneSession current = await Connect();
            for (int i = 0; i < ConnectionsPerAddress + 8; i++)
            {
                Assert.IsTrue(current.TransferToPlayfield(there, new Vector3(8, 0, 0)));
                world.Drain(here);
                world.Drain(there);
                Assert.AreSame(there, player.Playfield, "The zone change went through.");
                Assert.IsFalse(current.IsClosed, "The client gets time to read the redirect.");
                current = await Connect(); // The client never closes the connection it left.
                (here, there) = (there, here);
            }

            DateTime until = DateTime.UtcNow.AddSeconds(10);
            while (sessions.Count(s => !s.IsClosed) > 1 && DateTime.UtcNow < until)
                await Task.Delay(20);

            Assert.AreEqual(1, sessions.Count(s => !s.IsClosed), "Connections the character left are closed by the server.");
            Assert.IsFalse(current.IsClosed, "The connection in use stays.");
            Assert.AreSame(current, player.Session);
            Assert.AreEqual(PlayerConnectionPhase.Online, player.ConnectionPhase, "Closing the old ones is not a disconnect.");
            Assert.IsFalse(player.IsPersistenceQuarantined);
            Assert.IsTrue(await ReadToEnd(clients[0]) > 0, "The redirect arrived before the close.");
        }
        finally
        {
            ZoneSession.RedirectedCloseDelay = delay;
            foreach (ZoneSession session in sessions) session.Close();
            foreach (Socket client in clients) client.Dispose();
            await stop.CancelAsync();
            await Task.WhenAll(loops);
        }
    }

    [TestMethod]
    public async Task AClientThatVanishesWithoutClosingIsNoticed()
    {
        (Socket client, Socket server) = await SocketPair();
        using (client)
        using (server)
        {
            ZoneNetworkHost.ConfigureAccepted(server);
            Assert.IsTrue(server.NoDelay);
            Assert.AreNotEqual(0, (int)server.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
            Assert.AreEqual(60, (int)server.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!);
            Assert.AreEqual(10, (int)server.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval)!);
            Assert.AreEqual(6, (int)server.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount)!);
        }

        ZoneNetworkHost.ConfigureAccepted(server); // Already gone: must not stop the accept loop.
    }

    static async Task<(Socket Client, Socket Server)> SocketPair()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task connecting = client.ConnectAsync(listener.LocalEndPoint!);
        Socket server = await listener.AcceptAsync();
        await connecting;
        return (client, server);
    }

    static async Task<int> ReadToEnd(Socket client)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] buffer = new byte[4096];
        int total = 0;
        for (int read; (read = await client.ReceiveAsync(buffer, SocketFlags.None, timeout.Token)) > 0;)
            total += read;
        return total;
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Set(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    static object Get(object target, string name)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    /// <summary>Playfields that move a player between them on their own tick, as the engine does.</summary>
    internal sealed class Worlds : IDisposable
    {
        internal readonly ZoneRedirects Redirects = new();
        readonly PlayfieldManager _manager = Blank<PlayfieldManager>();
        readonly TradeService _trades = Blank<TradeService>();
        readonly List<ServiceProvider> _services = [];
        // Real ground: a zone change into a playfield without collision is refused.
        readonly GameDataStore _data = new(new StubLogger());
        readonly PlayfieldWorldSimulation _ground;
        readonly ZoneEngine_New.Core.Inventory.InventoryFlushService _flush;

        internal Worlds()
        {
            const int Ground = 4468;
            _ground = PlayfieldWorldSimulation.Create(Ground, _data.GetPlayfieldGeometry(Ground), _data.GetPlayfieldMetaData(Ground),
                DestinationsCatalog.Instance, _data, new StubLogger(), new ZoneEngine_New.Core.Inventory.ItemTemplateCatalog(_data, new StubLogger()));
            if (_ground.Surface == null)
                Assert.Inconclusive("Needs GameData with playfield geometry.");
            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", new Dictionary<int, Player>());
            Set(_manager, "<Teams>k__BackingField", new ZoneEngine_New.Core.Teams.TeamService(
                utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action()));
            Set(_trades, "_gate", new object());
            Set(_trades, "_byPlayer", new Dictionary<int, TradeSession>());
            _flush = new ZoneEngine_New.Core.Inventory.InventoryFlushService(new Lazy<PlayfieldManager>(() => _manager),
                DispatchProxy.Create<ZoneEngine_New.Core.Data.ICharacterCoalesceCommit, AcceptsEverySave>(), new StubLogger());
        }

        internal Playfield Create(int id)
        {
            var world = Blank<Playfield>();
            var registry = new DynelRegistry();
            var spawn = Blank<SpawnService>();
            Set(world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = id });
            Set(world, "<ResourceId>k__BackingField", id);
            Set(world, "_lifecycleSync", new Lock());
            Set(world, "_tickSync", new Lock());
            Set(world, "_inbound", new PlayfieldInboundQueue());
            Set(world, "_outgoingTransfers", new ConcurrentDictionary<PlayfieldTransfer, byte>());
            Set(world, "_incomingTransfers", new ConcurrentDictionary<PlayfieldTransfer, byte>());
            Set(world, "_phaseMoves", new ConcurrentDictionary<ZoneEngine_New.Core.Playfield.Phases.PhaseMove, byte>());
            // A fight here: combat rules ask the gas, a death rebases stats.
            Set(world, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(world, "<FightModes>k__BackingField", DistrictFightModes.None);
            Set(world, "_dynelRegistry", registry);
            Set(world, "_logger", DispatchProxy.Create<ZoneEngine_New.Core.Logging.IZoneLogger, PrintsErrors>());
            Set(world, "_playfieldManager", _manager);
            Set(spawn, "_registry", registry);
            Set(spawn, "_logger", new StubLogger());
            Set(spawn, "_playfield", world);
            Set(spawn, "_playfieldManager", _manager);
            Set(spawn, "_trades", _trades);
            Set(spawn, "_flush", _flush);
            ServiceProvider services = new ServiceCollection()
                .AddSingleton(spawn).AddSingleton(registry).AddSingleton(new PlayfieldLocality(id, null))
                .AddSingleton(new PetService(world, _data, new StubLogger())).AddSingleton(new WorldSimulationAccess { Instance = _ground })
                .AddSingleton<IGameData>(_data).AddSingleton(_trades)
                .AddSingleton(new ZoneEngine_New.Core.Inventory.InventoryMoveService(new StubLogger(), _flush,
                    Blank<ZoneEngine_New.Core.Inventory.InventoryActionService>()))
                .BuildServiceProvider();
            _services.Add(services);
            Set(world, "_serviceProvider", services);
            return world;
        }

        internal Player Player(Playfield world, int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Position = new Vector3(1, 0, 0);
            player.Rotation = new Quaternion(0, 0, 0, 1);
            player.Playfield = world;
            _manager.RegisterPlayer(player);
            world.GetRequiredService<DynelRegistry>().Register(player);
            world.GetRequiredService<PlayfieldLocality>().RegisterDynel(player);
            return player;
        }

        internal void Drain(Playfield world)
        {
            lock ((Lock)Get(world, "_tickSync"))
                ((PlayfieldInboundQueue)Get(world, "_inbound")).Drain(null!, world.GetRequiredService<SpawnService>(), world);
        }

        public void Dispose()
        {
            _flush.Dispose();
            _ground.Dispose();
            foreach (ServiceProvider services in _services) services.Dispose();
        }
    }

    /// <summary>Shows why a zone change failed: the tick only logs it.</summary>
    public class PrintsErrors : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "Error")
                Console.WriteLine(string.Join(" | ", args!));
            return null;
        }
    }

    public class AcceptsEverySave : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => method!.ReturnType is { IsValueType: true } type && type != typeof(void) ? Activator.CreateInstance(type) : null;
    }
}
