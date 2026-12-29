namespace ZoneEngine_New.Tests;

using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Network;

/// <summary>
/// What a tick queues for a client goes out in one flush. Every packet still arrives, whole and in order, and the last one
/// does not wait for another to push it out.
/// </summary>
[TestClass]
public sealed class OutboundBatchTests
{
    [TestMethod]
    [Timeout(20_000)]
    public async Task EveryPacketOfABurstAndASingleOneArriveWithoutWaitingForTheNext()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        Socket accepted = await listener.AcceptSocketAsync();
        var log = new StubLogger();
        var login = (ZoneLoginHandler)RuntimeHelpers.GetUninitializedObject(typeof(ZoneLoginHandler));
        using var lifetime = new CancellationTokenSource();
        await using var session = new ZoneSession(Guid.NewGuid(), accepted, new ZoneMessageCodec(), new ZoneMessageDispatcher(login, log), log);
        Task run = session.RunAsync(lifetime.Token);

        session.SendInitiateCompression();
        NetworkStream wire = client.GetStream();
        wire.ReadTimeout = 5000;
        await wire.ReadExactlyAsync(new byte[16]);
        await using var stream = new ZLibStream(wire, CompressionMode.Decompress);

        int sent = 0;
        ushort number = 0;
        foreach (int burst in new[] { 1, 250, 1, 1, 40 })
        {
            for (int i = 0; i < burst; i++)
                session.Send(new CharInPlayMessage { Identity = new Identity { Type = IdentityType.SimpleChar, Instance = ++sent } });

            // Nothing more is sent until all of it is here: a packet left in the compressor would stop the test.
            for (int i = sent - burst + 1; i <= sent; i++)
            {
                byte[] packet = await ReadPacketAsync(stream);
                ushort next = BinaryPrimitives.ReadUInt16BigEndian(packet);
                if (number != 0)
                    Assert.AreEqual((ushort)(number + 1), next, "the packets count on");
                number = next;
                Assert.AreEqual(i, BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(24)), "in order");
            }
        }

        session.Close();
        lifetime.Cancel();
        try { await run.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { }
    }

    static async Task<byte[]> ReadPacketAsync(Stream stream)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] header = new byte[16];
        await stream.ReadExactlyAsync(header, patience.Token);
        byte[] packet = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6))];
        header.CopyTo(packet, 0);
        await stream.ReadExactlyAsync(packet.AsMemory(16), patience.Token);
        return packet;
    }
}
