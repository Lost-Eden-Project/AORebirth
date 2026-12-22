namespace AORebirth.Tools.SweepCheckpointDaoValidation
{
    using System.Globalization;
    using AORebirth.Database.Domain.Characters;
    using AORebirth.Interfaces.Persistence.Characters;
    using MySqlConnector;

    internal static partial class Program
    {
        private const int MailItemContainer = 0xC773;
        private const int DeletedCharacter = 999;

        /// <summary>
        /// A letter for a character deleted since the zone checked: the write stores the rest of its transaction and leaves
        /// the letter, with its item and credits, in the acting character's own mailbox.
        /// </summary>
        private static void ValidateUndeliverableMail(string connectionString)
        {
            var dao = new MySqlCharacterPersistenceDao(() => new MySqlConnection(connectionString));
            Run(connectionString, "INSERT INTO item_instances (InstanceId,ContainerType,ContainerInstance,ContainerPlacement,ItemType,LowId,HighId,Quality,StackCount,Source) "
                + "VALUES (880001,104,101,70,1,1000,1000,1,1,1),(880002," + MailItemContainer + ",7002,0,1,1000,1000,1,1,1)");

            var send = new MailMutationData
            {
                Kind = MailMutationKind.Send, MailId = 7001, RecipientId = DeletedCharacter, SenderId = ArtifactOwner, SenderName = "Validation101",
                Subject = "gone", Body = "x", Cod = 500, ItemInstanceId = 880001
            };
            dao.CommitInventoryMutation(new CharacterInventoryMutationData
            {
                CharacterId = ArtifactOwner, Mail = send,
                Locations = new[] { new ItemLocationData { InstanceId = 880001, ContainerType = MailItemContainer, ContainerInstance = 7001, ContainerPlacement = 0 } }
            });
            Require(send.Undeliverable && Scalar(connectionString, "SELECT COUNT(*) FROM mail WHERE MailId=7001 AND RecipientId=101 AND SenderId=0 "
                    + "AND Cod=0 AND Returned=1 AND ItemInstanceId=880001") == 1
                && Scalar(connectionString, "SELECT COUNT(*) FROM item_instances WHERE InstanceId=880001 AND ContainerInstance=7001") == 1,
                "letter-to-a-deleted-character-comes-back-to-its-sender");

            // The same write object, sent again to someone who exists: the answer is for this write, not the last one.
            var normal = new MailMutationData
            {
                Kind = MailMutationKind.Send, MailId = 7003, RecipientId = ArtifactOtherCharacter, SenderId = ArtifactOwner,
                SenderName = "Validation101", Subject = "hello", Credits = 5, Undeliverable = true
            };
            dao.CommitInventoryMutation(new CharacterInventoryMutationData { CharacterId = ArtifactOwner, Mail = normal });
            Require(!normal.Undeliverable && Scalar(connectionString,
                    "SELECT COUNT(*) FROM mail WHERE MailId=7003 AND RecipientId=102 AND SenderId=101 AND Credits=5 AND Returned=0") == 1,
                "ordinary-letter-is-stored-as-before");

            Run(connectionString, "INSERT INTO mail (MailId,RecipientId,SenderId,SenderName,Subject,Body,Credits,Cod,ItemInstanceId,Returned,SentAtUtc,ReadAtUtc) "
                + "VALUES (7002,101," + DeletedCharacter + ",'Gone','cod','',0,900,880002,0,UTC_TIMESTAMP(6),NULL)");
            var back = new MailMutationData
            {
                Kind = MailMutationKind.Return, MailId = 7002, RecipientId = ArtifactOwner, ExpectedSenderId = DeletedCharacter, Cod = 900,
                ItemInstanceId = 880002, SenderName = "Validation101", Subject = "Returned: cod"
            };
            dao.CommitInventoryMutation(new CharacterInventoryMutationData { CharacterId = ArtifactOwner, Mail = back });
            Require(back.Undeliverable && Scalar(connectionString, "SELECT COUNT(*) FROM mail WHERE MailId=7002 AND RecipientId=101 AND SenderId="
                    + DeletedCharacter.ToString(CultureInfo.InvariantCulture) + " AND Cod=900 AND Returned=0 AND Subject='cod' AND ItemInstanceId=880002") == 1,
                "return-to-a-deleted-character-leaves-the-letter-whole");
        }

        private static void Run(string connectionString, string sql)
        {
            using (MySqlConnection connection = Open(connectionString))
            using (var command = new MySqlCommand(sql, connection))
                command.ExecuteNonQuery();
        }
    }
}
