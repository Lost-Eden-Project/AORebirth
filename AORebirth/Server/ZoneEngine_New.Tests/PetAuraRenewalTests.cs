namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using LostEden.Protocol.Messages.N3Messages;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Nanos;

    /// <summary>
    /// Bug #243: an aura's CastOnPets ran once, when the aura was cast, so the shield it gave a pet ran out while the aura
    /// went on. The real nanos run through the engine; a pet gets each pulse once, from the aura's CastOnPets.
    /// </summary>
    [TestClass]
    public sealed class PetAuraRenewalTests
    {
        const int PlayfieldId = 127;
        const string EngineerPet = "RMM6";

        const int PreNullityCocoon = 273341;
        const int PreNullityOnPets = 302414;
        const int PreNullityOnTeam = 302379;

        /// <summary>Reflect, speech and cocoon auras: parent, what the pet gets, seconds between pulses.</summary>
        [DataTestMethod]
        [DataRow(PreNullityCocoon, PreNullityOnPets, 30, DisplayName = "Empowered Pre-Nullity Cocoon")]
        [DataRow(233099, 233082, 60, DisplayName = "Empowered Partial Harmonic Cocoon")]
        [DataRow(155805, 155802, 20, DisplayName = "Motivational Speech: Triumphant Pose")]
        public void EveryPulseRenewsThePetsBuffOnce(int aura, int onPet, int seconds)
        {
            using var zone = new RealDataZone(PlayfieldId);
            (Player owner, NpcCharacter pet) = OwnerWithPet(zone);
            DateTime start = DateTime.UtcNow;

            Assert.IsTrue(NanoRuntime.TryApplyImmediate(owner, owner, aura, zone.Items, new StubInventoryRepository(), start));
            Assert.IsTrue(pet.TryGetBuff(onPet, out Buff? last) && last != null, "the cast reaches the pet");

            for (int pulse = 1; pulse <= 12; pulse++)
            {
                NanoRuntime.Tick(owner, start.AddSeconds(seconds * pulse + 1));
                Assert.IsTrue(pet.TryGetBuff(onPet, out Buff? now) && now != null);
                Assert.AreNotSame(last, now, "pulse " + pulse + " renews it");
                Assert.AreEqual(last!.NanoInstance + 1, now!.NanoInstance, "pulse " + pulse + " lands once, not from the team cast as well");
                last = now;
            }

            Assert.AreEqual(1, pet.Buffs.Count, "nothing stacks");
        }

        [TestMethod]
        public void ThePetsStrongerShieldIsNeverOfferedTheTeamsWeakerOne()
        {
            using var zone = new RealDataZone(PlayfieldId);
            (Player owner, NpcCharacter pet) = OwnerWithPet(zone);
            DateTime start = DateTime.UtcNow;
            NanoRuntime.TryApplyImmediate(owner, owner, PreNullityCocoon, zone.Items, new StubInventoryRepository(), start);
            var session = (RecordingZoneSession)owner.Session!;

            for (int second = 1; second <= 240; second++)
                NanoRuntime.Tick(owner, start.AddSeconds(second));

            Assert.IsTrue(pet.TryGetBuff(PreNullityOnPets, out _));
            Assert.IsFalse(pet.TryGetBuff(PreNullityOnTeam, out _));
            Assert.IsTrue(owner.TryGetBuff(PreNullityOnTeam, out _), "the owner has the team's");
            Assert.AreEqual(0, session.Sent.OfType<FeedbackMessage>().Count(), "no refusals to read");
        }

        [TestMethod]
        public void ACancelledAuraRenewsNothing()
        {
            using var zone = new RealDataZone(PlayfieldId);
            (Player owner, NpcCharacter pet) = OwnerWithPet(zone);
            DateTime start = DateTime.UtcNow;
            NanoRuntime.TryApplyImmediate(owner, owner, PreNullityCocoon, zone.Items, new StubInventoryRepository(), start);
            Assert.IsTrue(pet.TryGetBuff(PreNullityOnPets, out Buff? landed));

            Assert.AreEqual(BuffRemovalOutcome.Removed, NanoRuntime.TryCancelBuff(owner, PreNullityCocoon));
            NanoRuntime.Tick(owner, start.AddSeconds(100));

            Assert.IsTrue(pet.TryGetBuff(PreNullityOnPets, out Buff? kept));
            Assert.AreSame(landed, kept, "it runs out on its own time");
        }

        static (Player Owner, NpcCharacter Pet) OwnerWithPet(RealDataZone zone)
        {
            Player owner = zone.Player(220);
            owner.Stats.Set(CharacterStat.MaxNCU, 2000);
            NpcCharacter? pet = zone.Pets.Summon(owner, EngineerPet, 220, -1);
            if (pet == null)
                Assert.Inconclusive("The runtime GameData has no " + EngineerPet + " (set AO_REBIRTH_GAMEDATA_PATH).");
            pet!.Stats.Set(CharacterStat.MaxNCU, 2000);
            return (owner, pet);
        }
    }
}
