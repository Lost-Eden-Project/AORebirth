namespace AORebirth.Tools.SweepCheckpointDaoValidation
{
    using System;
    using AORebirth.Database.Domain.Characters;
    using AORebirth.Database.Domain.Quests;
    using MySqlConnector;

    internal static partial class Program
    {
        /// <summary>
        /// A mission key in a letter leaves it, uncharged, when the mission ends. A letter whose key was retired before that
        /// rule is emptied by the expiry sweep, and a letter with a live item is left alone by both.
        /// </summary>
        private static void ValidateMailedMissionKeys(string connectionString)
        {
            const int OldKey = 880101, Sword = 880102;
            var dao = new MySqlCharacterPersistenceDao(() => new MySqlConnection(connectionString));
            var quests = new MySqlCharacterQuestDao(() => new MySqlConnection(connectionString));
            ArtifactCase quest = SeedArtifactQuest(quests, connectionString, 9, 0, 0);
            Run(connectionString, "UPDATE item_instances SET ContainerType=" + MailItemContainer
                + ",ContainerInstance=7101,ContainerPlacement=0 WHERE InstanceId=" + quest.KeyInstanceId);
            Run(connectionString, "INSERT INTO item_instances (InstanceId,ContainerType,ContainerInstance,ContainerPlacement,ItemType,LowId,HighId,Quality,StackCount,Source) "
                + "VALUES (" + OldKey + ",0,0," + OldKey + ",1,28577,28577,1,1,1),(" + Sword + "," + MailItemContainer + ",7103,0,1,1000,1000,1,1,1)");
            Run(connectionString, "INSERT INTO mail (MailId,RecipientId,SenderId,SenderName,Subject,Body,Credits,Cod,ItemInstanceId,Returned,SentAtUtc,ReadAtUtc) VALUES "
                + "(7101,102,101,'A','key','',0,900," + quest.KeyInstanceId + ",0,'2020-01-01',NULL),"
                + "(7102,102,101,'A','old key','',0,900," + OldKey + ",0,'2020-01-01',NULL),"
                + "(7104,102,101,'A','credits','',25,0,NULL,0,'2020-01-01',NULL),"
                + "(7103,102,101,'A','sword','',0,900," + Sword + ",0,'2020-01-01',NULL)");

            quests.EndQuestKeys(quest.QuestId);
            Require(ArtifactLocation(connectionString, quest.KeyInstanceId) == "0/0"
                && Scalar(connectionString, "SELECT COUNT(*) FROM mail WHERE MailId=7101 AND ItemInstanceId IS NULL AND Cod=0") == 1,
                "mailed-key-leaves-its-letter-uncharged");

            // The sword's letter and a key some mission still has are not the sweep's business; a key of no mission is.
            Run(connectionString, "INSERT INTO item_instances (InstanceId,ContainerType,ContainerInstance,ContainerPlacement,ItemType,LowId,HighId,Quality,StackCount,Source) "
                + "VALUES (880103," + MailItemContainer + ",7105,0,1,28577,28577,1,1,1)");
            ArtifactCase live = SeedArtifactQuest(quests, connectionString, 10, 0, 0);
            Run(connectionString, "UPDATE item_instances SET ContainerType=" + MailItemContainer
                + ",ContainerInstance=7106,ContainerPlacement=0 WHERE InstanceId=" + live.KeyInstanceId);
            Run(connectionString, "INSERT INTO mail (MailId,RecipientId,SenderId,SenderName,Subject,Body,Credits,Cod,ItemInstanceId,Returned,SentAtUtc,ReadAtUtc) VALUES "
                + "(7105,102,101,'A','no mission','',30,0,880103,0,'2020-01-01',NULL),"
                + "(7106,102,101,'A','live key','',0,900," + live.KeyInstanceId + ",0,'2020-01-01',NULL)");
            Require(dao.ReleaseDeadMailItems(28577) == 2 && dao.ReleaseDeadMailItems(28577) == 0, "letters-with-dead-items-are-emptied-once");
            Require(ArtifactLocation(connectionString, 880103) == "0/0"
                && Scalar(connectionString, "SELECT COUNT(*) FROM mail WHERE MailId=7105 AND ItemInstanceId IS NULL AND Credits=30") == 1
                && Scalar(connectionString, "SELECT COUNT(*) FROM mail WHERE MailId=7106 AND Cod=900 AND ItemInstanceId=" + live.KeyInstanceId) == 1,
                "key-of-no-mission-goes-and-the-credits-stay-but-a-live-key-is-kept");

            dao.DeleteExpiredMail(new DateTime(2021, 1, 1), 100);
            Require(Scalar(connectionString, "SELECT COUNT(*) FROM mail WHERE MailId IN (7101,7102)") == 0, "letters-emptied-of-their-key-expire");
            Require(Scalar(connectionString, "SELECT COUNT(*) FROM mail WHERE MailId=7104 AND Credits=25") == 1
                && Scalar(connectionString, "SELECT COUNT(*) FROM mail WHERE MailId=7103 AND Cod=900 AND ItemInstanceId=" + Sword) == 1,
                "letters-with-credits-or-a-live-item-stay-whole");
        }
    }
}
