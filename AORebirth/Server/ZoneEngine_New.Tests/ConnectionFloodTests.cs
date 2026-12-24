using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using Cell.Core;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ZoneEngine_New.Tests;

/// <summary>
/// A client sending faster than it is read, or a burst of connections, must not nest one read or accept inside the
/// last: the login and chat servers ended with a stack overflow. Real sockets on the loopback, through the engines' own
/// connection classes.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ConnectionFloodTests
{
    // An ordinary read is under 40 frames deep; the nested ones passed this within a hundred reads.
    const int DeepStack = 200;

    [TestMethod, Timeout(30000)]
    public void AFloodingClientIsReadWithoutTheStackGrowing()
    {
        using var pair = new ClientSendTests.LoopbackPair();
        using var server = new FloodServer();
        using var client = new DepthClient(server, pair.Sender);
        var payload = new byte[64 * 1024];
        Task sender = Task.Run(() =>
        {
            try
            {
                while (!client.Done.IsSet)
                    pair.Peer.Send(payload);
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        });

        client.BeginReceive();
        bool finished = client.Done.Wait(TimeSpan.FromSeconds(20));
        client.Dispose();
        pair.Peer.Dispose();
        sender.Wait(TimeSpan.FromSeconds(5));

        Assert.IsTrue(finished, "the flood was read");
        Assert.IsTrue(client.MaximumFrames < DeepStack, "reads nested " + client.MaximumFrames + " frames deep after " + client.Reads + " reads");
        Assert.AreEqual(DepthClient.EnoughReads, client.Reads);
    }

    [TestMethod, Timeout(30000)]
    public void ABurstOfConnectionsIsAcceptedWithoutTheStackGrowing()
    {
        const int waiting = 150;
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(waiting + 10);
        var peers = new List<Socket>();
        using var server = new FloodServer();
        try
        {
            for (int i = 0; i < waiting; i++)
            {
                var peer = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                peer.Connect(listener.LocalEndPoint!);
                peers.Add(peer);
            }

            server.AcceptFrom(listener);

            Assert.IsTrue(SpinWait.SpinUntil(() => server.Created >= waiting, TimeSpan.FromSeconds(10)),
                "every waiting connection was accepted: " + server.Created);
            Assert.IsTrue(server.MaximumFrames < DeepStack, "accepts nested " + server.MaximumFrames + " frames deep");

            // The listener still takes a connection that comes later, and hears it.
            var late = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            peers.Add(late);
            late.Connect(listener.LocalEndPoint!);
            late.Send(new byte[] { 1 });
            Assert.IsTrue(SpinWait.SpinUntil(() => server.Created == waiting + 1 && server.Last!.Reads == 1, TimeSpan.FromSeconds(5)),
                "a later connection is accepted and read");
        }
        finally
        {
            server.StopAccepting();
            foreach (Socket peer in peers)
                peer.Dispose();
        }
    }

    sealed class DepthClient : ClientBase
    {
        internal const int EnoughReads = 3000;
        internal readonly ManualResetEventSlim Done = new();
        internal int Reads;
        internal int MaximumFrames;

        internal DepthClient(FloodServer server, Socket? socket = null) : base(server)
        {
            if (socket == null)
                return;
            _tcpSock.Dispose();
            _tcpSock = socket;
        }

        protected override bool OnReceive(BufferSegment buffer)
        {
            if (Done.IsSet)
                return true;
            Reads++;
            MaximumFrames = Math.Max(MaximumFrames, new StackTrace(false).FrameCount);
            // Stops before the stack runs out, so a nesting read fails the test instead of ending the test process.
            if (Reads == EnoughReads || MaximumFrames >= DeepStack)
                Done.Set();
            return true;
        }
    }

    sealed class FloodServer : ServerBase
    {
        int _created;
        internal int MaximumFrames;
        internal volatile DepthClient? Last;
        internal int Created => Volatile.Read(ref _created);

        internal void AcceptFrom(Socket listener)
        {
            _tcpListen = listener;
            _running = true;
            StartAccept(null!);
        }

        internal void StopAccepting()
        {
            Socket? listener = _tcpListen;
            _running = false;
            _tcpListen = null!;
            listener?.Dispose();
            RemoveAllClients();
        }

        protected override IClient CreateClient(IPAddress address)
        {
            int frames = new StackTrace(false).FrameCount;
            if (frames > MaximumFrames)
                MaximumFrames = frames;
            var client = new DepthClient(this);
            Last = client;
            Interlocked.Increment(ref _created);
            return client;
        }

        protected override void OnReceiveUDP(int numBytes, byte[] buf, IPEndPoint ip) => throw new NotSupportedException();
        protected override void OnSendTo(IPEndPoint clientIP, int numBytes) => throw new NotSupportedException();
    }
}
