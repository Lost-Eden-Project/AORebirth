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
    using ZoneEngine_New.Core.Pets;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.WorldSimulation;

    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// The Metaphysicist's Damage to Pet nanos: a share of a hit goes to the pets. The numbers are the live ones of
    /// ao-universe.com's "Damage to Pet explained": Professor Van Horn hitting for 1126. The monster really swings and the
    /// nano effects are the stats Sacrificial Bond (25 / 75) and Sacrificial Shielding (100 / 90) set.
    /// </summary>
    [TestClass]
    public sealed class DamageToPetTests
    {
        const int VanHorn = 1126;
        const int Bond = 300505;
        const int Shielding = 267281;
        internal const int NukeId = 900201;

        [TestMethod]
        public void SacrificialBondMovesAQuarterOfAHitToThreePets()
        {
            using var world = new World();
            NpcCharacter[] pets = world.Pets(3);
            world.DamageToPet(25, 75);

            Assert.AreEqual(847, world.Swing(VanHorn));
            foreach (NpcCharacter pet in pets)
                Assert.AreEqual(163, World.Lost(pet));
            Assert.AreEqual(847, world.Sent<AttackInfoMessage>().Single().Amount, "the shown hit is what the owner takes");
            CollectionAssert.AreEqual(new[] { -163, -163, -163 },
                world.Sent<HealthDamageMessage>().Select(line => line.Amount).ToArray(), "a line for each pet");
        }

        [TestMethod]
        public void SacrificialShieldingLeavesOnlyTheRounding()
        {
            using var world = new World();
            NpcCharacter[] pets = world.Pets(3);
            world.DamageToPet(100, 90);

            Assert.AreEqual(1, world.Swing(VanHorn));
            foreach (NpcCharacter pet in pets)
                Assert.AreEqual(713, World.Lost(pet));
        }

        [TestMethod]
        public void APetWithLessHealthThanItsShareKeepsOffOnlyWhatItHad()
        {
            using var world = new World();
            NpcCharacter[] pets = world.Pets(4);
            pets[3].Stats.Set(CharacterStat.Health, 20);
            world.DamageToPet(100, 90);

            Assert.AreEqual(273, world.Swing(VanHorn));
            Assert.IsTrue(pets[3].IsDead, "the 20 health pet dies of it");
            foreach (NpcCharacter pet in pets.Take(3))
                Assert.AreEqual(534, World.Lost(pet));
        }

        [TestMethod]
        public void ReflectAndAbsorbComeFirst()
        {
            using var world = new World();
            NpcCharacter[] pets = world.Pets(3);
            world.DamageToPet(25, 75);
            world.Owner.Stats.Set(CharacterStat.ReflectMeleeAC, 30);

            // Reimagine's page: the Trash King's 830, 30% reflect leaves 581, 25% damage to pet leaves 437.
            Assert.AreEqual(437, world.Swing(830));

            // An absorb layer that takes the whole hit leaves the pets nothing to take.
            int[] before = pets.Select(World.Lost).ToArray();
            world.Owner.Stats.Set(CharacterStat.AbsorbMeleeAC, 834, StatDetail.Base);
            Assert.AreEqual(0, world.Swing(830));
            CollectionAssert.AreEqual(before, pets.Select(World.Lost).ToArray());
        }

        [TestMethod]
        public void ANanosDamageIsSharedToo()
        {
            using var world = new World();
            NpcCharacter[] pets = world.Pets(3);
            world.DamageToPet(25, 75);

            world.Land(world.Mob, world.Owner, NukeId);
            Assert.AreEqual(847, World.Lost(world.Owner));
            foreach (NpcCharacter pet in pets)
                Assert.AreEqual(163, World.Lost(pet));
        }

        /// <summary>Exploit: the damage may not vanish. Without a pet that can really take it, the owner takes it all.</summary>
        [TestMethod]
        public void NoPetThatCanTakeItMeansTheOwnerTakesItAll()
        {
            using var world = new World();
            world.DamageToPet(100, 90);
            Assert.AreEqual(VanHorn, world.Swing(VanHorn), "no pet");

            NpcCharacter pet = world.Pets(1)[0];
            pet.Playfield = null;
            Assert.AreEqual(VanHorn, world.Swing(VanHorn), "a pet on no playfield");
            Assert.AreEqual(0, World.Lost(pet));

            pet.Playfield = world.Playfield;
            pet.ActionRestrictionFlags = ZoneEngine_New.Core.Helpers.ActionRestrictionFlags.CantBeAttacked;
            Assert.AreEqual(VanHorn, world.Swing(VanHorn), "a pet nobody may hurt is no shield");
            Assert.AreEqual(0, World.Lost(pet));
        }

        [TestMethod]
        public void AKillingHitLandsWhenThePetsAreGoneAndSparesTheOwnerWhileTheyLive()
        {
            using var world = new World();
            NpcCharacter pet = world.Pets(1)[0];
            pet.Stats.Set(CharacterStat.Health, 3000);
            world.Owner.Stats.Set(CharacterStat.Health, 1000);
            world.DamageToPet(100, 90);

            world.Swing(VanHorn);
            Assert.IsFalse(world.Owner.IsDead, "the pet took it");
            Assert.AreEqual(3000 - 2139, pet.Stats.Get(CharacterStat.Health));

            // 861 left: it dies and keeps 861 / 1.9 = 453 off. Then nothing is left to hide behind.
            world.Swing(VanHorn);
            Assert.IsTrue(pet.IsDead);
            Assert.AreEqual(1000 - (VanHorn - 453), world.Owner.Stats.Get(CharacterStat.Health));
            world.Swing(VanHorn);
            Assert.IsTrue(world.Owner.IsDead);
        }

        [TestMethod]
        public void TakingTheOwnersDamageDoesNotSetAPetOnTheAttacker()
        {
            using var world = new World();
            NpcCharacter pet = world.Pets(1)[0];
            world.DamageToPet(25, 75);
            world.Swing(VanHorn);

            Assert.IsTrue(World.Lost(pet) > 0);
            Assert.IsTrue(pet.Brain!.Hate.IsEmpty, "nobody attacked the pet");
        }

        /// <summary>The real nanos: Shielding takes Bond's place, so their percents and multipliers never add up.</summary>
        [TestMethod]
        public void TheRealNanosSetTheStatsAndDoNotStack()
        {
            var catalog = new ItemTemplateCatalog(new GameDataStore(new StubLogger()), new StubLogger());
            if (!catalog.TryGet(Bond, out ItemTemplate bond) || !catalog.TryGet(Shielding, out ItemTemplate shielding))
            {
                Assert.Inconclusive("The runtime items.dat lacks the Sacrificial nanos.");
                return;
            }

            using var world = new World(bond, shielding);
            NpcCharacter[] pets = world.Pets(3);
            world.Land(world.Owner, world.Owner, Bond);
            Assert.AreEqual((25, 75), world.Shares());
            Assert.AreEqual(847, world.Swing(VanHorn));

            world.Land(world.Owner, world.Owner, Shielding);
            Assert.AreEqual((100, 90), world.Shares());
            Assert.AreEqual(1, world.Swing(VanHorn));
            Assert.AreEqual(163 + 713, World.Lost(pets[0]));
        }

        internal sealed class World : IDisposable
        {
            const int PlayfieldId = 4322;
            const int FullHealth = 100000;

            readonly DynelRegistry _registry = new();
            readonly PlayfieldLocality _locality = new(PlayfieldId, null);
            readonly ServiceProvider _services;

            internal World(params ItemTemplate[] nanos)
            {
                var gameData = new StubGameData(HashItemCatalog.Parse("{}"), rootPath: GameDataPaths.ResolveRuntimeRoot());
                var items = new StubItemBuilder().Add(Nuke());
                foreach (ItemTemplate nano in nanos)
                    items.Add(nano);
                _services = new ServiceCollection()
                    .AddSingleton(_registry)
                    .AddSingleton(_locality)
                    .AddSingleton(new WorldSimulationAccess())
                    .AddSingleton<IGameData>(gameData)
                    .AddSingleton(new GameplaySettings())
                    .AddSingleton(new PetService(Playfield, gameData, new StubLogger()))
                    .AddSingleton<IItemBuilder>(items)
                    .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                    .AddSingleton(MoveService())
                    .BuildServiceProvider();
                Set("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
                Set("_serviceProvider", _services);
                Set("_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
                Set("_lifecycleSync", new System.Threading.Lock());
                Set("<FightModes>k__BackingField", DistrictFightModes.None);
                Set("<MetaData>k__BackingField", new PlayfieldMetaData());

                Owner = TestWorld.CreatePlayer(11);
                Session = new RecordingZoneSession { State = SessionState.InPlay };
                Session.BindPlayer(Owner);
                Owner.Session = Session;
                Owner.Playfield = Playfield;
                Owner.Position = new Vector3(0, 0, 0);
                Vitals(Owner);
                _registry.Register(Owner);
                _locality.RegisterDynel(Owner);

                Mob = Npc(1001, "VHRN");
                Mob.Stats.Set(CharacterStat.Side, 3);
                Mob.SetFightingTarget(Owner.Identity);
            }

            internal Playfield Playfield { get; } = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));

            internal Player Owner { get; }

            internal NpcCharacter Mob { get; }

            RecordingZoneSession Session { get; }

            static InventoryMoveService MoveService()
            {
                var service = (InventoryMoveService)RuntimeHelpers.GetUninitializedObject(typeof(InventoryMoveService));
                typeof(InventoryMoveService).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, new object());
                FieldInfo pending = typeof(InventoryMoveService).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!;
                pending.SetValue(service, Activator.CreateInstance(pending.FieldType));
                return service;
            }

            void Set(string field, object value)
                => typeof(Playfield).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Playfield, value);

            internal IEnumerable<T> Sent<T>() => Session.Sent.OfType<T>();

            internal static int Lost(Character character) => FullHealth - character.Stats.Get(CharacterStat.Health);

            internal (int Percent, int Multiplier) Shares()
                => (Owner.Stats.GetOrZero(CharacterStat.DamageToPet), Owner.Stats.GetOrZero(CharacterStat.DamageToPetMultiplier));

            internal void DamageToPet(int percent, int multiplier)
            {
                Owner.Stats.Set(CharacterStat.DamageToPet, percent);
                Owner.Stats.Set(CharacterStat.DamageToPetMultiplier, multiplier);
            }

            /// <summary>One real swing of the monster for exactly <paramref name="damage"/>; what the owner lost.</summary>
            internal int Swing(int damage, Item? held = null, ItemSpell? onHit = null, bool martialArts = false)
            {
                int before = Owner.Stats.Get(CharacterStat.Health);
                var weapon = new CharacterWeapon
                {
                    WireSlot = 0,
                    VisualHand = held,
                    Item = new Item
                    {
                        LowId = 900002,
                        Definition = new ItemTemplate
                        {
                            Id = 900002,
                            Stats = new Dictionary<CharacterStat, int>
                            {
                                [CharacterStat.MinDamage] = damage,
                                [CharacterStat.MaxDamage] = damage
                            }
                        }
                    }
                };
                if (onHit != null)
                    weapon.Item.Definition.SpellList[EventType.OnHit] = [onHit];
                if (martialArts)
                    weapon.Item.Definition.Attack[CharacterStat.MartialArts] = 100;
                // No attack skill (x 1) against no defense: 20% to hit at the least, so swing until one lands.
                for (int i = 0; i < 2000 && !Owner.IsDead; i++)
                {
                    int misses = Session.Sent.OfType<MissedAttackInfoMessage>().Count();
                    typeof(Character).GetMethod("ProcessWeaponSwing", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Mob, [weapon]);
                    if (Session.Sent.OfType<MissedAttackInfoMessage>().Count() == misses)
                        return before - Math.Max(0, Owner.Stats.Get(CharacterStat.Health));
                }

                Assert.Fail("the monster never hit");
                return 0;
            }

            /// <summary>The nano lands and the stat rebase the playfield runs for it after the tick is done.</summary>
            internal void Land(Character source, Character target, int nanoId)
            {
                Assert.IsTrue(NanoRuntime.TryApplyImmediate(source, target, nanoId, _services.GetRequiredService<IItemBuilder>(),
                    _services.GetRequiredService<IInventoryRepository>(), DateTime.UtcNow), nanoId + " lands");
                if (ReferenceEquals(source, target))
                    target.RebaseStats();
            }

            internal NpcCharacter[] Pets(int count)
            {
                // One of each slot, as a Metaphysicist has them (attack, heal, mezz), then a social pet.
                int[] types = [PetTypes.Attack, PetTypes.Heal, PetTypes.Support, 4001];
                var pets = new NpcCharacter[count];
                for (int i = 0; i < count; i++)
                {
                    pets[i] = Npc(2001 + i, "SPET");
                    var controller = new PetController(Owner, types[i], "synthetic-pet", 200, expiresUtc: null);
                    pets[i].BindPet(controller);
                    NpcBrain.CreatePet(pets[i], controller);
                    if (!Owner.OwnedPets.All.Contains(pets[i]))
                        Owner.OwnedPets.Add(pets[i]);
                }

                return pets;
            }

            NpcCharacter Npc(int instance, string hash)
            {
                var at = new Vector3(1, 0, 0);
                var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new StubItemBuilder())
                {
                    Playfield = Playfield,
                    Attackable = true,
                    Position = at,
                    SpawnHash = hash,
                    MobTemplate = new MobTemplate { Hash = hash }
                };
                Vitals(npc);
                _registry.Register(npc);
                _locality.RegisterDynel(npc);
                NpcBrain.Create(npc, at);
                return npc;
            }

            static void Vitals(Character character)
            {
                character.Stats.Set(CharacterStat.Level, 200);
                character.Stats.Set(CharacterStat.MaxHealth, FullHealth);
                character.Stats.Set(CharacterStat.Health, FullHealth);
                character.Stats.Set(CharacterStat.MaxNanoEnergy, 1000);
                character.Stats.Set(CharacterStat.CurrentNano, 1000);
                character.Stats.Set(CharacterStat.MaxNCU, 500);
                // Never crit against.
                character.Stats.Set(CharacterStat.CritialResistance, 1000);
            }

            static ItemTemplate Nuke() => new()
            {
                Id = NukeId,
                Name = "Synthetic nuke",
                Quality = 1,
                Flags = (int)NanoFlags.IsHostile,
                Stats = new Dictionary<CharacterStat, int>
                {
                    [CharacterStat.Level] = 1, [CharacterStat.MetaType] = NukeId, [CharacterStat.AttackRange] = 30
                },
                SpellList = new Dictionary<EventType, List<ItemSpell>>
                {
                    [EventType.OnUse] =
                    [
                        new ItemSpell
                        {
                            FunctionType = (int)FunctionType.Hit,
                            Target = (int)ItemTarget.Target,
                            TickCount = 1,
                            Arguments = new List<object> { (int)CharacterStat.Health, -VanHorn, -VanHorn, (int)CharacterStat.FireAC },
                            Requirements = new List<ItemRequirement>()
                        }
                    ]
                }
            };

            public void Dispose() => _services.Dispose();
        }
    }
}
