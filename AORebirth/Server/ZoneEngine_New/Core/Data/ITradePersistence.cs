namespace ZoneEngine_New.Core.Data
{
    using System;
    using System.Collections.Generic;

    /// <summary>One durability boundary for every participant's items, nanos and final cash.</summary>
    public interface ITradePersistence
    {
        void Persist(TradePersistenceBatch batch);
    }

    /// <summary>
    /// A participant's final state. <paramref name="CurrencyStat"/> / <paramref name="CurrencyValue"/>: another currency
    /// (a VP shop's Victory Points) committed with the cash; 0 when none.
    /// </summary>
    public sealed record TradeCharacterWrite(int CharacterId, int Cash, IReadOnlyList<int> UploadedNanoIds,
        int CurrencyStat = 0, int CurrencyValue = 0)
    {
        /// <summary>Base stats changed before the trade and not stored yet; never the credits or the currency above.</summary>
        public IReadOnlyList<StatRecord> Stats { get; init; } = [];
    }

    public sealed record TradePersistenceBatch(
        IReadOnlyList<ItemInstanceRecord> Inserts,
        IReadOnlyList<ItemLocationUpdate> Updates,
        IReadOnlyList<TradeCharacterWrite> Characters);

    /// <summary>
    /// The server did not receive COMMIT's outcome. Never retry or write a memory snapshot over
    /// the database: disconnect and quarantine the aggregates until they can be loaded afresh.
    /// </summary>
    public sealed class DatabaseCommitOutcomeUnknownException : Exception
    {
        public DatabaseCommitOutcomeUnknownException(Exception inner)
            : base("Database commit outcome is unknown; reconciliation is required.", inner) { }
    }

    /// <summary>
    /// The write was rolled back because the database already holds a row that contradicts the server's memory
    /// (a duplicate bag slot). Nothing was written, but retrying the same batch fails the same way forever and every
    /// later save of the character with it, so the aggregate is quarantined and reloaded instead of requeued.
    /// </summary>
    public sealed class DatabaseStateConflictException : Exception
    {
        public DatabaseStateConflictException(Exception inner)
            : base("Database state conflicts with server memory; reconciliation is required.", inner) { }
    }
}
