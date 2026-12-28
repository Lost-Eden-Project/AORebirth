namespace ZoneEngine_New.Tests;

using AORebirth.Enums;

using LostEden.Protocol.GameData;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Mobs;

/// <summary>
/// Team request #232: a weapon delay over 5 s was taken as 1 s, so Cerubin's tentacles swung their slowest and heaviest
/// weapons fastest. Every weapon keeps the delay its item has.
/// </summary>
[TestClass]
public sealed class SlowWeaponDelayTests
{
    [TestMethod]
    [DataRow(2900, 600, 29.0, 6.0, DisplayName = "Tentacle-Lazy1")]
    [DataRow(300, 1700, 3.0, 17.0, DisplayName = "Tentacle-Lazy2")]
    [DataRow(575, 575, 5.75, 5.75, DisplayName = "Tentacle-Shock2")]
    [DataRow(1200, 500, 12.0, 5.0, DisplayName = "Supernova")]
    [DataRow(500, 500, 5.0, 5.0, DisplayName = "5 s stays 5 s")]
    [DataRow(150, 120, 1.5, 1.2, DisplayName = "A quick one keeps its pace")]
    public void AMonsterWeaponSwingsAtItsOwnDelay(int attack, int recharge, double attackSeconds, double rechargeSeconds)
    {
        CharacterWeapon weapon = Arm(attack, recharge);
        Assert.AreEqual(attackSeconds, weapon.BaseAttackSpeed, 0.001);
        Assert.AreEqual(rechargeSeconds, weapon.BaseRechargeSpeed, 0.001);
    }

    [TestMethod]
    public void AWeaponWithoutDelaysSwingsAtTheDefaultPace()
    {
        CharacterWeapon weapon = Arm(0, (int)CharacterStat.Unset);
        Assert.AreEqual(CharacterWeapon.DefaultAttackSpeedSeconds, weapon.BaseAttackSpeed, 0.001);
        Assert.AreEqual(CharacterWeapon.DefaultRechargeSpeedSeconds, weapon.BaseRechargeSpeed, 0.001);
    }

    static CharacterWeapon Arm(int attack, int recharge)
    {
        var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = 1 }, new StubItemBuilder());
        var item = new Item
        {
            LowId = 246770, HighId = 246770, Quality = 1, StackCount = 1, Source = ItemSource.Other,
            Definition = new ItemTemplate
            {
                Id = 246770, Name = "Tentacle", Quality = 1,
                Stats = new() { [CharacterStat.AttackDelay] = attack, [CharacterStat.RechargeDelay] = recharge }
            }
        };
        // The arming every weapon goes through, a player's or an NPC's.
        typeof(Character).GetMethod("ArmFromItem", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(npc, [WeaponSlot.Npc0, item, 0, null]);
        return npc.Weapons[WeaponSlot.Npc0];
    }
}
