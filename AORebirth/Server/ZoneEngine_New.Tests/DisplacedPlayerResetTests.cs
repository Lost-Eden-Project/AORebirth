namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Ai;
using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Muddy Dryad cannot move, and her Dragged to the Deep (a defensive proc) throws whoever hits her some 27 m off into the
/// water. In plain sight but out of her reach, the only player (or a whole team thrown at once) was nobody to fight, so
/// she reset. MonsterCombatRules.json DisplacedGraceSeconds has her wait for them. Every throw here runs as the live one:
/// a weapon hit on her, her AddDefProc, and the nano's Teleport.
/// </summary>
[TestClass]
public sealed class DisplacedPlayerResetTests
{
    const string Hash = "MUDY";
    const int DeepAura = 268299;
    const int Deep = 268201;
    const int Dot = 900001;
    const int Hurt = 400;

    static readonly Vector3 InReach = new(102, 0, 100);
    static readonly Vector3 Water = new(124, 0, 88);

    [TestMethod]
    public void WithoutTheRuleThrowingTheOnlyPlayerResetsHer()
    {
        using var world = new World(graceSeconds: null);
        Player player = world.Player(10, InReach);
        world.HitAndThrow(player);

        world.Think(3);
        world.AssertReset("the defect: nobody in reach, so she resets");
    }

    [TestMethod]
    public void AThrownPlayerCanSwimBackToTheSameFight()
    {
        using var world = new World();
        Player player = world.Player(10, InReach);
        world.HitAndThrow(player);

        world.Think(4);
        world.AssertStillFighting(player);

        player.Position = InReach;
        world.Think(1);
        world.AssertStillFighting(player);
        Assert.AreEqual(player.Identity, world.Boss.FightingTarget, "back in reach, she attacks them again");
        Assert.AreEqual(0, world.Brain.Displaced.Count, "the wait is over once they are back");

        // Walking off by themselves after that earns nothing.
        player.Position = Water;
        world.Brain.Hate.MarkSeen(player.Identity, DateTime.UtcNow);
        world.ForgetLastChance();
        world.Think(2);
        world.AssertReset("they left her reach on their own");
    }

    [TestMethod]
    public void AWholeTeamThrownAwayDoesNotResetHer()
    {
        using var world = new World();
        Player[] team = [world.Player(10, InReach), world.Player(11, InReach), world.Player(12, InReach)];
        foreach (Player player in team)
            world.HitAndThrow(player);

        world.Think(4);
        foreach (Player player in team)
            world.AssertStillFighting(player);
    }

    [TestMethod]
    public void SheResetsWhenNobodyComesBackInTime()
    {
        using var world = new World();
        Player player = world.Player(10, InReach);
        world.HitAndThrow(player);
        world.Age(player, 29);
        world.Think(2);
        world.AssertStillFighting(player);

        world.Age(player, 2);
        world.Think(2);
        world.AssertReset("30 seconds are up");
    }

    [TestMethod]
    public void SheFightsWhoeverIsStillInReachMeanwhile()
    {
        using var world = new World();
        Player thrown = world.Player(10, InReach);
        Player other = world.Player(11, InReach);
        world.HitAndThrow(thrown);
        world.Brain.AddThreat(thrown.Identity, 10000f);
        world.Brain.AddThreat(other.Identity, 1f);

        world.Think(3);

        world.AssertStillFighting(thrown);
        Assert.AreEqual(other.Identity, world.Boss.FightingTarget, "the top threat in the water does not leave her idle");
    }

    [TestMethod]
    public void APlayerThrownWhileOutOfHerReachIsNotWaitedFor()
    {
        using var world = new World();
        Player shooter = world.Player(10, new Vector3(120, 0, 100));
        Assert.IsFalse(world.Brain.IsInAttackRange(shooter), "fixture");
        world.HitAndThrow(shooter);

        Assert.AreEqual(0, world.Brain.Displaced.Count);
        world.Think(2);
        world.AssertReset("shot from safety");
    }

    [TestMethod]
    public void ShootingHerFromTheWaterEndsTheWait()
    {
        using var world = new World();
        Player player = world.Player(10, InReach);
        world.HitAndThrow(player);

        world.Boss.ApplyDamage(player, 1, HitType.Normal);
        world.Think(1);
        world.AssertStillFighting(player, "a shot already under way does not count");

        world.Age(player, NpcBrain.DisplacedAttackLeewaySeconds + 1);
        world.Boss.ApplyDamage(player, 1, HitType.Normal);
        world.Think(1);
        world.AssertReset("no free damage from the water");
    }

