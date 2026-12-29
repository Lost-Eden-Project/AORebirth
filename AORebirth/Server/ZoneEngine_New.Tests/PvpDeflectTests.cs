namespace ZoneEngine_New.Tests
{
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

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Deflect between players, through real swings and specials: the glance halves the rolled hit, then the PvP damage percent
    /// and hit cap apply (Gameplay.json pvp). Every hit here lands, and with maxGlancePercent 100 every one glances.
    /// </summary>
    [TestClass]
    public sealed class PvpDeflectTests
    {
        [TestMethod]
        public void AGlancingSwingIsHalvedBeforeThePvpDamageAndTheHitCap()
        {
            using (var world = new World(new GameplayPvp { DamagePercent = 50, MaxGlancePercent = 100 }))
            {
                Assert.AreEqual(50, world.Swing(100), "no Deflect: 100, then half for PvP");
                Assert.AreEqual(HitType.Normal, world.LastHit);
                world.Target.Stats.Set(CharacterStat.Parry, 30000);
                world.Attacker.Stats.Set(CharacterStat.CriticalIncrease, 1000);
                Assert.AreEqual(25, world.Swing(100), "a glance of 50, then half for PvP");
                Assert.AreEqual(HitType.Glancing, world.LastHit, "and no crit");
            }

            // 10% of 1000 health. Halved after the cap, it would be 50.
            using var capped = new World(new GameplayPvp { MaxHitPercent = 10, MaxGlancePercent = 100 });
            capped.Target.Stats.Set(CharacterStat.MaxHealth, 1000);
            capped.Target.Stats.Set(CharacterStat.Health, 1000);
            capped.Target.Stats.Set(CharacterStat.Parry, 30000);
            Assert.AreEqual(100, capped.Swing(400));
        }

        [TestMethod]
        public void ThePvpNumbersAreTheirOwn()
        {
            using var world = new World(new GameplayPvp { MaxGlancePercent = 0 }, new GameplayMonsterAttack { MaxGlancePercent = 100 });
            world.Target.Stats.Set(CharacterStat.Parry, 30000);
            Assert.AreEqual(100, world.Swing(100), "monsterAttack does not reach players");
        }

        [TestMethod]
        public void SpecialAttacksGlanceToo()
        {
            using var world = new World(new GameplayPvp { MaxGlancePercent = 100 });
            Assert.AreEqual(100, world.Special(CharacterStat.Brawl, 100));
            Assert.AreEqual(300, world.Special(CharacterStat.Burst, 100), "three bullets");
            world.Target.Stats.Set(CharacterStat.Parry, 30000);
            Assert.AreEqual(50, world.Special(CharacterStat.Brawl, 100));
            Assert.AreEqual(150, world.Special(CharacterStat.Burst, 100), "each bullet glances");
        }

        [TestMethod]
        [DataRow("\"deflectPerGlancePercent\": 0")]
        [DataRow("\"maxGlancePercent\": 101")]
        [DataRow("\"maxGlancePercent\": -1")]
        public void ImpossibleNumbersAreRefused(string setting)
        {
            string root = Directory.CreateTempSubdirectory("pvp-deflect-").FullName;
            try
            {
                string path = Path.Combine(root, "Gameplay.json");
                File.WriteAllText(path, "{ \"stuckLocation\": { \"playfield\": 1, \"x\": 1, \"y\": 1, \"z\": 1 }, \"pvp\": { " + setting + " } }");
                StringAssert.Contains(Assert.ThrowsExactly<InvalidDataException>(() => GameplaySettings.Load(path)).Message, "maxGlancePercent");
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        sealed class World : IDisposable
        {
            const int PlayfieldId = 4323;

            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;
            readonly Playfield _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            readonly RecordingZoneSession _session = new() { State = SessionState.InPlay };

            internal World(GameplayPvp pvp, GameplayMonsterAttack? monsterAttack = null)
            {
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IGameData>(new StubGameData(HashItemCatalog.Parse("{}"), rootPath: GameDataPaths.ResolveRuntimeRoot()))
                    .AddSingleton(new GameplaySettings { Pvp = pvp, MonsterAttack = monsterAttack ?? new() })
                    .BuildServiceProvider();
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
                Set("<MetaData>k__BackingField", new PlayfieldMetaData());
                Attacker = Fighter(11);
                Target = Fighter(12);
                _session.BindPlayer(Target);
                Target.Session = _session;
                Target.ActionRestrictionFlags = ActionRestrictionFlags.PvPEnabled;
                Attacker.SetFightingTarget(Target.Identity);
                // Attack rating 2 against no defense always hits, and scales 100 by 1.005.
                Attacker.Stats.Set(CharacterStat.AMSModifier, 2);
            }

            internal Player Attacker { get; }

            internal Player Target { get; }

            internal HitType LastHit => (HitType)(int)_session.Sent.OfType<AttackInfoMessage>().Last().HitType;

            internal int Swing(int damage) => Lost(() => typeof(Character)
                .GetMethod("ProcessWeaponSwing", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Attacker, [Weapon(damage)]));

            internal int Special(CharacterStat special, int damage) => Lost(() => typeof(SpecialAttacks)
                .GetMethod("Resolve", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [Attacker, Target, special, Weapon(damage), 0, false, null]));

            int Lost(Action hit)
            {
                int before = Target.Stats.Get(CharacterStat.Health);
                hit();
                return before - Target.Stats.Get(CharacterStat.Health);
            }

            static CharacterWeapon Weapon(int damage) => new()
            {
                WireSlot = 0,
                Item = new Item
                {
                    LowId = 900003,
                    Definition = new ItemTemplate
                    {
                        Id = 900003,
                        Stats = new Dictionary<CharacterStat, int>
                        {
                            [CharacterStat.MinDamage] = damage, [CharacterStat.MaxDamage] = damage
                        }
                    }
                }
            };

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

            Player Fighter(int id)
            {
                Player player = TestWorld.CreatePlayer(id, "Fighter" + id);
                player.Playfield = _playfield;
                player.Position = new Vector3(0, 0, 0);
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
