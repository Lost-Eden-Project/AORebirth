namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.WorldSimulation;

using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #1244, Shivering Pete's tube in Penumbra: the dig spot (Collision Spawn Shovel 269490) marks a player who carries
/// the Shovel Attunement with Location Achieved for 1.8 s, and the Shovel X-6000 gives the tube only while that runs. The
/// spot marked a player only on crossing its ring, 9.7 m out, so whoever walked on to the coordinates and dug there was
/// told it was the wrong place. Runs the real items and nanos (AO_REBIRTH_GAMEDATA_PATH) through the trigger pass.
/// </summary>
[TestClass]
public sealed class WhileInsideDigSpotTests
{
    const int PenumbraValley = 4321;
    const int DigSpot = 269490;
    const int Shovel = 269492;
    const int Attunement = 269487;
    const int LocationAchieved = 269489;
    static readonly Vector3 Spot = new(2446.29, 70, 1609.94);

    [TestMethod]
    public void WhoWalksToTheCoordinatesAndWaitsCanStillDig()
    {
        using var rig = new Rig(whileInside: true);
        rig.Attune();

        rig.WalkToTheSpot();
        rig.Stand(seconds: 4);

        Assert.IsTrue(rig.ShovelFindsTheTube(), "4 s after crossing the ring the shovel still finds the spot");
        Assert.AreEqual(1, rig.Beeps, "the shovel beeps once, on arriving");
    }

    /// <summary>EXPLOIT guard: digging ends the mark (Location Achieved End), and standing there does not bring it back.</summary>
    [TestMethod]
    public void OneAttunementDigsOnce()
    {
        using var rig = new Rig(whileInside: true);
        rig.Attune();
        rig.WalkToTheSpot();
        Assert.IsTrue(rig.ShovelFindsTheTube());

        rig.Dig();
        rig.Stand(seconds: 4);

        Assert.IsFalse(rig.ShovelFindsTheTube(), "a second tube needs Pete's attunement again");
    }

    [TestMethod]
    public void ASpotThatDoesNotAskForItStillFiresOnceAVisit()
    {
        using var rig = new Rig(whileInside: false);
        rig.Attune();

        rig.WalkToTheSpot();
        Assert.IsTrue(rig.ShovelFindsTheTube(), "marked on crossing the ring");
        rig.Stand(seconds: 2.5);

        Assert.IsFalse(rig.ShovelFindsTheTube());
    }

    [TestMethod]
    public void TheMarkEndsSoonAfterLeavingTheSpot()
    {
        using var rig = new Rig(whileInside: true);
        rig.Attune();
        rig.WalkToTheSpot();
        rig.Stand(seconds: 1.5);

        rig.Player.Position = new Vector3(Spot.x + 40, Spot.y, Spot.z);
        rig.Stand(seconds: 2.5);

        Assert.IsFalse(rig.ShovelFindsTheTube(), "the tube is only at the spot");
    }

    [TestMethod]
    public void WithoutTheAttunementTheSpotDoesNothing()
    {
        using var rig = new Rig(whileInside: true);
        rig.WalkToTheSpot();
        rig.Stand(seconds: 1.5);
        Assert.IsFalse(rig.ShovelFindsTheTube());
        Assert.AreEqual(0, rig.Beeps);
    }

    [TestMethod]
    public void ADeadPlayerLyingOnTheSpotIsNotMarked()
    {
        using var rig = new Rig(whileInside: true);
        rig.Attune();
        rig.WalkToTheSpot();
        rig.Player.Stats.Set(CharacterStat.Health, 0);
        Assert.IsTrue(rig.Player.IsDead, "fixture");
        rig.Stand(seconds: 2.5);
        Assert.IsFalse(rig.ShovelFindsTheTube());
    }

    /// <summary>EXPLOIT guard: an item, credits or a text on the same event never repeats, whatever the script asks for.</summary>
    [TestMethod]
    public void OnlyNanosRepeat()
    {
        var events = new ItemTemplate { Id = DigSpot, Quality = 1, Name = "Giver" };
        events.SpellList[EventType.OnEnter] =
        [
            Row(FunctionType.SpawnItem, "ANJR", 1, 0),
            Row(FunctionType.SystemText, "Here.", 0, 0),
            Row(FunctionType.Set, (int)CharacterStat.Cash, 5)
        ];
        using var zone = new RealDataZone(PenumbraValley);
        using PlayfieldWorldSimulation world = PlayfieldWorldSimulation.Create(PenumbraValley, new PlayfieldGeometryData(), null,
            DestinationsCatalog.Instance, zone.Data, new StubLogger());
        var identity = new Identity { Type = IdentityType.Terminal, Instance = 77 };

        Assert.IsTrue(world.RegisterVicinityDynel(identity, events, 0, 0, 0, whileInside: true));

        Assert.AreEqual(1, world.VicinityTriggerCount, "it still fires once a visit");
        Assert.AreEqual(0, world.WhileInsideTriggerCount, "nothing on it may repeat");

        static ItemSpell Row(FunctionType function, params object[] arguments) => new()
        {
            FunctionType = (int)function, Target = (int)ItemTarget.Wearer, TickCount = 1, Arguments = [.. arguments],
            Requirements = new List<ItemRequirement>()
        };
    }