    [TestMethod]
    public void BeingThrownAgainFromTheWaterDoesNotRenewTheWait()
    {
        using var world = new World();
        Player player = world.Player(10, InReach);
        world.HitAndThrow(player);
        DateTime until = world.Brain.Displaced[player.Identity].UntilUtc;

        ProcRules.OnWeaponHit(player, world.Boss, weapon: null);

        Assert.AreEqual(until, world.Brain.Displaced[player.Identity].UntilUtc);
    }

    [TestMethod]
    public void ADotAlreadyOnHerDoesNotEndTheWait()
    {
        using var world = new World();
        Player player = world.Player(10, InReach);
        DateTime now = DateTime.UtcNow;
        Assert.AreEqual(BuffApplyDecision.Apply,
            world.Boss.TryApplyBuff(NanoSpell.From(world.Items.CreateTemplate(Dot, Dot, 1)), player.Identity, now, out _, out _));
        world.HitAndThrow(player);
        world.Age(player, NpcBrain.DisplacedAttackLeewaySeconds + 1);

        int before = world.Boss.Stats.GetOrZero(CharacterStat.Health);
        NanoRuntime.Tick(world.Boss, now.AddSeconds(3));

        Assert.IsTrue(world.Boss.Stats.GetOrZero(CharacterStat.Health) < before, "fixture: the DoT ticked");
        Assert.AreEqual(1, world.Brain.Displaced.Count, "an old DoT is no attack from the water");
        Assert.IsFalse(world.Boss.TakingTicks);
    }

    [TestMethod]
    public void AThrownPlayerWhoDiesOrLeavesIsNotWaitedFor()
    {
        using var died = new World();
        Player dead = died.Player(10, InReach);
        died.HitAndThrow(dead);
        // Dead without the death itself (corpse, respawn), which needs the whole playfield.
        typeof(Character).GetField("_deathNotified", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dead, true);
        Assert.IsTrue(dead.IsDead, "fixture");
        died.Think(2);
        Assert.AreEqual(0, died.Brain.Displaced.Count, "dead");

        using var left = new World();
        Player gone = left.Player(10, InReach);
        left.HitAndThrow(gone);
        left.Remove(gone);
        left.Think(2);
        Assert.AreEqual(0, left.Brain.Displaced.Count, "gone");
        Assert.IsTrue(left.Brain.Hate.IsEmpty);
    }

    [TestMethod]
    public void AResetForgetsWhoWasThrown()
    {
        using var world = new World();
        Player player = world.Player(10, InReach);
        world.HitAndThrow(player);

        world.Brain.Evade();

        Assert.AreEqual(0, world.Brain.Displaced.Count);
    }

    sealed class World : IDisposable
    {
        readonly string _root = Path.Combine(Path.GetTempPath(), "DisplacedPlayerResetTests_" + Guid.NewGuid().ToString("N"));
        readonly ServiceProvider _services;
        readonly Playfield _playfield;

        internal Items Items { get; } = new();
        internal NpcCharacter Boss { get; }
        internal NpcBrain Brain { get; }

        internal World(double? graceSeconds = 30)
        {
            Directory.CreateDirectory(_root);
            File.WriteAllText(Path.Combine(_root, "MonsterCombatRules.json"),
                "{ \"" + Hash + "\": { \"Features\": [ \"NoMove\", \"StickyAggro\" ]"
                + (graceSeconds is { } seconds ? ", \"DisplacedGraceSeconds\": " + seconds : "") + " } }");
            Assert.IsTrue(MonsterCombatRulesCatalog.For(_root).TryGet(Hash, out MonsterCombatRules rules));

            _services = new ServiceCollection()
                .AddSingleton(new DynelRegistry())
                .AddSingleton(new PlayfieldLocality(1, null))
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton(new GameplaySettings())
                .AddSingleton<IItemBuilder>(Items)
                .AddSingleton(Fake<IInventoryRepository>(Default))
                .AddSingleton(Fake<IGameData>((method, args) => method.Name == "get_RootPath" ? _root : Default(method, args)))
                .BuildServiceProvider();
            _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set("_serviceProvider", _services);
            Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set("_lifecycleSync", new System.Threading.Lock());
            Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 4872 });
            Set("<FightModes>k__BackingField", DistrictFightModes.None);

