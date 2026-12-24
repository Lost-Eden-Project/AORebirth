namespace ChatEngine.Lists
{
    #region Usings ...

    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Linq;

    using AORebirth.Database;

    using Dapper;

    #endregion

    /// <summary>A tell that waited for its recipient to log in.</summary>
    public sealed class OfflineTell
    {
        public long TellId { get; set; }

        public uint SenderId { get; set; }

        public string SenderName { get; set; }

        public string Message { get; set; }

        public bool Gm { get; set; }

        public DateTime SentAtUtc { get; set; }
    }

    /// <summary>What happened to a tell sent to a character who is not on chat.</summary>
    public enum OfflineTellResult
    {
        /// <summary>The tell waits for the recipient's next login.</summary>
        Queued,

        /// <summary>The recipient already has <see cref="OfflineTells.InboxSize"/> tells waiting.</summary>
        InboxFull,

        /// <summary>The sender already has <see cref="OfflineTells.SenderLimit"/> tells waiting across every recipient.</summary>
        SenderLimit,

        /// <summary>No character has that id.</summary>
        NoSuchCharacter
    }

    /// <summary>Where offline tells wait. Every method is safe to call from any client's receive thread.</summary>
    public interface IOfflineTellStore
    {
        /// <summary>
        /// Stores the tell unless the recipient does not exist, already holds <paramref name="inboxSize"/> tells, or the
        /// sender already has <paramref name="senderLimit"/> tells waiting.
        /// </summary>
        OfflineTellResult Queue(
            uint recipientId, uint senderId, string senderName, string message, bool gm, DateTime sentAtUtc,
            int inboxSize, int senderLimit);

        /// <summary>
        /// Removes and returns every tell waiting for the recipient, oldest first. A tell is returned by one call only.
        /// </summary>
        IReadOnlyList<OfflineTell> Take(uint recipientId);
    }

    /// <summary>The limits on offline tells.</summary>
    public static class OfflineTells
    {
        /// <summary>Tells one offline character can have waiting; the next is refused as a full inbox.</summary>
        public const int InboxSize = 20;

        /// <summary>
        /// Tells one sender can have waiting across every offline recipient, so one player cannot fill every inbox.
        /// </summary>
        public const int SenderLimit = 100;
    }

    /// <summary>Offline tells in the <c>offline_tells</c> table (migration 20261221_offline_tells.sql).</summary>
    public sealed class MySqlOfflineTellStore : IOfflineTellStore
    {
        // One statement checks both limits and that the recipient exists, so a refusal never stores a row. Two senders
        // racing for a recipient's last slot can both pass the count; the inbox then holds one tell over its size, which
        // costs nothing but a row.
        private const string InsertSql =
            "INSERT INTO offline_tells (RecipientId, SenderId, SenderName, Message, Gm, SentAtUtc) "
            + "SELECT c.Id, @SenderId, @SenderName, @Message, @Gm, @SentAtUtc FROM characters c "
            + "WHERE c.Id = @RecipientId "
            + "AND (SELECT COUNT(*) FROM offline_tells r WHERE r.RecipientId = @RecipientId) < @InboxSize "
            + "AND (SELECT COUNT(*) FROM offline_tells s WHERE s.SenderId = @SenderId) < @SenderLimit";

        public OfflineTellResult Queue(
            uint recipientId, uint senderId, string senderName, string message, bool gm, DateTime sentAtUtc,
            int inboxSize, int senderLimit)
        {
            using (IDbConnection connection = Connector.GetConnection())
            {
                int recipient = unchecked((int)recipientId);
                int sender = unchecked((int)senderId);
                int inserted = connection.Execute(
                    InsertSql,
                    new
                    {
                        RecipientId = recipient,
                        SenderId = sender,
                        SenderName = senderName ?? string.Empty,
                        Message = message ?? string.Empty,
                        Gm = gm ? 1 : 0,
                        SentAtUtc = sentAtUtc,
                        InboxSize = inboxSize,
                        SenderLimit = senderLimit
                    });
                if (inserted == 1)
                {
                    return OfflineTellResult.Queued;
                }

                if (connection.ExecuteScalar<long>(
                        "SELECT COUNT(*) FROM characters WHERE Id = @Id", new { Id = recipient }) == 0)
                {
                    return OfflineTellResult.NoSuchCharacter;
                }

                return connection.ExecuteScalar<long>(
                           "SELECT COUNT(*) FROM offline_tells WHERE RecipientId = @Id", new { Id = recipient })
                       >= inboxSize
                    ? OfflineTellResult.InboxFull
                    : OfflineTellResult.SenderLimit;
            }
        }

        public IReadOnlyList<OfflineTell> Take(uint recipientId)
        {
            int recipient = unchecked((int)recipientId);
            using (IDbConnection connection = Connector.GetConnection())
            using (IDbTransaction transaction = connection.BeginTransaction())
            {
                // FOR UPDATE: a second take for the same recipient waits for this one and then finds the rows gone.
                List<OfflineTell> tells = connection.Query<Row>(
                        "SELECT TellId, SenderId, SenderName, Message, CAST(Gm AS SIGNED) AS Gm, SentAtUtc FROM offline_tells "
                        + "WHERE RecipientId = @Id ORDER BY TellId FOR UPDATE",
                        new { Id = recipient },
                        transaction)
                    .Select(row => new OfflineTell
                    {
                        TellId = row.TellId,
                        SenderId = unchecked((uint)row.SenderId),
                        SenderName = row.SenderName ?? string.Empty,
                        Message = row.Message ?? string.Empty,
                        Gm = row.Gm != 0,
                        SentAtUtc = DateTime.SpecifyKind(row.SentAtUtc, DateTimeKind.Utc)
                    })
                    .ToList();
                if (tells.Count > 0)
                {
                    connection.Execute(
                        "DELETE FROM offline_tells WHERE RecipientId = @Id AND TellId <= @Last",
                        new { Id = recipient, Last = tells[tells.Count - 1].TellId },
                        transaction);
                }

                transaction.Commit();
                return tells;
            }
        }

        private sealed class Row
        {
            public long TellId { get; set; }

            public int SenderId { get; set; }

            public string SenderName { get; set; }

            public string Message { get; set; }

            public long Gm { get; set; }

            public DateTime SentAtUtc { get; set; }
        }
    }
}
