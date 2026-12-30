namespace ZoneEngine_New.Tests
{
    using System;
    using System.Linq;

    using AORebirth.Enums;
    using AORebirth.World.Contracts.V1;

    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.World;

    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Bug #1102: Decision by Committee (258659) summons four executives in one pet slot, and each replaced the one before
    /// it. The real nano runs through the engine's own summoning; the pet count may never pass the four it lists.
    /// </summary>
    [TestClass]
    public sealed class PetsSummonedTogetherTests
    {
        const int DecisionByCommittee = 258659;
        const int PlayfieldId = 127;

        /// <summary>An Engineer dog: an ordinary pet of the same (support) slot.</summary>
        const string OrdinarySupportPet = "RMM6";

        static readonly string[] Executives = ["CTXM", "NXPX", "OJFD", "XIJR"];

        [TestMethod]
        public void OneCastBringsAllFourAndAnotherReplacesThem()
        {
            using var zone = new RealDataZone(PlayfieldId);
            Player trader = zone.Player(220);

            Cast(zone, trader);
            CollectionAssert.AreEquivalent(Executives, Hashes(trader));
            NpcCharacter[] first = [.. trader.OwnedPets.All];
            Assert.AreEqual(4, first.Select(pet => pet.Name).Distinct().Count(), "each under its own name");
            Assert.IsTrue(first.All(pet => pet.Pet!.ExpiresUtc is DateTime until && until <= DateTime.UtcNow.AddSeconds(60)), "for a minute");

            Cast(zone, trader);
            CollectionAssert.AreEquivalent(Executives, Hashes(trader), "never more than the cast lists");
            Assert.IsFalse(trader.OwnedPets.All.Intersect(first).Any(), "all four are new");
            Assert.AreEqual(4, zone.Npcs.Count(), "the replaced ones left the world");
        }

        [TestMethod]
        public void TheGroupAndAnOrdinaryPetOfTheSlotReplaceEachOther()
        {
            using var zone = new RealDataZone(PlayfieldId);
            Player trader = zone.Player(220);

            zone.Pets.Summon(trader, OrdinarySupportPet, 220, -1);
            zone.Pets.Summon(trader, OrdinarySupportPet, 220, -1);
            CollectionAssert.AreEqual(new[] { OrdinarySupportPet }, Hashes(trader), "an ordinary pet summoned twice is one pet");

            Cast(zone, trader);
            CollectionAssert.AreEquivalent(Executives, Hashes(trader), "the group takes the slot");

            zone.Pets.Summon(trader, OrdinarySupportPet, 220, -1);
            CollectionAssert.AreEqual(new[] { OrdinarySupportPet }, Hashes(trader), "and an ordinary pet takes it back from all four");
            Assert.AreEqual(1, zone.Npcs.Count());
        }

        [TestMethod]
        public void AllFourArriveOnAnotherZoneInstanceOnce()
        {
            using var zone = new RealDataZone(PlayfieldId);
            Player trader = zone.Player(220);
            Cast(zone, trader);
            TransferEnvelope envelope = CrossInstanceTransfer.BuildEnvelope(trader, PlayfieldId, new Vector3(0, 0, 0),
                new Quaternion(0, 0, 0, 1), ArrivalKind.ArrivalZone, 0);

            using var destination = new RealDataZone(PlayfieldId);
            Player arrived = destination.Player(220);
            EnvelopeApplier.SummonPets(destination.Playfield, arrived, envelope, new StubLogger());
            CollectionAssert.AreEquivalent(Executives, Hashes(arrived));

            EnvelopeApplier.SummonPets(destination.Playfield, arrived, envelope, new StubLogger());
            CollectionAssert.AreEquivalent(Executives, Hashes(arrived), "an envelope applied twice adds nobody");
        }

        /// <summary>
        /// The owner logs out in a city house, logs in outside, summons again and walks back in while the first pets still
        /// wait there: they were added to the new ones, more each time.
        /// </summary>
        [TestMethod]
        public void PetsWaitingForTheirOwnerDoNotJoinTheOnesSummonedMeanwhile()
        {
            using var zone = new RealDataZone(PlayfieldId);
            Player trader = zone.Player(220);

            zone.Pets.Summon(trader, OrdinarySupportPet, 220, -1);
            zone.Pets.AwaitOwnerReturn(trader);
            Cast(zone, trader);
            zone.Pets.ReclaimAwaitingPets(trader);
            CollectionAssert.AreEquivalent(Executives, Hashes(trader), "the slot was filled meanwhile");
            Assert.AreEqual(4, zone.Npcs.Count(), "the waiting pet left the world");

            zone.Pets.AwaitOwnerReturn(trader);
            Cast(zone, trader);
            zone.Pets.ReclaimAwaitingPets(trader);
            CollectionAssert.AreEquivalent(Executives, Hashes(trader), "four, not eight");
            Assert.AreEqual(4, zone.Npcs.Count());
        }

        [TestMethod]
        public void PetsSummonedTogetherAllComeBackToAReturningOwner()
        {
            using var zone = new RealDataZone(PlayfieldId);
            Player trader = zone.Player(220);
            Cast(zone, trader);

            zone.Pets.AwaitOwnerReturn(trader);
            Assert.AreEqual(0, trader.OwnedPets.Count);
            zone.Pets.ReclaimAwaitingPets(trader);

            CollectionAssert.AreEquivalent(Executives, Hashes(trader));
        }

        /// <summary>Calling of Belamorte lists one pet per level range: those still replace one another.</summary>
        [TestMethod]
        public void AlternativesWithCriteriaAreNotAGroup()
        {
            using var zone = new RealDataZone(PlayfieldId);
            ItemTemplate belamorte = zone.Items.CreateTemplate(125746, 125746, 1);
            ItemSpell[] summons = [.. belamorte.SpellList.Values.SelectMany(spells => spells).Where(spell => spell.Is(FunctionType.SummonPet))];
            Assert.IsTrue(summons.Length > 1, "fixture");

            foreach (ItemSpell spell in summons.Where(spell => spell.Requirements.Count > 0))
                Assert.AreEqual(0, ItemUseFunctions.SummonedTogether(spell, belamorte).Count);
        }

        static void Cast(RealDataZone zone, Player trader)
        {
            ItemTemplate nano = zone.Items.CreateTemplate(DecisionByCommittee, DecisionByCommittee, 1);
            Assert.IsTrue(nano.ExecuteOnUseSpells(trader, zone.Playfield.GetRequiredService<IInventoryRepository>(), zone.Items));
        }

        static string[] Hashes(Player owner) => [.. owner.OwnedPets.All.Select(pet => pet.Pet!.Hash)];
    }
}
