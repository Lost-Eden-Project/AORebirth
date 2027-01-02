namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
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
using ZoneEngine_New.Core.Mobs;
using ZoneEngine_New.Core.Nanos;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Team request 238: in Dust Brigade 2 the Strange Xan Artifacts reset and healed to full in the middle of the Ground Chief
/// Aune fight, because her Pulled by the Machine teleports the players out of their short reach. MonsterCombatRules.json
/// "HoldsFight" has a tower keep its fight and its damage while a player it hates is alive on the playfield. The teleport
/// here runs as the live one: another NPC's nano function moves the player.
/// </summary>
[TestClass]
public sealed class HoldsFightTests
{
    const string Hash = "SXAD";
    const int PullAura = 900010;
    const int Pull = 900011;
    const int Full = 60000;
    const int Hurt = 24000;

    static readonly Vector3 InReach = new(102, 0, 100);
    static readonly Vector3 Pulled = new(124, 0, 88);
    static readonly Vector3 FarOff = new(400, 0, 400);

    [TestMethod]
    public void WithoutTheFeatureAPullByAnotherNpcResetsTheTower()
    {
        using var world = new World(holds: false);
        world.PullAway(world.Attacker(10, InReach));

        world.Think(3);
        world.AssertReset("the defect: nobody in its reach, so it resets in the middle of the fight");
    }

    [TestMethod]
    public void ATowerKeepsItsHealthWhenAnotherNpcTeleportsItsOnlyEnemyAway()
    {
        using var world = new World();
        Player player = world.Attacker(10, InReach);
        world.PullAway(player);

        world.Think(60);
        world.AssertHolding(player);

        player.Position = InReach;
        world.Think(1);
        world.AssertHolding(player);
        Assert.AreEqual(player.Identity, world.Tower.FightingTarget, "back in its reach, it attacks them again");
    }

    [TestMethod]
    public void ATowerShotOnlyFromOutOfItsReachKeepsTheDamage()
    {
        using (var plain = new World(holds: false))
        {
            plain.Attacker(10, Pulled);
            plain.Think(3);
            plain.AssertReset("without the feature, fought from safety it resets");
        }

        using var world = new World();
        Player player = world.Attacker(10, Pulled);
        world.Think(60);
        world.AssertHolding(player);
    }

    [TestMethod]
    public void DistanceFromTheTowerDoesNotEndTheFight()
    {
        using var world = new World();
        Player player = world.Attacker(10, InReach);
        world.Think(1);
        player.Position = FarOff;

        world.Think(60);
        world.AssertHolding(player);
    }

    [TestMethod]
    public void ItAttacksWhoeverIsInItsReachWhileTheMostHatedIsNot()
    {
        using var world = new World();
        Player shooter = world.Attacker(10, Pulled, threat: 5000f);
        Player near = world.Attacker(11, InReach, threat: 10f);

        world.Think(2);
        world.AssertHolding(shooter);
        Assert.AreEqual(near.Identity, world.Tower.FightingTarget, "the one it can hit is its target");

        near.Position = Pulled;
        world.Think(3);
        world.AssertHolding(shooter);
        world.AssertHolding(near);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ItResetsWhenItsLastEnemyDiesOrLeaves(bool leaves)
    {
        using var world = new World();
        Player first = world.Attacker(10, InReach);
        Player last = world.Attacker(11, InReach);
        world.PullAway(first);
        world.PullAway(last);
        world.Think(3);
        world.AssertHolding(last);

        world.Lose(first, leaves);
        world.Think(2);
        world.AssertHolding(last);

        world.Lose(last, leaves);
        world.Think(3);
        world.AssertReset("nobody left alive on the playfield that it hates");
    }

    [TestMethod]
    public void ItHealsByItselfAgainOnceTheFightIsOver()
    {
        using var world = new World();
        Player player = world.Attacker(10, Pulled);
        world.Think(20);
        world.AssertHolding(player);

        // Let go without a reset (a calm empties the hate list): its own regeneration runs again.
        world.Brain.ClearHate();
        world.Think(5);
        Assert.IsTrue(world.Tower.Stats.GetOrZero(CharacterStat.Health) > Hurt, "its HealDelta counts again");
    }

    [TestMethod]
    public void OnlyThePlayersHoldItNotAStrayMonster()
    {
        using var world = new World();
        NpcCharacter stray = world.Npc(1003, Pulled, "STRY");
        world.Brain.AddThreatFrom(stray, 50f, fromDamage: true);

        world.Think(3);
        world.AssertReset("a monster out of its reach is no reason to keep the fight");
    }

    [TestMethod]
    public void AunesTowersHoldTheirFightInTheGameData()
    {
        string root = GameDataPaths.ResolveRuntimeRoot();
        var catalog = MonsterCombatRulesCatalog.For(root);
        foreach (string hash in new[] { "SXAD", "SXAR" })
        {
            if (!catalog.TryGet(hash, out MonsterCombatRules rules))
                Assert.Inconclusive(hash + " has no MonsterCombatRules.json entry at " + root);
            CollectionAssert.Contains(rules.Features, NpcFeature.HoldsFight, hash);
        }
    }

    sealed class World : IDisposable
    {
        readonly string _root = Path.Combine(Path.GetTempPath(), "HoldsFightTests_" + Guid.NewGuid().ToString("N"));
        readonly ServiceProvider _services;
        readonly Playfield _playfield;
        readonly NpcCharacter _aune;
        readonly Items _items = new();

        internal NpcCharacter Tower { get; }
        internal NpcBrain Brain { get; }

        internal World(bool holds = true)
        {
            Directory.CreateDirectory(_root);
            File.WriteAllText(Path.Combine(_root, "MonsterCombatRules.json"),
                "{ \"" + Hash + "\": { \"Features\": [ \"NoMove\", \"NoRotate\"" + (holds ? ", \"HoldsFight\"" : "") + " ] } }");

            _services = new ServiceCollection()
                .AddSingleton(new DynelRegistry())
                .AddSingleton(new PlayfieldLocality(1, null))
                .AddSingleton(new WorldSimulationAccess())
                .AddSingleton(new GameplaySettings())
                .AddSingleton<IItemBuilder>(_items)
                .AddSingleton(Fake<IInventoryRepository>(Default))
                .AddSingleton(Fake<IGameData>((method, args) => method.Name == "get_RootPath" ? _root : Default(method, args)))
                .BuildServiceProvider();
            _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set("_serviceProvider", _services);
            Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set("_lifecycleSync", new System.Threading.Lock());
            Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 6055 });
            Set("<FightModes>k__BackingField", DistrictFightModes.None);

            Tower = Npc(1001, new Vector3(100, 0, 100), Hash);
            Brain = Tower.Brain!;
            _aune = Npc(1002, new Vector3(103, 0, 100), "GNCE");
            Assert.AreEqual(BuffApplyDecision.Apply, _aune.TryApplyBuff(
                NanoSpell.From(_items.CreateTemplate(PullAura, PullAura, 1)), _aune.Identity, DateTime.UtcNow, out _, out _));
        }

