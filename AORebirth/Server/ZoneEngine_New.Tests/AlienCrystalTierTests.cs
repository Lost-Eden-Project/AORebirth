namespace ZoneEngine_New.Tests;

using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Nanos;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #282: an alien wears the whole set of alien nano crystals, one per level tier, and learnt all of them, so a level
/// 195 Ankari cast the 23 damage gaze of a level 1 as often as its own nanos. A crystal's level criteria now decide who
/// learns it, and an alien too weak for everything in its own tier keeps the best one below instead of falling silent.
/// </summary>
[TestClass]
public sealed class AlienCrystalTierTests
{
    const int PulseLevel1To29 = 250093;
    const int CloudLevel181To249 = 250107;
    const int CloudLevel249Up = 250111;
    const int GazeLevel1To29 = 250209;
    const int StrikeLevel181To249 = 250223;

    [TestMethod]
    [DataRow(10)]
    [DataRow(195)]
    [DataRow(260)]
    public void AnAnkariLearnsOnlyTheNanosOfItsOwnLevel(int level)
    {
        using var zone = new RealDataZone(4321);
        NpcCharacter ankari = zone.Npc("ANOE", level, new Vector3(0, 0, 0));

        Assert.AreEqual(level < 30, ankari.UploadedNanoIds.Contains(PulseLevel1To29));
        Assert.AreEqual(level < 30, ankari.UploadedNanoIds.Contains(GazeLevel1To29));
        Assert.AreEqual(level is > 180 and < 250, ankari.UploadedNanoIds.Contains(CloudLevel181To249));
        Assert.AreEqual(level is > 180 and < 250, ankari.UploadedNanoIds.Contains(StrikeLevel181To249));
        Assert.AreEqual(level > 248, ankari.UploadedNanoIds.Contains(CloudLevel249Up));
    }

    /// <summary>
    /// ARAYOH is a Wing Commander whose nano skill reaches the level 61-129 stare only later, and whose level 60 has no
    /// crystal of its own at all; ARKVZY a pilot whose nano pool never holds what the heals of its level cost.
    /// </summary>
    [TestMethod]
    [DataRow("ARAYOH")]
    [DataRow("ARKVZY")]
    [DataRow("AEMD")]
    [DataRow("ANOE")]
    public void NoAlienLosesItsLastAttackOrHealToTheLevelTiers(string hash)
    {
        using var zone = new RealDataZone(4321);
        foreach (int level in new[] { 20, 30, 45, 60, 75, 100, 125, 150, 180, 195, 205, 220, 250, 300 })
        {
            NpcCharacter alien = zone.Npc(hash, level, new Vector3(0, 0, 0));
            foreach (bool hostile in new[] { true, false })
            {
                List<int> worn = Castable(alien, WornCrystalNanos(alien), hostile);
                List<int> learnt = Castable(alien, alien.UploadedNanoIds, hostile);
                Assert.AreEqual(worn.Count > 0, learnt.Count > 0,
                    hash + " level " + level + (hostile ? " attacks" : " heals") + ": of " + string.Join(",", worn));
            }
        }
    }

    [TestMethod]
    public void AnAlienTooWeakForItsOwnTierKeepsOnlyTheBestOneBelow()
    {
        using var zone = new RealDataZone(4321);
        NpcCharacter commander = zone.Npc("ARAYOH", 60, new Vector3(0, 0, 0));

        List<int> attacks = Castable(commander, commander.UploadedNanoIds, hostile: true);

        CollectionAssert.AreEqual(new[] { 250211 }, attacks, "the level 21-59 stare, not the level 1-29 gaze");
    }

    static List<int> Castable(NpcCharacter npc, IEnumerable<int> nanos, bool hostile)
        => nanos.Where(id => NanoRuntime.CanCastAtFullNano(npc, id, out bool isHostile) && isHostile == hostile).ToList();

    /// <summary>What the alien learnt before: every nano of every crystal it wears.</summary>
    static IEnumerable<int> WornCrystalNanos(NpcCharacter npc)
        => npc.Equipment.EnumerateSlots()
            .SelectMany(slot => slot.Value.SpellList.Values)
            .SelectMany(spells => spells)
            .Where(spell => spell.Is(AORebirth.Enums.FunctionType.UploadNano) && spell.TryReadInt(0, out _))
            .Select(spell => spell.TryReadInt(0, out int id) ? id : 0)
            .Distinct();
}
