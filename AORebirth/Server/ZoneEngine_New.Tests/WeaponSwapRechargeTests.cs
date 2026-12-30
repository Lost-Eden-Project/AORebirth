namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.WorldSimulation;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Swapping a worn item must never make a player swing faster than leaving it on. A swap re-arms the weapons, and that
/// used to drop the recharge a swing had left: a script that replaced a weapon after every swing nearly doubled its swings
/// (a 0 s equip weapon at capped initiative: one a second instead of one every two). The recharge now stays with the hand.
/// Each test runs the engine's own move handler and combat clock and counts the swings.
/// </summary>
[TestClass]
public sealed class WeaponSwapRechargeTests
{
    const int PlayerId = 52400001;
    const double Step = 0.05;
    const double FightSeconds = 60;
    const int RightHand = (int)WeaponSlots.Righthand;
    const int LeftHand = (int)WeaponSlots.LeftHand;

    [TestMethod]
    [DataRow(0, 100, 100)]
    [DataRow(10, 100, 100)]
    [DataRow(0, 300, 300)]
    [DataRow(20, 100, 300)]
    public void ReplacingTheWeaponAfterEverySwingIsNoFasterThanKeepingIt(int equip, int attack, int recharge)
    {
        int kept = SwingsWith(rig => rig.Wear(RightHand, rig.Weapon(64, equip, attack, recharge)), null);
        int swapped = SwingsWith(
            rig =>
            {
                rig.Wear(RightHand, rig.Weapon(64, equip, attack, recharge));
                rig.Weapon(65, equip, attack, recharge);
            },
            (rig, _) => rig.EquipSpare(RightHand));
        AssertNoGain(kept, swapped);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(10)]
    public void TakingTheWeaponOffAndPuttingItBackIsNoFaster(int equip)
    {
        int kept = SwingsWith(rig => rig.Wear(RightHand, rig.Weapon(64, equip, 100, 300)), null);
        int swapped = SwingsWith(
            rig => rig.Wear(RightHand, rig.Weapon(64, equip, 100, 300)),
            (rig, _) => rig.OffAndOn(RightHand, RightHand));
        AssertNoGain(kept, swapped);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ReplacingWeaponsWhileDualWieldingIsNoFaster(bool afterEverySwing)
    {
        void Arm(Rig rig)
        {
            rig.Wear(RightHand, rig.Weapon(64, 0, 100, 100));
            rig.Wear(LeftHand, rig.Weapon(65, 0, 100, 100));
            rig.Weapon(66, 0, 100, 100);
        }

        int kept = SwingsWith(Arm, null);
        var swung = new HashSet<WeaponSlot>();
        int swapped = SwingsWith(Arm, (rig, slot) =>
        {
            swung.Add(slot);
            if (!afterEverySwing && swung.Count < 2)
                return;
            swung.Clear();
            rig.EquipSpare(slot == WeaponSlot.OffHand && afterEverySwing ? LeftHand : RightHand);
        });
        AssertNoGain(kept, swapped);
    }

    [TestMethod]
    [DataRow(RightHand)]
    [DataRow(LeftHand)]
    public void AlternatingAWeaponWithFistsIsNoFasterThanEither(int hand)
    {
        int kept = SwingsWith(rig => rig.Wear(hand, rig.Weapon(64, 0, 100, 100)), null);
        int fists = SwingsWith(_ => { }, null);
        int swapped = SwingsWith(
            rig => rig.Wear(hand, rig.Weapon(64, 0, 100, 100)),
            (rig, _) =>
            {
                if (rig.Player.Inventory.Equipment.Content.ContainsKey(hand))
                    rig.TakeOff(hand);
                else
                    rig.EquipSpare(hand);
            });
        AssertNoGain(Math.Max(kept, fists), swapped);
    }

    [TestMethod]
    public void MovingTheWeaponToTheOtherHandIsNoFaster()
    {
        int kept = SwingsWith(rig => rig.Wear(RightHand, rig.Weapon(64, 0, 100, 100)), null);
        int swapped = SwingsWith(
            rig => rig.Wear(RightHand, rig.Weapon(64, 0, 100, 100)),
            (rig, slot) =>
            {
                int from = slot == WeaponSlot.OffHand ? LeftHand : RightHand;
                rig.OffAndOn(from, from == RightHand ? LeftHand : RightHand);
            });
        AssertNoGain(kept, swapped);
    }

    /// <summary>
    /// Bug #1026: a bar filled on a target out of range, then the attack called off, made the first hit on the next target
    /// instant.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AnAttackCalledOffDoesNotStoreItsFullBar(bool byAttackOnNobody)
    {
        using var rig = new Rig();
        rig.Wear(RightHand, rig.Weapon(64, 0, 300, 100));
        CharacterWeapon weapon = rig.Player.Weapons[WeaponSlot.MainHand];
        rig.PlaceOpponent(60);
        Assert.AreEqual(0, rig.Fight(10), "out of range");
        Assert.IsTrue(weapon.IsFullyCharged, "the bar filled");

        rig.CallOff(byAttackOnNobody);
        rig.PlaceOpponent(1);

        Assert.AreEqual(weapon.AttackSpeed, rig.FightUntilSwing(), 2 * Step, "the next target gets a whole attack");
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void CallingAnAttackOffStillOwesTheRecharge()
    {
        using var rig = new Rig();
        rig.Wear(RightHand, rig.Weapon(64, 0, 100, 500));
        rig.FightUntilSwing();
        CharacterWeapon weapon = rig.Player.Weapons[WeaponSlot.MainHand];
        double owed = weapon.RechargeRemaining;
        Assert.IsTrue(owed > 2, "fixture");

        rig.CallOff(false);

        Assert.AreEqual(owed, weapon.RechargeRemaining, 0.001);
        Assert.AreEqual(owed + weapon.AttackSpeed, rig.FightUntilSwing(), 3 * Step);
    }

    /// <summary>The target died and the client's stop comes after it: the next fight goes on from the bar as it was.</summary>
    [TestMethod]
    public void AStopAfterTheFightEndedByItselfCostsNothing()
    {
        using var rig = new Rig();
        rig.Wear(RightHand, rig.Weapon(64, 0, 300, 100));
        rig.PlaceOpponent(60);
        rig.Fight(10);
        rig.Player.SetFightingTarget(Identity.None);

        rig.CallOff(false);

        Assert.IsTrue(rig.Player.Weapons[WeaponSlot.MainHand].IsFullyCharged);
    }

    /// <summary>The weapon carries its own recharge: beside a second weapon it cannot leave it behind in the hand it swung from.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AWeaponTradingHandsWithAnotherSwingsNoMoreOften(bool throughTheInventory)
    {
        Item good = null!;
        void Arm(Rig rig, bool beside)
        {
            good = rig.Weapon(64, 0, 100, 300);
            rig.Wear(RightHand, good);
            if (beside)
                rig.Wear(LeftHand, rig.Weapon(65, 0, 3000, 100));
        }

        int Count(Action<Rig>? afterGoodSwing, bool beside = true)
        {
            using var rig = new Rig();
            Arm(rig, beside);
            int swings = 0;
            rig.Fight(FightSeconds, (r, slot) =>
            {
                if (!ReferenceEquals(r.Swung, good))
                    return;
                swings++;
                afterGoodSwing?.Invoke(r);
            });
            rig.AssertNoFailure();
            // Beside a 30 s attack the good weapon hardly swings: its recharge is held while the other one charges.
            Assert.IsTrue(swings > (beside ? 0 : 5), "the fight ran");
            return swings;
        }

        // Hands take turns to swing, so the good weapon alone is the fastest it can honestly go.
        AssertNoGain(Math.Max(Count(null), Count(null, beside: false)), Count(rig =>
        {
            int from = ReferenceEquals(rig.Player.Inventory.Equipment.Content[RightHand], good) ? RightHand : LeftHand;
            int to = from == RightHand ? LeftHand : RightHand;
            if (!throughTheInventory)
            {
                rig.Swap(from, to);
                return;
            }
            // Off, the other weapon takes the hand that owes, then the good one goes on in the hand that owes nothing.
            rig.TakeOff(from);
            rig.Moves.Tick(rig.Playfield, 0.2);
            rig.Swap(to, from);
            rig.Moves.Tick(rig.Playfield, 0.2);
            rig.EquipSpare(to);
        }));
    }

    /// <summary>In the hand a gun's recharge waits for its reload to end; put away, the two do not run out together.</summary>
    [TestMethod]
    public void PuttingAGunAwayDuringAReloadStillOwesTheRechargeAfterIt()
    {
        using var rig = new Rig();
        Item gun = rig.Gun(64, clip: 5, rechargeDelay: 300);
        rig.Wear(RightHand, gun);
        rig.FightUntilSwing();
        double owed = rig.Player.Weapons[WeaponSlot.MainHand].RechargeRemaining;
        Assert.IsTrue(owed > 2.5);
        gun.ReloadingUntilUtc = DateTime.UtcNow.AddSeconds(30);

        rig.TakeOff(RightHand);
        rig.Moves.Tick(rig.Playfield, 1);
        rig.Rest(20);
        gun.ReloadingUntilUtc = gun.ReloadingUntilUtc.AddSeconds(-20); // 20 s passed for the reload as well
        rig.EquipSpare(RightHand);
        rig.Moves.Tick(rig.Playfield, 1);

        Assert.AreSame(gun, rig.Player.Weapons[WeaponSlot.MainHand].Item);
        Assert.AreEqual(owed, rig.Player.Weapons[WeaponSlot.MainHand].RechargeRemaining, 1.0, "none of the recharge ran out during the reload");
        rig.AssertNoFailure();
    }

    /// <summary>A reload's wait stays with the gun: changing a ring, or taking the gun off and on, does not end it.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ChangingWornItemsDoesNotEndAReload(bool theGunItself)
    {
        using var rig = new Rig();
        Item gun = rig.Gun(64, clip: 5, rechargeDelay: 500);
        rig.Ammo(80, 100);
        rig.Wear(RightHand, gun);
        rig.Armor(70);
        WeaponAmmo.Spend(rig.Player.Weapons[WeaponSlot.MainHand], 5);
        WeaponAmmo.ReloadAll(rig.Player);
        Assert.IsTrue(rig.Player.Weapons[WeaponSlot.MainHand].IsReloading, "the reload runs");
        CharacterWeapon before = rig.Player.Weapons[WeaponSlot.MainHand];

        if (theGunItself)
        {
            rig.TakeOff(RightHand);
            rig.Moves.Tick(rig.Playfield, 1);
            rig.EquipSpare(RightHand);
        }
        else
            rig.ToggleArmor(70);
        rig.Moves.Tick(rig.Playfield, 1);

        CharacterWeapon after = rig.Player.Weapons[WeaponSlot.MainHand];
        Assert.AreNotSame(before, after, "the weapons were armed again");
        Assert.AreSame(gun, after.Item);
        Assert.IsTrue(after.IsReloading, "the reload still runs");
        Assert.IsFalse(WeaponAmmo.CanFire(rig.Player, after));
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void ReplacingAMartialArtsWeaponIsNoFaster()
    {
        void Arm(Rig rig)
        {
            rig.Wear(RightHand, rig.MartialArtsWeapon(64, 0, 100, 100));
            rig.MartialArtsWeapon(65, 0, 100, 100);
            Assert.IsTrue(rig.Player.Weapons.ContainsKey(WeaponSlot.CombinedMA), "the fists swing beside the weapon");
        }

        AssertNoGain(SwingsWith(Arm, null), SwingsWith(Arm, (rig, _) => rig.EquipSpare(RightHand)));
    }

    [TestMethod]
    public void AlternatingAMartialArtsWeaponWithFistsIsNoFaster()
    {
        int kept = SwingsWith(rig => rig.Wear(RightHand, rig.MartialArtsWeapon(64, 0, 100, 100)), null);
        int swapped = SwingsWith(
            rig => rig.Wear(RightHand, rig.MartialArtsWeapon(64, 0, 100, 100)),
            (rig, _) =>
            {
                if (rig.Player.Inventory.Equipment.Content.ContainsKey(RightHand))
                    rig.TakeOff(RightHand);
                else
                    rig.EquipSpare(RightHand);
            });
        AssertNoGain(kept, swapped);
    }

    [TestMethod]
    public void ChangingArmorAfterEverySwingIsNoFaster()
    {
        int kept = SwingsWith(rig => rig.Wear(RightHand, rig.Weapon(64, 0, 100, 300)), null);
        int swapped = SwingsWith(
            rig =>
            {
                rig.Wear(RightHand, rig.Weapon(64, 0, 100, 300));
                rig.Armor(70);
            },
            (rig, _) => rig.ToggleArmor(70));
        AssertNoGain(kept, swapped);
    }

    [TestMethod]
    public void ASwapCostsNoMoreThanTheRechargeAlreadyOwed()
    {
        using var rig = new Rig();
        rig.Wear(RightHand, rig.Weapon(64, 0, 100, 300));
        rig.Weapon(65, 0, 100, 100);
        rig.FightUntilSwing();

        // 1 s of the 3 s recharge has run when the quicker weapon goes on: 2 s owed, then its own 1 s attack.
        rig.Fight(1.0);
        rig.EquipSpare(RightHand);
        Assert.AreEqual(3.0, rig.FightUntilSwing(), 3 * Step);

        // From here on it swings at its own speed.
        Assert.AreEqual(2.0, rig.FightUntilSwing(), 3 * Step);
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void RechargeRunsOutWhileNotFightingEvenWithTheHandEmpty()
    {
        using var rig = new Rig();
        rig.Wear(RightHand, rig.Weapon(64, 0, 100, 300));
        rig.FightUntilSwing();
        rig.TakeOff(RightHand);
        rig.Rest(3.1);
        rig.EquipSpare(RightHand);
        rig.Rest(0.5); // the equip delay
        Assert.AreEqual(1.0, rig.FightUntilSwing(), 3 * Step, "only the weapon's own attack is left to wait for");
        rig.AssertNoFailure();
    }

    [TestMethod]
    public void SwappingOneHandLeavesTheOtherHandsRechargeAlone()
    {
        using var rig = new Rig();
        rig.Wear(RightHand, rig.Weapon(64, 0, 100, 100));
        rig.Wear(LeftHand, rig.Weapon(65, 0, 100, 400));
        rig.Weapon(66, 0, 100, 100);
        while (rig.LastSwing != WeaponSlot.OffHand)
            rig.FightUntilSwing();

        double before = rig.Player.Weapons[WeaponSlot.OffHand].RechargeRemaining;
        Assert.IsTrue(before > 3.5);
        double right = rig.Player.Weapons[WeaponSlot.MainHand].RechargeRemaining;
        rig.EquipSpare(RightHand);
        rig.Moves.Tick(rig.Playfield, 10); // the equip delay alone: no weapon clock runs
        Assert.AreEqual(before, rig.Player.Weapons[WeaponSlot.OffHand].RechargeRemaining, 1e-9);
        Assert.AreEqual(right, rig.Player.Weapons[WeaponSlot.MainHand].RechargeRemaining, 1e-9,
            "the new right weapon owes the right hand's recharge, not the left's");
        rig.AssertNoFailure();
    }

    static int SwingsWith(Action<Rig> arm, Action<Rig, WeaponSlot>? afterSwing)
    {
        using var rig = new Rig();
        arm(rig);
        int swings = rig.Fight(FightSeconds, afterSwing);
        rig.AssertNoFailure();
        Assert.IsTrue(swings > 5, "the fight ran");
        return swings;
    }

    static void AssertNoGain(int kept, int swapped)
        // One swing of slack for where the fight's end falls in a cycle.
        => Assert.IsTrue(swapped <= kept + 1, $"swapping gave {swapped} swings in {FightSeconds} s, not swapping {kept}");

    sealed class Rig : IDisposable
    {
        internal readonly Logger Log = new();
        internal readonly Session Session = new();
        internal readonly Player Player;
        internal readonly InventoryFlushService Flush;
        internal readonly InventoryMoveService Moves;
        internal readonly Playfield Playfield;
        readonly ServiceProvider _services;
        readonly Items _items = new();
        readonly Store _store = new();
        readonly NpcCharacter _opponent;
        int _nextInstance = 52410000;

        internal WeaponSlot LastSwing { get; private set; }

        /// <summary>The weapon of the last swing (null for fists).</summary>
        internal Item? Swung { get; private set; }

        internal Rig()
        {
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = PlayerId }, Log, _items) { FirstName = "Wearer" };
            Player.Inventory.Apply(new CharacterHydrationResult(), PlayerId, _items);
            Player.Stats.Set(CharacterStat.Level, 60);
            Player.Stats.Set(CharacterStat.Profession, 3);
            Player.EnterOnline(Session);

            Player wearer = Player;
            Flush = new InventoryFlushService(_ => null, () => [wearer], _store, Log);
            var actions = new InventoryActionService(_store, Flush, new Ids(), Log);
            Moves = new InventoryMoveService(Log, Flush, actions);

            Playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            var registry = new DynelRegistry();
            _services = new ServiceCollection().AddSingleton(registry).AddSingleton(new WorldSimulationAccess()).AddSingleton(Flush)
                .AddSingleton(actions).AddSingleton(Moves).BuildServiceProvider();
            SetField("<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = 4582 });
            SetField("<ResourceId>k__BackingField", 4582);
            SetField("_serviceProvider", _services);
            SetField("<FightModes>k__BackingField", DistrictFightModes.None);
            Player.Playfield = Playfield;

            _opponent = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 900001 }, _items) { Playfield = Playfield };
            _opponent.Stats.Set(CharacterStat.MaxHealth, 100_000_000, StatDetail.Base);
            _opponent.Stats.Set(CharacterStat.Health, 100_000_000, StatDetail.Base);
            _opponent.Position = new Vector3(0, 0, 1);
            Player.Position = new Vector3(0, 0, 0);
            registry.Register(Player);
            registry.Register(_opponent);
            Player.Stats.Set(CharacterStat.AggDef, 75);
            Player.RebaseWeapons();
        }

        void SetField(string name, object value)
            => typeof(Playfield).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Playfield, value);

        Item Spawn(int slot, ItemClass itemClass, int equipDelay, int slotMask)
        {
            Item item = _items.Create(5200 + slot, 5200 + slot, 50, ItemSource.Loot, instanceId: ++_nextInstance);
            item.Definition.Stats[CharacterStat.ItemClass] = (int)itemClass;
            item.Definition.Stats[CharacterStat.Slot] = slotMask;
            item.Definition.Stats[CharacterStat.EquipDelay] = equipDelay;
            item.IsPersisted = true;
            Assert.IsTrue(Player.Inventory.Inventory.Add(slot, item));
            _store.Seed(item.InstanceId);
            return item;
        }

        /// <summary>A one-handed melee weapon in the inventory; delays in centiseconds, as items carry them.</summary>
        internal Item Weapon(int slot, int equipDelay, int attackDelay, int rechargeDelay)
        {
            Item item = Spawn(slot, ItemClass.Weapon, equipDelay, (1 << RightHand) | (1 << LeftHand));
            item.Definition.Stats[CharacterStat.AttackDelay] = attackDelay;
            item.Definition.Stats[CharacterStat.RechargeDelay] = rechargeDelay;
            item.Definition.Stats[CharacterStat.AttackRange] = 10;
            item.Definition.Stats[CharacterStat.MultiMelee] = 1;
            item.Definition.Stats[CharacterStat.InitiativeType] = (int)CharacterStat.MeleeInit;
            return item;
        }

        internal Item Gun(int slot, int clip, int rechargeDelay)
        {
            Item item = Weapon(slot, 0, 100, rechargeDelay);
            item.Definition.Stats[CharacterStat.AmmoType] = 1;
            item.Definition.Stats[CharacterStat.MaxEnergy] = clip;
            return item;
        }

        internal Item Ammo(int slot, int rounds)
        {
            Item item = Spawn(slot, (ItemClass)0, 0, 0);
            item.Definition.Stats[CharacterStat.AmmoType] = 1;
            item.StackCount = rounds;
            return item;
        }

        internal Item MartialArtsWeapon(int slot, int equipDelay, int attackDelay, int rechargeDelay)
        {
            Item item = Weapon(slot, equipDelay, attackDelay, rechargeDelay);
            item.Definition.Stats[CharacterStat.MartialArts] = 1;
            return item;
        }

        internal Item Armor(int slot) => Spawn(slot, ItemClass.Armor, 0, 1 << 1);

        /// <summary>The client drags an item, through the engine's move handler.</summary>
        internal void Move(Identity source, int targetPlacement)
            => Moves.Handle(Player, new ClientMoveItemToInventory
            {
                Identity = Player.Identity, SourceContainer = source, Slot = targetPlacement
            });

        /// <summary>Wears a weapon before the fight, whatever its equip delay.</summary>
        internal void Wear(int hand, Item weapon)
        {
            Move(In(IdentityType.Inventory, SlotOf(weapon)), hand);
            Moves.Tick(Playfield, 10);
            Assert.AreSame(weapon, Player.Inventory.Equipment.Content[hand], "worn");
        }

        /// <summary>Puts the first weapon in the inventory into <paramref name="hand"/>, replacing the one there.</summary>
        internal void EquipSpare(int hand)
        {
            KeyValuePair<int, Item> spare = Player.Inventory.Inventory.Content
                .Where(entry => entry.Value.IsWieldableCombatWeapon()).OrderBy(entry => entry.Key).First();
            Move(In(IdentityType.Inventory, spare.Key), hand);
        }

        internal void TakeOff(int hand) => Move(In(IdentityType.WeaponPage, hand), 0x6F);

        /// <summary>Drags the weapon in one hand onto the other hand.</summary>
        internal void Swap(int from, int to) => Move(In(IdentityType.WeaponPage, from), to);

        /// <summary>Off, then on again as soon as the server has taken it off.</summary>
        internal void OffAndOn(int from, int to)
        {
            TakeOff(from);
            _equipWhenFree = (from, to);
        }

        (int From, int To)? _equipWhenFree;

        /// <summary>Puts the armor on, or takes it off when it is on.</summary>
        internal void ToggleArmor(int slot)
        {
            int worn = Player.Inventory.Armor.Offset;
            if (Player.Inventory.Armor.Content.ContainsKey(worn))
                Move(In(IdentityType.ArmorPage, worn), slot);
            else
                Move(In(IdentityType.Inventory, slot), worn);
        }

        static Identity In(IdentityType type, int slot) => new() { Type = type, Instance = slot };

        int SlotOf(Item item) => Player.Inventory.Inventory.Content.Single(entry => ReferenceEquals(entry.Value, item)).Key;

        /// <summary>Fights for <paramref name="seconds"/>, calling <paramref name="afterSwing"/> on each swing; returns the swings.</summary>
        internal int Fight(double seconds, Action<Rig, WeaponSlot>? afterSwing = null)
        {
            Player.SetFightingTarget(_opponent.Identity);
            int swings = 0;
            for (int i = 0; i < (int)Math.Round(seconds / Step); i++)
            {
                if (!TickOnce("TickCombat"))
                    continue;
                swings++;
                afterSwing?.Invoke(this, LastSwing);
            }

            return swings;
        }

        /// <summary>Seconds fought until the next swing.</summary>
        internal double FightUntilSwing()
        {
            Player.SetFightingTarget(_opponent.Identity);
            for (int i = 1; i < 1000; i++)
                if (TickOnce("TickCombat"))
                    return i * Step;
            Assert.Fail("no swing");
            return 0;
        }

        /// <summary>Moves the opponent to <paramref name="metres"/> ahead of the player.</summary>
        internal void PlaceOpponent(double metres) => _opponent.Position = new Vector3(0, 0, metres);

        /// <summary>The client's stop: the StopFight request, or an Attack on nobody.</summary>
        internal void CallOff(bool byAttackOnNobody)
        {
            Session.BindPlayer(Player);
            if (byAttackOnNobody)
                new AttackMessageHandler().Handle(new AttackMessage { Identity = Player.Identity, Target = Identity.None }, Session);
            else
                new StopFightMessageHandler().Handle(new StopFightMessage { Identity = Player.Identity }, Session);
            Assert.AreEqual(Identity.None, Player.FightingTarget);
        }

        /// <summary>Time passes with no fighting target.</summary>
        internal void Rest(double seconds)
        {
            Player.SetFightingTarget(Identity.None);
            for (int i = 0; i < (int)Math.Round(seconds / Step); i++)
                TickOnce("TickIdleRecharge");
        }

        /// <summary>One tick of equip delays and the character's own weapon clock; true when a weapon swung.</summary>
        bool TickOnce(string clock)
        {
            Moves.Tick(Playfield, Step);
            if (_equipWhenFree is (int from, int to) && !Player.Inventory.Equipment.Content.ContainsKey(from))
            {
                _equipWhenFree = null;
                EquipSpare(to);
            }

            List<KeyValuePair<WeaponSlot, CharacterWeapon>> charging =
                Player.Weapons.Where(entry => entry.Value.State == WeaponState.Attacking).ToList();
            typeof(Character).GetMethod(clock, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Player, [Step]);
            foreach (KeyValuePair<WeaponSlot, CharacterWeapon> entry in charging)
            {
                if (entry.Value.State != WeaponState.Recharging)
                    continue;
                LastSwing = entry.Key;
                Swung = entry.Value.Item;
                return true;
            }

            return false;
        }

        internal void AssertNoFailure()
        {
            Assert.AreEqual(string.Empty, Log.Problems);
            Assert.IsFalse(Player.IsPersistenceQuarantined);
        }

        public void Dispose()
        {
            Flush.Dispose();
            _services.Dispose();
        }
    }

