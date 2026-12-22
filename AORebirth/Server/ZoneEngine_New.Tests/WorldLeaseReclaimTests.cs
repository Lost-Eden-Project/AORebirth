namespace ZoneEngine_New.Tests;

using System;
using System.Linq;
using System.Net;

using AORebirth.World.Contracts.V1;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using WorldEngine;
using WorldEngine.State;

/// <summary>
/// A zone World lost sight of registers again and asserts the characters it still has in memory. It gets one back only
/// when nobody owned the character since: handing a character that played on elsewhere back to the old zone lets that zone
/// save its older memory over the newer rows, which returns items the player has traded away in between.
/// </summary>
[TestClass]
public sealed class WorldLeaseReclaimTests
{
    const int Character = 4711;

    long _now = 1_000_000;

    [TestMethod]
    public void ACharacterAnotherZoneOwnedSinceIsNotGivenBack()
    {
        WorldState world = World();
        ServiceInstance a = Zone(world, "zone-a", 7501, out _);
        LeaseToken old = Acquire(world, a);
        Lose(world);

        ServiceInstance b = Zone(world, "zone-b", 7502, out _);
        LeaseToken newer = Acquire(world, b);
        Assert.IsTrue(world.Release(b, new ReleaseRequest { CharacterId = Character, Token = newer }).Ok);

        Zone(world, "zone-a", 7501, out RegisterAccepted accepted, Held(old));
        Assert.AreEqual(0, accepted.Leases.Count, "the stale zone must not own the character again");
        Assert.AreEqual(Character, accepted.LostLeases.Single().CharacterId, "it is told to let the character go");
        Assert.AreEqual(newer.Epoch, old.Epoch, "all of it inside one World epoch");
    }

    [TestMethod]
    public void ACharacterStillOwnedElsewhereIsNotGivenBack()
    {
        WorldState world = World();
        LeaseToken old = Acquire(world, Zone(world, "zone-a", 7501, out _));
        Lose(world);
        Acquire(world, Zone(world, "zone-b", 7502, out _));

        Zone(world, "zone-a", 7501, out RegisterAccepted accepted, Held(old));
        Assert.AreEqual(0, accepted.Leases.Count);
        Assert.AreEqual(1, accepted.LostLeases.Count);
    }

    /// <summary>A zone that only dropped out of sight keeps its players: nobody is thrown out for a network blip.</summary>
    [TestMethod]
    public void AZoneThatOnlyBlippedGetsItsCharactersBack()
    {
        WorldState world = World();
        LeaseToken token = Acquire(world, Zone(world, "zone-a", 7501, out _));
        for (int blip = 0; blip < 3; blip++)
        {
            Lose(world);
            Zone(world, "zone-a", 7501, out RegisterAccepted accepted, Held(token));
            Assert.AreEqual(1, accepted.Leases.Count, "blip " + blip);
            Assert.AreEqual(0, accepted.LostLeases.Count, "blip " + blip);
            token = accepted.Leases.Single().Token;
        }
    }

    /// <summary>A restarted World knows no tokens: inside its recovery window every zone keeps the characters it has.</summary>
    [TestMethod]
    public void AfterAWorldRestartZonesKeepTheirCharacters()
    {
        WorldState first = World();
        LeaseToken token = Acquire(first, Zone(first, "zone-a", 7501, out _));
        _now += 1000;
        System.Threading.Thread.Sleep(20); // the epoch is the wall clock's millisecond World started in
        WorldState restarted = World(recovered: false);
        Zone(restarted, "zone-a", 7501, out RegisterAccepted accepted, Held(token));
        Assert.AreEqual(1, accepted.Leases.Count);
    }

    WorldState World(bool recovered = true)
    {
        var world = new WorldState(new WorldOptions
        {
            ListenAddress = IPAddress.Loopback,
            Port = 7600,
            StatusPort = 0,
            LeaseTtl = TimeSpan.FromSeconds(60),
            LeaseGrace = TimeSpan.FromSeconds(5),
            Heartbeat = TimeSpan.FromSeconds(1),
            HandoffLifetime = TimeSpan.FromSeconds(30),
            Token = string.Empty
        }, NullLogger<WorldState>.Instance, () => _now);
        if (recovered)
        {
            _now += 600_000;
            Assert.IsFalse(world.IsRecovering);
        }

        return world;
    }

    /// <summary>World hears nothing until every instance has expired.</summary>
    void Lose(WorldState world)
    {
        _now += 600_000;
        world.Sweep();
    }

    static LeaseAssertion Held(LeaseToken token) => new() { CharacterId = Character, Token = token, PlayfieldId = 4582, Name = "Trader" };

    static LeaseToken Acquire(WorldState world, ServiceInstance zone)
    {
        ServiceLeaseReply reply = world.AcquireService(zone, new ServiceLeaseRequest { CharacterId = Character });
        Assert.IsTrue(reply.Accepted, reply.Reason);
        return reply.Token;
    }

    ServiceInstance Zone(WorldState world, string name, uint port, out RegisterAccepted accepted, params LeaseAssertion[] held)
    {
        var instance = new ServiceInstance(name, ServiceRole.RoleZone, Guid.NewGuid().ToString("N"), _now);
        var register = new Register
        {
            Role = ServiceRole.RoleZone,
            Instance = name,
            Game = new Endpoint { Address = "127.0.0.1", Port = port },
            Build = "build",
            GameData = "gamedata",
            Ready = true
        };
        register.Leases.AddRange(held);
        accepted = world.Register(instance, register);
        return instance;
    }
}
