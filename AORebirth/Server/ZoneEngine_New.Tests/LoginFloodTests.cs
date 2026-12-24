using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;

using AORebirth.Core.Components;

using Cell.Core;

using LoginEngine.CoreClient;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using SmokeLounge.AOtomation.Messaging.Messages;

namespace ZoneEngine_New.Tests;

/// <summary>
/// The login server hands every message to a queue its database work empties. A client flooding it grew that queue, and
/// the receive buffers behind it, without end. Messages come over a real socket through the login client itself.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class LoginFloodTests
{
    [TestMethod, Timeout(30000)]
    [DataRow(false)]
    [DataRow(true)]
    public void AFloodingLoginClientIsDisconnectedBeforeItsQueueGrows(bool unknownMessages)
    {
        using var world = new World(unknownMessages);
        var message = new byte[32];

        for (int i = 0; i < 400 && !world.Client.Gone; i++)
        {
            int handled = world.Serializer.Seen;
            if (!world.TrySend(message))
                break;
            // One message a read, as the login client reads them.
            SpinWait.SpinUntil(() => world.Serializer.Seen > handled || world.Client.Gone, TimeSpan.FromSeconds(2));
        }

        Assert.IsTrue(SpinWait.SpinUntil(() => world.Client.Gone, TimeSpan.FromSeconds(3)), "the flooding client is disconnected");
        Assert.IsTrue(world.Bus.Published.Count <= 100, "its queue stayed small: " + world.Bus.Published.Count);
    }

    [TestMethod, Timeout(30000)]
    public void AnOrdinaryLoginIsHeardInFullAndLeavesNoReceiveBufferBehind()
    {
        using var world = new World(unknownMessages: false);
        int before = -1;

        // Login, password, and a player clicking through forty random names.
        for (int i = 0; i < 42; i++)
        {
            int handled = world.Serializer.Seen;
            Assert.IsTrue(world.TrySend(new byte[32]));
            Assert.IsTrue(SpinWait.SpinUntil(() => world.Serializer.Seen > handled, TimeSpan.FromSeconds(2)));
            if (i == 1)
                before = World.BuffersInUse();
        }

        Assert.IsFalse(world.Client.Gone, "an ordinary player stays connected");
        Assert.AreEqual(42, world.Bus.Published.Count, "and every message is handled");
        Assert.IsTrue(SpinWait.SpinUntil(() => World.BuffersInUse() <= before + 2, TimeSpan.FromSeconds(2)),
            "receive buffers go back to the pool: " + before + " in use, then " + World.BuffersInUse());
    }

    sealed class World : IDisposable
    {
        readonly Socket _peer;
        readonly Server _server = new();
        internal readonly Serializer Serializer;
        internal readonly RecordingBus Bus = new();
        internal readonly RecordingLoginClient Client;

        internal World(bool unknownMessages)
        {
            Serializer = new Serializer(unknownMessages);
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            _peer = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, SendTimeout = 2000 };
            _peer.Connect(listener.LocalEndPoint!);
            Client = new RecordingLoginClient(_server, Serializer, Bus, listener.Accept());
            Client.BeginReceive();
        }

        internal bool TrySend(byte[] message)
        {
            try { return _peer.Send(message) == message.Length; }
            catch (SocketException) { return false; }
        }

        internal static int BuffersInUse()
            => ((BufferManager)typeof(ClientBase).GetField("Buffers", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!
                .GetValue(null)!).UsedSegmentCount;

        public void Dispose()
        {
            Client.Dispose();
            _peer.Dispose();
            _server.Dispose();
        }
    }

    sealed class RecordingLoginClient : Client
    {
        internal RecordingLoginClient(ServerBase server, IMessageSerializer serializer, IBus bus, Socket socket)
            : base(server, serializer, bus)
        {
            _tcpSock.Dispose();
            _tcpSock = socket;
        }

        internal bool Gone => _tcpSock == null;
    }

    sealed class Serializer(bool unknown) : IMessageSerializer
    {
        int _seen;
        internal int Seen => Volatile.Read(ref _seen);

        public Message Deserialize(byte[] buffer)
        {
            Interlocked.Increment(ref _seen);
            return unknown ? null! : new Message();
        }

        public byte[] Serialize(Message message) => throw new NotSupportedException();
    }

    sealed class RecordingBus : IBus
    {
        internal readonly ConcurrentQueue<object> Published = new();
        public void Publish(object message) => Published.Enqueue(message);
        public IDisposable Subscribe<T>(Action<T> action) => throw new NotSupportedException();
    }

    sealed class Server : ServerBase
    {
        protected override IClient CreateClient(IPAddress address) => throw new NotSupportedException();
        protected override void OnReceiveUDP(int numBytes, byte[] buf, IPEndPoint ip) => throw new NotSupportedException();
        protected override void OnSendTo(IPEndPoint clientIP, int numBytes) => throw new NotSupportedException();
        public Server() => _running = true;
    }
}