        /// <summary>A wounded monster with the towers' regeneration (HealDelta 500 every second).</summary>
        internal NpcCharacter Npc(int id, Vector3 at, string hash)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, _items);
            npc.Stats.Set(CharacterStat.MaxHealth, Full);
            npc.Stats.Set(CharacterStat.Health, Hurt);
            npc.Stats.Set(CharacterStat.HealDelta, 500);
            npc.Stats.Set(CharacterStat.HealInterval, 1);
            npc.Position = at;
            npc.MobTemplate = new MobTemplate { Hash = hash };
            if (MonsterCombatRulesCatalog.For(_root).TryGet(hash, out MonsterCombatRules rules))
                npc.MobTemplate.Features = [.. rules.Features!];
            Place(npc);
            NpcBrain.Create(npc, at);
            return npc;
        }

        internal Player Attacker(int id, Vector3 at, float threat = 50f)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new StubLogger(), _items) { FirstName = "P" + id };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.MaxHealth, 5000);
            player.Stats.Set(CharacterStat.Health, 5000);
            player.EnterOnline(new Session());
            player.Position = at;
            Place(player);
            Brain.AddThreatFrom(player, threat, fromDamage: true);
            return player;
        }

        /// <summary>Aune pulls the player out of the tower's reach.</summary>
        internal void PullAway(Player player)
        {
            ProcRules.OnWeaponHit(player, _aune, weapon: null);
            Assert.AreEqual(Pulled.x, player.Position.x, 0.01, "fixture: pulled");
            Assert.AreEqual(Pulled.z, player.Position.z, 0.01, "fixture: pulled");
            Assert.IsFalse(Brain.IsInAttackRange(player), "fixture: out of the tower's reach");
            Assert.IsTrue(Tower.HasLineOfSightTo(player), "fixture: in plain sight");
        }

        internal void Lose(Player player, bool leaves)
        {
            if (!leaves)
            {
                // Dead without the death itself (corpse, respawn), which needs the whole playfield.
                typeof(Character).GetField("_deathNotified", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(player, true);
                Assert.IsTrue(player.IsDead, "fixture: dead");
                return;
            }

            _services.GetRequiredService<PlayfieldLocality>().UnregisterDynel(player);
            _services.GetRequiredService<DynelRegistry>().Unregister(player.Identity);
        }

        internal void Think(int times)
        {
            for (int i = 0; i < times; i++)
            {
                // As if the 2 s grace after the last chance to hit had passed.
                typeof(NpcBrain).GetField("_lastChanceUtc", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Brain, default(DateTime));
                Tower.Tick(1.0);
            }
        }

        internal void AssertHolding(Player player)
        {
            Assert.IsTrue(Brain.Hate.Contains(player.Identity), "the fight is still on");
            Assert.AreEqual(Hurt, Tower.Stats.GetOrZero(CharacterStat.Health), "neither a reset nor its own regeneration healed it");
        }

        internal void AssertReset(string why)
        {
            Assert.IsTrue(Brain.Hate.IsEmpty, why);
            Assert.AreEqual(Full, Tower.Stats.GetOrZero(CharacterStat.Health), why);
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

    sealed class Items : IItemBuilder
    {
        readonly Dictionary<int, ItemTemplate> _templates = new()
        {
            [PullAura] = Template(PullAura, 60000, FunctionType.AddDefProc, 100, Pull),
            [Pull] = Template(Pull, 0, FunctionType.Teleport, 124, 0, 88, 0),
        };

        static ItemTemplate Template(int id, int timeExist, FunctionType function, params object[] arguments) => new()
        {
            Id = id, Name = "Nano " + id, Quality = 1,
            Stats = new Dictionary<CharacterStat, int> { [CharacterStat.TimeExist] = timeExist },
            SpellList = new Dictionary<EventType, List<ItemSpell>>
            {
                [EventType.OnUse] =
                [
                    new ItemSpell
                    {
                        FunctionType = (int)function, Target = (int)ItemTarget.Target, TickCount = 1, TickInterval = 0,
                        Arguments = [.. arguments], Requirements = []
                    }
                ]
            }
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

    /// <summary>A session that lets a move inside the playfield go ahead.</summary>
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