    /// <summary>EXPLOIT guard: a nano that does something when it lands is cast once a visit, flag or not.</summary>
    [TestMethod]
    public void ANanoWithFunctionsOfItsOwnIsNotRepeated()
    {
        const int enhancedCoffee = 301124;
        using var rig = new Rig(whileInside: true, castsInstead: enhancedCoffee);
        rig.WalkToTheSpot();
        Assert.AreEqual(1, rig.TimesCast(enhancedCoffee), "cast on arriving");
        rig.Stand(seconds: 2.5);
        Assert.AreEqual(1, rig.TimesCast(enhancedCoffee), "and not again");
    }

    sealed class Rig : IDisposable
    {
        readonly RealDataZone _zone = new(PenumbraValley);
        readonly PlayfieldWorldSimulation _world;
        readonly RecordingZoneSession _session;

        internal Rig(bool whileInside, int castsInstead = 0)
        {
            ItemTemplate events = _zone.Items.CreateTemplate(DigSpot, DigSpot, 1);
            if (!events.SpellList.ContainsKey(EventType.OnEnter))
                Assert.Inconclusive("The runtime items.dat lacks the dig spot " + DigSpot + ".");
            if (castsInstead != 0)
            {
                events = new ItemTemplate { Id = DigSpot, Quality = 1, Name = "Spot" };
                events.SpellList[EventType.OnEnter] =
                [
                    new ItemSpell
                    {
                        FunctionType = (int)FunctionType.CastNano, Target = (int)ItemTarget.Wearer, TickCount = 1,
                        Arguments = [castsInstead], Requirements = new List<ItemRequirement>()
                    }
                ];
            }

            _world = PlayfieldWorldSimulation.Create(PenumbraValley, new PlayfieldGeometryData(), null,
                DestinationsCatalog.Instance, _zone.Data, new StubLogger());
            _zone.Playfield.WorldAccess.Instance = _world;
            Assert.IsTrue(_world.RegisterVicinityDynel(new Identity { Type = IdentityType.Terminal, Instance = 5000001 },
                events, Spot.xf, Spot.yf, Spot.zf, whileInside));
            Player = _zone.Player(200);
            Player.Stats.Set(CharacterStat.MaxNCU, 500);
            _session = (RecordingZoneSession)Player.Session!;
        }

        internal Player Player { get; }

        internal int Beeps => _session.Sent.Count(body => body.GetType().Name.Contains("Feedback", StringComparison.Ordinal));

        internal int TimesCast(int nanoId) => _session.Sent.OfType<CharacterActionMessage>()
            .Count(m => m.Action == CharacterActionType.SetNanoDuration && m.Target.Instance == nanoId);

        internal void Attune()
        {
            Assert.IsTrue(NanoRuntime.TryApplyImmediate(Player, Player, Attunement, _zone.Items, new StubInventoryRepository(), DateTime.UtcNow));
            _session.Sent.Clear();
        }

        /// <summary>In from 40 m off at a run, across the ring, to the coordinates.</summary>
        internal void WalkToTheSpot()
        {
            for (double left = 40; left > 0; left -= 1.5)
            {
                Player.Position = new Vector3(Spot.x + left, Spot.y, Spot.z);
                _world.TickSoftTriggers(_zone.Playfield, 0.1);
            }

            Player.Position = new Vector3(Spot.x, Spot.y, Spot.z);
            _world.TickSoftTriggers(_zone.Playfield, 0.1);
        }

        internal void Stand(double seconds)
        {
            DateTime end = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < end)
            {
                _world.TickSoftTriggers(_zone.Playfield, 0.05);
                NanoRuntime.Tick(Player, DateTime.UtcNow);
                Thread.Sleep(50);
            }
        }

        /// <summary>What the shovel casts on its user as it gives the tube.</summary>
        internal void Dig()
        {
            ItemSpell end = _zone.Items.CreateTemplate(Shovel, Shovel, 1).SpellList[EventType.OnUse]
                .Single(row => row.Is(FunctionType.CastNano));
            Assert.IsTrue(NanoCastFunctions.TryExecute(Player, null, end, _zone.Items, new StubInventoryRepository()));
        }

        /// <summary>The criteria on the Shovel X-6000's own SpawnItem (the tube).</summary>
        internal bool ShovelFindsTheTube()
        {
            Assert.IsTrue(Player.Buffs.Count(buff => buff.Id == LocationAchieved) <= 1, "one mark at a time");
            ItemSpell tube = _zone.Items.CreateTemplate(Shovel, Shovel, 1).SpellList[EventType.OnUse]
                .Single(row => row.Is(FunctionType.SpawnItem));
            return ItemTemplate.MeetsRequirements(tube.Requirements, stat => Player.Stats.Get(stat), Player.ResolveRequirement);
        }

        public void Dispose()
        {
            _world.Dispose();
            _zone.Dispose();
        }
    }
}
