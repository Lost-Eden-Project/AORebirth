namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// A hostile item use (an aggro tool) reached its target from any distance and through anything: only friendly uses,
    /// perk actions and nanos checked range and line of sight. Live 2026-11-28 a Weaver of Decay was taunted from 38 m
    /// below its perch. Hostile uses now check the template's AttackRange when it names one and line of sight always.
    /// </summary>
    [TestClass]
    public sealed class HostileItemUseReachTests
    {
        const int PlayfieldId = 900079;

        [TestMethod]
        public void HostileToolWithARangeRefusesATargetPastIt()
        {
            using var world = new Rig();
            Player user = world.Player(1, new Vector3(0, 0, 0));
            NpcCharacter target = world.Npc(3, new Vector3(30, 0, 0));
            ItemTemplate tool = HostileTool(attackRange: 20);

            Assert.AreEqual(UseTargetRules.Failure.OutOfRange, UseTargetRules.CheckHostileReach(user, tool, target));

            target.Position = new Vector3(10, 0, 0);
            Assert.IsNull(UseTargetRules.CheckHostileReach(user, tool, target), "inside 20 m with line of sight: allowed");
        }

        [TestMethod]
        public void HostileToolWithoutARangeIsOnlyHeldToLineOfSight()
        {
            // The test world has no geometry, so line of sight is clear; the range stays unenforced when the template names none.
            using var world = new Rig();
            Player user = world.Player(1, new Vector3(0, 0, 0));
            NpcCharacter target = world.Npc(3, new Vector3(40, 0, 0));
            Assert.IsNull(UseTargetRules.CheckHostileReach(user, HostileTool(attackRange: 0), target));
        }

        [TestMethod]
        public void HostileToolOnAnotherPlayfieldHasNoLineOfSight()
        {
            using var world = new Rig();
            using var elsewhere = new Rig(PlayfieldId + 1);
            Player user = world.Player(1, new Vector3(0, 0, 0));
            NpcCharacter target = elsewhere.Npc(3, new Vector3(5, 0, 0));
            Assert.AreEqual(UseTargetRules.Failure.NoLineOfSight, UseTargetRules.CheckHostileReach(user, HostileTool(attackRange: 0), target));
        }

        static ItemTemplate HostileTool(int attackRange)
        {
            var template = new ItemTemplate { Id = 900500, Quality = 1 };
            template.Stats[CharacterStat.Can] = (int)CanFlags.ApplyOnHostile;
            if (attackRange > 0)
                template.Stats[CharacterStat.AttackRange] = attackRange;
            return template;
        }

        sealed class Rig : IDisposable
        {
            readonly DynelRegistry _registry = new();
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            public Rig(int playfieldId = PlayfieldId)
            {
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(new PlayfieldLocality(playfieldId, null))
                    .AddSingleton(new WorldSimulationAccess())
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = playfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
            }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            public Player Player(int id, Vector3 at)
            {
                var items = new Items();
                var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Logger(), items) { FirstName = "Reach" };
                player.Inventory.Apply(new CharacterHydrationResult(), id, items);
                player.Playfield = _playfield;
                player.Position = at;
                _registry.Register(player);
                return player;
            }

            public NpcCharacter Npc(int id, Vector3 at)
            {
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = id }, new Items())
                {
                    Playfield = _playfield,
                    Attackable = true,
                    Position = at
                };
                _registry.Register(npc);
                return npc;
            }

            public void Dispose() => _services.Dispose();
        }

        sealed class Logger : IZoneLogger
        {
            public void Debug(string message) { }
            public void Info(string message) { }
            public void Warn(string message) { }
            public void Error(string message) { }
            public void Error(Exception exception, string message) { }
            public IZoneLogger CreateForPlayfield(int playfieldId) => this;
        }

        sealed class Items : IItemBuilder
        {
            int _next = 700000;

            public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
                Identity? identity = null, byte[]? statsBlob = null) => new()
                {
                    LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                    InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
                };

            public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
            {
                Item item = Create(lowId, highId, quality, source, stackCount);
                item.AssignInstanceId(++_next);
                return item;
            }

            public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

            public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
        }
    }
}