    sealed class Store : ICharacterCoalesceCommit, ITradePersistence, IInventoryMutationPersistence
    {
        readonly ConcurrentDictionary<int, bool> _rows = new();

        internal void Seed(int instanceId) => _rows[instanceId] = true;

        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks)
        {
            foreach (ItemInstanceRecord insert in inserts)
                _rows[insert.InstanceId] = true;
        }

        public void Persist(TradePersistenceBatch batch) { }

        public void Persist(InventoryMutationBatch batch) { }
    }

    sealed class Logger : IZoneLogger
    {
        readonly object _sync = new();
        string _problems = string.Empty;

        internal string Problems { get { lock (_sync) return _problems; } }

        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { lock (_sync) _problems += "WARN " + message + Environment.NewLine; }
        public void Error(string message) { lock (_sync) _problems += "ERROR " + message + Environment.NewLine; }
        public void Error(Exception exception, string message) { lock (_sync) _problems += "ERROR " + message + " " + exception + Environment.NewLine; }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        internal readonly ConcurrentQueue<MessageBody> Sent = new();
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Enqueue(body);
        public void Send(MessageBody body, int sender, int receiver) => Sent.Enqueue(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Items : IItemBuilder
    {
        int _next = 51322700;

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Create(lowId, highId, quality, source, stackCount);
            item.AssignInstanceId(Interlocked.Increment(ref _next));
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 51330000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }
}
