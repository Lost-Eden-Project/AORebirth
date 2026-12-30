namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using AORebirth.Core.GameData;
    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Backstab recharges in half of Sneak Attack's time, (40 - Sneak Attack / 150) / 2 seconds, down to half of Sneak
    /// Attack's minimum. Each test queues and fires a real Backstab from behind a target that fights someone else.
    /// </summary>
    [TestClass]
    public sealed class BackstabRechargeTests
    {
        [TestMethod]
        [DataRow(100, 19)]
        [DataRow(1500, 15)]
        [DataRow(3000, 10)]
        [DataRow(4500, 5)]
        [DataRow(6000, 5)]
        [DataRow(30000, 5)]
        public void RechargeFollowsSneakAttackDownToTheMinimum(int sneakAttack, int seconds)
        {
            using var world = new World(sneakAttack, attackDelay: 100);

            Assert.AreEqual(SpecialAttacks.FireResult.Fired, world.Backstab());

            CharacterActionMessage used = world.Session.Sent.OfType<CharacterActionMessage>()
                .Single(action => action.Action == CharacterActionType.SpecialUsed);
            Assert.AreEqual((int)CharacterStat.Backstab, used.Parameter1);
            Assert.AreEqual(seconds, used.Parameter2, "the client counts down the same time");
            TimeSpan left = world.Rogue.SkillLocks.Remaining((int)CharacterStat.Backstab, DateTime.UtcNow);
            Assert.IsTrue(left > TimeSpan.FromSeconds(seconds - 2) && left <= TimeSpan.FromSeconds(seconds), "locked for " + left);
        }

        /// <summary>A slow weapon raises the minimum by half its attack time, as it raises Sneak Attack's by all of it.</summary>
        [TestMethod]
        public void SlowWeaponRaisesTheMinimum()
        {
            using var world = new World(sneakAttack: 6000, attackDelay: 600);
            Assert.AreEqual(SpecialAttacks.FireResult.Fired, world.Backstab());
            Assert.AreEqual(8, world.Session.Sent.OfType<CharacterActionMessage>()
                .Single(action => action.Action == CharacterActionType.SpecialUsed).Parameter2);
        }

        /// <summary>However high the skill, a second Backstab waits for the lock: no skill turns the recharge off.</summary>
        [TestMethod]
        public void SecondBackstabIsRefusedWhileTheFirstRecharges()
        {
            using var world = new World(sneakAttack: 30000, attackDelay: 0);
            Assert.AreEqual(SpecialAttacks.FireResult.Fired, world.Backstab());
            int health = world.Mark.Stats.Get(CharacterStat.Health);

            Assert.IsFalse(SpecialAttacks.Queue(world.Rogue, world.Mark, CharacterStat.Backstab));
            Assert.AreEqual(SpecialAttacks.FireResult.Dropped,
                SpecialAttacks.TryFire(world.Rogue, world.Mark, CharacterStat.Backstab));
            Assert.AreEqual(health, world.Mark.Stats.Get(CharacterStat.Health));
        }

        sealed class World : IDisposable
        {
            const int PlayfieldId = 4323;

            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;
            readonly Playfield _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));

            internal World(int sneakAttack, int attackDelay)
            {
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IGameData>(new StubGameData(HashItemCatalog.Parse("{}"), rootPath: GameDataPaths.ResolveRuntimeRoot()))
                    .AddSingleton(new GameplaySettings())
                    .BuildServiceProvider();
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
                Set("<MetaData>k__BackingField", new PlayfieldMetaData());

                // The mark faces +Z toward the tank it fights; the rogue is at its back.
                Rogue = Fighter(21, new Vector3(0, 0, -1));
                Mark = Fighter(22, new Vector3(0, 0, 0));
                Player tank = Fighter(23, new Vector3(0, 0, 1));
                Mark.Rotation = new Quaternion(0, 0, 0, 1);
                Mark.ActionRestrictionFlags = ActionRestrictionFlags.PvPEnabled;
                Mark.SetFightingTarget(tank.Identity);
                Session.BindPlayer(Rogue);
                Rogue.Session = Session;
                Rogue.Stats.Set(CharacterStat.SneakAttack, sneakAttack);
                Rogue.SetWeapon(WeaponSlot.MainHand, Dagger(attackDelay));
            }

            internal Player Rogue { get; }

            internal Player Mark { get; }

            internal RecordingZoneSession Session { get; } = new() { State = SessionState.InPlay };

            internal SpecialAttacks.FireResult Backstab()
            {
                Assert.IsTrue(SpecialAttacks.Queue(Rogue, Mark, CharacterStat.Backstab),
                    "refused with feedback " + string.Join(", ", Session.Sent.OfType<FeedbackMessage>().Select(sent => sent.MessageId)));
                return SpecialAttacks.TryFire(Rogue, Mark, CharacterStat.Backstab);
            }

            static CharacterWeapon Dagger(int attackDelay) => new()
            {
                Item = new Item
                {
                    LowId = 900004,
                    Definition = new ItemTemplate
                    {
                        Id = 900004,
                        Stats = new Dictionary<CharacterStat, int>
                        {
                            [CharacterStat.Can] = (int)CanFlags.SneakAttack,
                            [CharacterStat.MinDamage] = 10,
                            [CharacterStat.MaxDamage] = 10,
                            [CharacterStat.AttackRange] = 5,
                            [CharacterStat.AttackDelay] = attackDelay,
                            [CharacterStat.RechargeDelay] = 100
                        }
                    }
                }
            };

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            Player Fighter(int id, Vector3 position)
            {
                Player player = TestWorld.CreatePlayer(id, "Fighter" + id);
                player.Playfield = _playfield;
                player.Position = position;
                player.Stats.Set(CharacterStat.Level, 200);
                player.Stats.Set(CharacterStat.MaxHealth, 100000);
                player.Stats.Set(CharacterStat.Health, 100000);
                _registry.Register(player);
                _locality.RegisterDynel(player);
                return player;
            }

            public void Dispose() => _services.Dispose();
        }
    }
}
