namespace ZoneEngine_New.Tests;

using System;
using System.Linq;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #640: a trader's drain is a launcher (85845) whose OnUse casts the drain itself (301418) on the target and the
/// trader's bonus (85817) on the trader, all of one strain. The target rolled its strain resist for the launcher and
/// again for the drain, so a cast that said it landed, and paid the trader, could leave the target undrained.
/// </summary>
[TestClass]
public sealed class LauncherResistRollTests
{
    const int Launcher = 85845;
    const int Drain = 301418;
    const int Bonus = 85817;
    const int DrainStrain = 136;
    const int OtherStrain = 137;
    const int Resist = 158367;
    const int Casts = 120;

    static readonly DateTime Start = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void ADrainThatSaysItLandedAlwaysDrains()
    {
        (int landed, int drained, int paid) = CastMany(childStrain: DrainStrain, resistedStrain: DrainStrain, percent: 50);

        Assert.IsTrue(landed is > 20 and < 100, "about half are resisted: " + landed + " of " + Casts);
        Assert.AreEqual(landed, drained, "each cast that landed drained its target");
        Assert.AreEqual(landed, paid, "and paid the trader; a resisted one did neither");
    }

    /// <summary>A child of another strain is its own effect: what the target resists of that line still counts.</summary>
    [TestMethod]
    public void AChildOfAnotherLineStillRollsItsOwnResist()
    {
        (int landed, int drained, _) = CastMany(childStrain: OtherStrain, resistedStrain: OtherStrain, percent: 100);

        Assert.AreEqual(Casts, landed, "nothing resists the launcher's own line");
        Assert.AreEqual(0, drained, "the target resists the child's line every time");
    }

    /// <summary>A nano landed without a cast (an item or proc) has rolled nothing yet: the target still resists it.</summary>
    [TestMethod]
    public void ANanoLandedWithoutACastStillRolls()
    {
        using var world = new World(DrainStrain);
        world.ResistStrain(DrainStrain, 100);

        Assert.IsFalse(NanoRuntime.TryApplyImmediate(world.Trader, world.Monster, Drain, world.Items,
            new StubInventoryRepository(), Start));
        Assert.IsFalse(world.Monster.TryGetBuff(Drain, out _));
    }

    /// <summary>
    /// The same strain as the landing around it does not spare an area child: each character an area catches rolls its
    /// own resist. The target resists half; the launcher landed, so the area's child must still be resisted at times.
    /// </summary>
    [TestMethod]
    public void AnAreaChildOfTheSameLineStillRollsForEachCharacter()
    {
        (int landed, int drained, _) = CastMany(DrainStrain, DrainStrain, 50, area: true);

        Assert.IsTrue(landed > 20, "landed " + landed);
        Assert.IsTrue(drained < landed, "drained " + drained + " of " + landed);
    }

    static (int Landed, int Drained, int Paid) CastMany(int childStrain, int resistedStrain, int percent, bool area = false)
    {
        using var world = new World(childStrain, area);
        world.ResistStrain(resistedStrain, percent);
        int landed = 0;
        int drained = 0;
        int paid = 0;
        for (int i = 0; i < Casts; i++)
        {
            DateTime now = Start.AddMinutes(i);
            world.Session.Sent.Clear();
            world.Trader.BeginNanoCast(new PendingNanoCast(world.LauncherSpell, world.Monster.Identity, 0, 100, now));
            NanoRuntime.Tick(world.Trader, now.AddSeconds(2));

            if (world.Session.Sent.OfType<FeedbackMessage>().Any(m => m.MessageId == ClientFeedback.NanoExecutedSuccessfully))
                landed++;
            if (world.Monster.TryGetBuff(Drain, out _))
                drained++;
            if (world.Trader.TryGetBuff(Bonus, out _))
                paid++;
            NanoRuntime.StripBuff(world.Monster, Drain);
            NanoRuntime.StripBuff(world.Trader, Bonus);
        }

        return (landed, drained, paid);
    }

    sealed class World : IDisposable
    {
        readonly ServiceProvider _services;

        internal World(int childStrain, bool area = false)
        {
            LauncherSpell = TestNanos.Create(Launcher, durationCentiseconds: 0, can: CanFlags.ApplyOnHostile, attackDelay: 100,
                strain: DrainStrain, modifiers:
                [
                    area
                        ? new ItemSpell
                        {
                            FunctionType = (int)FunctionType.AreaCastNano, Target = (int)ItemTarget.Target, TickCount = 1,
                            Arguments = [Drain, 10]
                        }
                        : CastNano(Drain, ItemTarget.Target),
                    CastNano(Bonus, ItemTarget.User)
                ]);
            Items = new StubItemBuilder()
                .Add(LauncherSpell)
                .Add(TestNanos.Create(Drain, durationCentiseconds: 30000, can: CanFlags.ApplyOnHostile, strain: childStrain))
                .Add(TestNanos.Create(Bonus, durationCentiseconds: 30000, can: CanFlags.ApplyOnSelf | CanFlags.ApplyOnFriendly,
                    strain: DrainStrain));
            var registry = new DynelRegistry();
            _services = new ServiceCollection()
                .AddSingleton(registry)
                .AddSingleton(new PlayfieldLocality(4582, null))
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton<IItemBuilder>(Items)
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .BuildServiceProvider();
            Playfield playfield = BarePlayfield.Create(4582, _services);

            Trader = TestWorld.CreatePlayer(1);
            Trader.Playfield = playfield;
            Trader.Position = new Vector3(0, 0, 0);
            Trader.Stats.Set(CharacterStat.MaxNCU, 100);
            Trader.Stats.Set(CharacterStat.MaxHealth, 100);
            Trader.Stats.Set(CharacterStat.Health, 100);
            Session = new RecordingZoneSession { State = SessionState.InPlay };
            Session.BindPlayer(Trader);
            Trader.Session = Session;
            Trader.TryAddUploadedNano(Launcher);
            registry.Register(Trader);

            Monster = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 2 }, Items)
            {
                Playfield = playfield, Attackable = true, Position = new Vector3(1, 0, 0)
            };
            Monster.Stats.Set(CharacterStat.Side, 3);
            Monster.Stats.Set(CharacterStat.MaxHealth, 100000);
            Monster.Stats.Set(CharacterStat.Health, 100000);
            Monster.Stats.Set(CharacterStat.MaxNCU, 100);
            registry.Register(Monster);
        }

        internal NanoSpell LauncherSpell { get; }

        internal StubItemBuilder Items { get; }

        internal Player Trader { get; }

        internal NpcCharacter Monster { get; }

        internal RecordingZoneSession Session { get; }

        /// <summary>A lasting buff on the monster that resists the strain, as Tarasque's worn items do.</summary>
        internal void ResistStrain(int strain, int percent)
        {
            NanoSpell resist = TestNanos.Create(Resist, durationCentiseconds: 100_000_000, ncuCost: 1,
                can: CanFlags.ApplyOnFriendly | CanFlags.ApplyOnSelf,
                modifiers: [new ItemSpell { FunctionType = (int)FunctionType.ResistNanoStrain, Arguments = [strain, percent] }]);
            Assert.AreEqual(BuffApplyDecision.Apply, Monster.TryApplyBuff(resist, Monster.Identity, Start, out _, out _));
            Assert.AreEqual(percent, Monster.NanoStrainResistPercent(strain));
        }

        public void Dispose() => _services.Dispose();

        static ItemSpell CastNano(int nanoId, ItemTarget target)
            => new() { FunctionType = (int)FunctionType.CastNano, Target = (int)target, TickCount = 1, Arguments = [nanoId] };
    }
}
