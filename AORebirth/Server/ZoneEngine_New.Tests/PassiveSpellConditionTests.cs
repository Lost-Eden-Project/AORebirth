namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Reflection;
    using System.Runtime.CompilerServices;

    using AORebirth.Core.GameData;
    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Nanos;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Team request 49: Zazen Stance 287559 holds HealMultiplier +100 under "BiologicalMetamorphosis &gt; 849" and +50 under
    /// "BiologicalMetamorphosis &lt; 850". Its conditions were tested mid-rebuild, so an MA at 849 BM who cast Zazen and then
    /// Nano Comp (+20 BM) got the +50, while the other cast order gave the +100, and trickle-down never counted. Each case
    /// drives the player's buffs through the same rebase the engine runs and fails if the bonus follows anything but the
    /// final BM.
    /// </summary>
    [TestClass]
    public sealed class PassiveSpellConditionTests
    {
        const int ZazenId = 287559;
        const int NanoCompId = 900049;
        const int ZazenThreshold = 850;
        const int FullBonus = 100;
        const int ReducedBonus = 50;

        static readonly Identity Caster = new() { Type = IdentityType.SimpleChar, Instance = 42 };

        [TestMethod]
        public void ZazenGivesTheFullBonusWhenNanoCompLandsAfterIt()
        {
            using var world = new ConditionWorld(bm: ZazenThreshold - 1);
            Land(world.Player, Zazen());
            Land(world.Player, NanoComp(20));

            world.Player.Rebase();

            Assert.AreEqual(ZazenThreshold + 19, world.Player.Stats.Get(CharacterStat.BiologicalMetamorphosis));
            Assert.AreEqual(FullBonus, HealBonus(world.Player));
        }

        [TestMethod]
        public void ZazenGivesTheFullBonusWhenNanoCompLandsBeforeIt()
        {
            using var world = new ConditionWorld(bm: ZazenThreshold - 1);
            Land(world.Player, NanoComp(20));
            Land(world.Player, Zazen());

            world.Player.Rebase();

            Assert.AreEqual(FullBonus, HealBonus(world.Player));
        }

        [TestMethod]
        public void ZazenDropsToTheReducedBonusWhenNanoCompEndsWithoutARecast()
        {
            using var world = new ConditionWorld(bm: ZazenThreshold - 1);
            Land(world.Player, Zazen());
            Land(world.Player, NanoComp(20));
            world.Player.Rebase();
            Assert.AreEqual(FullBonus, HealBonus(world.Player));

            Assert.AreEqual(BuffRemovalOutcome.Removed,
                world.Player.TryRemoveBuff(NanoCompId, BuffRemovalReason.Cancelled, out _));
            world.Player.Rebase();

            Assert.AreEqual(ZazenThreshold - 1, world.Player.Stats.Get(CharacterStat.BiologicalMetamorphosis));
            Assert.AreEqual(ReducedBonus, HealBonus(world.Player));
        }

        [TestMethod]
        public void ZazenReadsALaterTimedEffect()
        {
            using var world = new ConditionWorld(bm: ZazenThreshold - 1);
            Land(world.Player, Zazen());
            world.Player.AddTimedEffect(1, CharacterStat.BiologicalMetamorphosis, 1, DateTime.UtcNow.AddMinutes(2));

            world.Player.Rebase();

            Assert.AreEqual(FullBonus, HealBonus(world.Player));
        }

        [TestMethod]
        public void ZazenCountsTrickleDown()
        {
            using var world = new ConditionWorld(bm: 1);
            Player player = world.Player;
            foreach (CharacterStat ability in (CharacterStat[])[CharacterStat.Strength, CharacterStat.Agility,
                         CharacterStat.Stamina, CharacterStat.Intelligence, CharacterStat.Sense, CharacterStat.Psychic])
                player.Stats.Set(ability, 600);
            int trickle = player.SkillCatalog.Trickle(player.Stats, CharacterStat.BiologicalMetamorphosis);
            if (trickle <= 0)
                Assert.Inconclusive("SkillTrickle.json is not loaded; set AO_REBIRTH_GAMEDATA_PATH.");
            player.Stats.Set(CharacterStat.BiologicalMetamorphosis, ZazenThreshold - trickle);
            Land(player, Zazen());

            player.Rebase();

            Assert.AreEqual(ZazenThreshold, player.Stats.Get(CharacterStat.BiologicalMetamorphosis));
            Assert.AreEqual(FullBonus, HealBonus(player));
        }

        [TestMethod]
        public void ARebaseWithoutConditionsRunsOnePass()
        {
            var stats = new StatCollection();
            stats.Set(CharacterStat.BiologicalMetamorphosis, 849);
            var settler = new SpellConditionSettler();
            List<ItemSpell> plain = [Modify(CharacterStat.BiologicalMetamorphosis, 20)];
            int rebuilds = 0;

            settler.Rebuild(stats, () =>
            {
                rebuilds++;
                stats.ClearBonuses();
                StatModifierSpells.Apply(plain, stats);
            });

            Assert.AreEqual(1, rebuilds);
            Assert.AreEqual(0, settler.LastSettlingPasses);
            Assert.IsNull(stats.SpellConditions);
        }

        [TestMethod]
        public void AConditionThatTurnsItsOwnBonusOffStopsAtThePassCap()
        {
            // +20 BM only while BM is below 850, from 840: every answer flips the next one. The rebuild must end.
            var stats = new StatCollection();
            stats.Set(CharacterStat.BiologicalMetamorphosis, 840);
            var settler = new SpellConditionSettler();
            List<ItemSpell> flipping = [Modify(CharacterStat.BiologicalMetamorphosis, 20, BmBelow(ZazenThreshold))];
            int rebuilds = 0;

            settler.Rebuild(stats, () =>
            {
                rebuilds++;
                stats.ClearBonuses();
                StatModifierSpells.Apply(flipping, stats);
            });

            Assert.AreEqual(1 + SpellConditionSettler.MaxSettlingPasses, rebuilds);
            Assert.IsNull(stats.SpellConditions);
        }

        static int HealBonus(Player player) => player.Stats.GetOrZero(CharacterStat.HealMultiplier);

        static void Land(Player player, NanoSpell nano)
            => Assert.AreEqual(BuffApplyDecision.Apply, player.TryApplyBuff(nano, Caster, DateTime.UtcNow, out _, out _));

        /// <summary>Zazen Stance's two HealMultiplier functions and their BM conditions, as the published overlay holds them.</summary>
        static NanoSpell Zazen() => Nano(ZazenId, "Zazen Stance", metaType: 4900,
            Modify(CharacterStat.HealMultiplier, FullBonus, BmAbove(ZazenThreshold - 1)),
            Modify(CharacterStat.HealMultiplier, ReducedBonus, BmBelow(ZazenThreshold)));

        static NanoSpell NanoComp(int bm) => Nano(NanoCompId, "Nano Comp", metaType: 4901,
            Modify(CharacterStat.BiologicalMetamorphosis, bm));

        static NanoSpell Nano(int id, string name, int metaType, params ItemSpell[] spells) => NanoSpell.From(new ItemTemplate
        {
            Id = id,
            Name = name,
            Quality = 200,
            Stats = new Dictionary<CharacterStat, int>
            {
                [CharacterStat.TimeExist] = 360000,
                [CharacterStat.Level] = 200,
                [CharacterStat.MetaType] = metaType,
                [CharacterStat.Can] = unchecked((int)CanFlags.ApplyOnFriendly)
            },
            SpellList = new Dictionary<EventType, List<ItemSpell>> { [EventType.OnUse] = [.. spells] }
        });

        static ItemSpell Modify(CharacterStat stat, int amount, params ItemRequirement[] requirements) => new()
        {
            FunctionType = (int)FunctionType.Modify,
            Arguments = [(int)stat, amount],
            Requirements = [.. requirements]
        };

        static ItemRequirement BmAbove(int value) => new()
        {
            StatNumber = (int)CharacterStat.BiologicalMetamorphosis, Operator = (int)Operator.GreaterThan, Value = value
        };

        static ItemRequirement BmBelow(int value) => new()
        {
            StatNumber = (int)CharacterStat.BiologicalMetamorphosis, Operator = (int)Operator.LessThan, Value = value
        };

        sealed class ConditionWorld : IDisposable
        {
            readonly DynelRegistry _registry = new();
            readonly ServiceProvider _services;
            readonly Playfield _playfield;

            public Player Player { get; }

            public ConditionWorld(int bm)
            {
                const int playfieldId = 800;
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(new PlayfieldLocality(playfieldId, null))
                    .AddSingleton(new WorldSimulationAccess())
                    .BuildServiceProvider();
                _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = playfieldId });
                Set("<MetaData>k__BackingField", new PlayfieldMetaData { IsIndoor = false });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());

                var items = new Items();
                Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = 1 }, new Logger(), items)
                {
                    FirstName = "Zazen"
                };
                Player.Inventory.Apply(new CharacterHydrationResult(), 1, items);
                Player.Playfield = _playfield;
                Player.Position = new Vector3(10, 4, 12);
                Player.Stats.Set(CharacterStat.Level, 200);
                Player.Stats.Set(CharacterStat.MaxNCU, 1000);
                Player.Stats.Set(CharacterStat.HealMultiplier, 0);
                Player.Stats.Set(CharacterStat.BiologicalMetamorphosis, bm);
                _registry.Register(Player);
            }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_playfield, value);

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
