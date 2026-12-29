namespace AORebirth.Tools.SweepCheckpointDaoValidation
{
    using System;
    using AORebirth.Database.Domain.Characters;
    using AORebirth.Interfaces.Persistence.Characters;
    using MySqlConnector;

    internal static partial class Program
    {
        /// <summary>An NPC's timed flag is stored with the hand-in's item or not at all, and its end only moves later.</summary>
        private static void ValidateNpcFlags(string connectionString)
        {
            var dao = new MySqlCharacterPersistenceDao(() => new MySqlConnection(connectionString));
            CharacterInventoryMutationData HandIn(long end) => new CharacterInventoryMutationData
            {
                CharacterId = ArtifactOwner,
                NpcFlag = new NpcFlagData { PlayfieldId = 710, NpcHash = "ELFA", Name = "reward", ExpiresAtUtcTicks = end }
            };
            long End() => Scalar(connectionString, "SELECT COALESCE(MAX(ExpiresAtUtcTicks),0) FROM npc_script_state WHERE PlayfieldId=710 AND NpcHash='ELFA' AND Name='reward'");

            CharacterInventoryMutationData refused = HandIn(100);
            refused.Locations = new[] { new ItemLocationData { InstanceId = 889999, ContainerType = 0, ContainerInstance = ArtifactOwner, ContainerPlacement = 889999 } };
            Expect<InvalidOperationException>(() => dao.CommitInventoryMutation(refused), "hand-in-of-a-missing-item-is-refused");
            Require(End() == 0, "refused-hand-in-stores-no-flag");

            dao.CommitInventoryMutation(HandIn(200));
            Require(End() == 200, "hand-in-stores-the-flag");
            dao.CommitInventoryMutation(HandIn(300));
            Require(End() == 300, "a-later-hand-in-extends-it");
            dao.CommitInventoryMutation(HandIn(250));
            Require(End() == 300, "a-late-write-of-an-earlier-hand-in-never-shortens-it");
        }
    }
}
