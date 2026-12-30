namespace ZoneEngine_New.Tests
{
    using System.Collections.Generic;
    using System.Linq;

    using AORebirth.Enums;

    using Microsoft.VisualStudio.TestTools.UnitTesting;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;

    /// <summary>
    /// Bug #1208: Ground Chief Mikkelsen's debuff waves (nanos 269660, 269663 to 269665) give each player the one effect
    /// of their profession group, asked with ranges on VisualProfession. An agent under False Profession was checked with
    /// the shown and the real profession on every range, and took two or three effects.
    /// </summary>
    [TestClass]
    public sealed class ProfessionGroupEffectTests
    {
        const int Agent = 5;

        [TestMethod]
        [DataRow(Agent, Agent, 1, DisplayName = "an agent as itself")]
        [DataRow(Agent, 1, 0, DisplayName = "an agent as a soldier")]
        [DataRow(Agent, 6, 1, DisplayName = "an agent as an adventurer")]
        [DataRow(Agent, 10, 2, DisplayName = "an agent as a doctor")]
        [DataRow(Agent, 12, 3, DisplayName = "an agent as a meta-physicist")]
        [DataRow(10, 10, 2, DisplayName = "a doctor")]
        public void EachPlayerTakesTheEffectOfTheOneGroupTheyShow(int profession, int shown, int group)
        {
            Player player = PlayerOf(profession, shown);

            int[] matched = Groups().Select((requirements, index) => (requirements, index))
                .Where(entry => Meets(player, entry.requirements)).Select(entry => entry.index).ToArray();

            CollectionAssert.AreEqual(new[] { group }, matched, "groups: " + string.Join(", ", matched));
        }

        /// <summary>What the second look at the real profession is for: an agent's own nanos under a disguise.</summary>
        [TestMethod]
        public void ADisguisedAgentStillUsesItsOwnNanosAndTheShownProfessions()
        {
            Player player = PlayerOf(Agent, 12);

            Assert.IsTrue(Meets(player, [Leaf(Operator.EqualTo, Agent)]), "its own");
            Assert.IsTrue(Meets(player, [Leaf(Operator.EqualTo, 12)]), "the shown profession's");
            Assert.IsFalse(Meets(player, [Leaf(Operator.EqualTo, 10)]), "someone else's");
        }

        /// <summary>The four groups as the nanos write them: under 4, 4 to 6, 7 to 10, 11 to 15.</summary>
        static List<ItemRequirement>[] Groups() =>
        [
            [Leaf(Operator.LessThan, 4)],
            [Leaf(Operator.GreaterThan, 3), Leaf(Operator.LessThan, 7), And()],
            [Leaf(Operator.GreaterThan, 6), Leaf(Operator.LessThan, 11), And()],
            [Leaf(Operator.GreaterThan, 10), Leaf(Operator.LessThan, 16), And()]
        ];

        static bool Meets(Player player, List<ItemRequirement> requirements)
            => ItemTemplate.MeetsRequirements(requirements, stat => player.Stats.Get(stat), player.ResolveRequirement);

        static ItemRequirement Leaf(Operator test, int value)
            => new() { StatNumber = (int)CharacterStat.VisualProfession, Operator = (int)test, Value = value };

        static ItemRequirement And() => new() { Operator = (int)Operator.And };

        static Player PlayerOf(int profession, int shown)
        {
            Player player = TestWorld.CreatePlayer(5);
            player.Stats.Set(CharacterStat.Profession, profession);
            player.Stats.Set(CharacterStat.VisualProfession, shown);
            return player;
        }
    }
}