            var home = new Vector3(100, 0, 100);
            Boss = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 1001 }, Items);
            Boss.Stats.Set(CharacterStat.MaxHealth, 1000);
            Boss.Stats.Set(CharacterStat.Health, Hurt);
            Boss.Position = home;
            Boss.MobTemplate = new MobTemplate { Hash = Hash, Features = [.. rules.Features!] };
            Place(Boss);
            Brain = NpcBrain.Create(Boss, home);
            Assert.AreEqual(BuffApplyDecision.Apply,
                Boss.TryApplyBuff(NanoSpell.From(Items.CreateTemplate(DeepAura, DeepAura, 1)), Boss.Identity, DateTime.UtcNow, out _, out _));
        }

        internal Player Player(int id, Vector3 at)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), Items) { FirstName = "P" + id };
            player.Inventory.Apply(new CharacterHydrationResult(), id, Items);
            player.Stats.Set(CharacterStat.MaxHealth, 5000);
            player.Stats.Set(CharacterStat.Health, 5000);
            player.EnterOnline(new Session());
            player.Position = at;
            Place(player);
            return player;
        }

        /// <summary>The player hits her and her proc throws them into the water.</summary>
        internal void HitAndThrow(Player player)
        {
            Brain.AddThreatFrom(player, 50f, fromDamage: true);
            ProcRules.OnWeaponHit(player, Boss, weapon: null);
            Assert.AreEqual(Water.x, player.Position.x, 0.01, "fixture: thrown");
            Assert.AreEqual(Water.z, player.Position.z, 0.01, "fixture: thrown");
            Assert.IsFalse(Brain.IsInAttackRange(player), "fixture: out of her reach");
            Assert.IsTrue(Boss.HasLineOfSightTo(player), "fixture: in plain sight");
        }

        internal void Think(int times)
        {
            for (int i = 0; i < times; i++)
            {
                ForgetLastChance();
                Boss.Tick(NpcAiRules.BrainThinkSeconds + 0.1);
            }
        }

        /// <summary>As if the 2 s grace after the last chance to hit had passed.</summary>
        internal void ForgetLastChance()
            => typeof(NpcBrain).GetField("_lastChanceUtc", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Brain, default(DateTime));

        /// <summary>As if <paramref name="seconds"/> more had passed since the throw.</summary>
        internal void Age(Player player, double seconds)
        {
            (DateTime since, DateTime until) = Brain.Displaced[player.Identity];
            Brain.Displaced[player.Identity] = (since.AddSeconds(-seconds), until.AddSeconds(-seconds));
        }

        internal void AssertStillFighting(Player player, string why = "she waits for the player she threw")
        {
            Assert.IsTrue(Brain.Hate.Contains(player.Identity), why);
            Assert.IsTrue(Boss.Stats.GetOrZero(CharacterStat.Health) <= Hurt, "no reset, no heal: " + why);
        }

        internal void AssertReset(string why)
        {
            Assert.IsTrue(Brain.Hate.IsEmpty, why);
            Assert.AreEqual(1000, Boss.Stats.GetOrZero(CharacterStat.Health), why);
        }

        internal void Remove(Character character)
        {
            _services.GetRequiredService<PlayfieldLocality>().UnregisterDynel(character);
            _services.GetRequiredService<DynelRegistry>().Unregister(character.Identity);
        }

        void Place(Character character)
        {
            character.Playfield = _playfield;
            _services.GetRequiredService<DynelRegistry>().Register(character);
            _services.GetRequiredService<PlayfieldLocality>().RegisterDynel(character);
        }

        void Set(string field, object value)
            => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

        public void Dispose()
        {
            _services.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }

    internal sealed class Items : IItemBuilder
    {
        readonly Dictionary<int, ItemTemplate> _templates = new()
        {
            [DeepAura] = Template(DeepAura, 60000, Spell(FunctionType.AddDefProc, 1, 0, 100, Deep)),
            [Deep] = Template(Deep, 0, Spell(FunctionType.Teleport, 1, 0, 124, 0, 88, 0)),
            [Dot] = Template(Dot, 6000, Spell(FunctionType.Hit, 10, 200, (int)CharacterStat.Health, -5, -5, 0)),
        };

        static ItemTemplate Template(int id, int timeExist, ItemSpell spell) => new()
        {
            Id = id, Name = "Nano " + id, Quality = 1,
            Stats = new Dictionary<CharacterStat, int> { [CharacterStat.TimeExist] = timeExist },
            SpellList = new Dictionary<EventType, List<ItemSpell>> { [EventType.OnUse] = [spell] }
        };

        static ItemSpell Spell(FunctionType function, int count, int interval, params int[] arguments) => new()
        {
            FunctionType = (int)function, Target = (int)ItemTarget.Target, TickCount = count, TickInterval = (uint)interval,
            Arguments = arguments.Cast<object>().ToList(), Requirements = []
        };

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount, InstanceId = instanceId,
                Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            => Create(lowId, highId, quality, source, stackCount);

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality)
            => _templates.TryGetValue(lowId, out ItemTemplate? template) ? template : new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Session : IZoneSession
    {
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void SendIntrazoneTeleport(Vector3 landing, AORebirth.Core.Vector.Quaternion heading, int destinationKey) { }
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) => throw new AssertFailedException("ERROR " + message);
        public void Error(Exception exception, string message) => throw new AssertFailedException("ERROR " + message + " " + exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    static object? Default(MethodInfo method, object?[]? args)
        => method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;

    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler!(targetMethod!, args);
    }

    static T Fake<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }
}
