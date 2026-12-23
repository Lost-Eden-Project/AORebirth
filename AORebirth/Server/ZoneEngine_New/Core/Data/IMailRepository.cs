namespace ZoneEngine_New.Core.Data
{
    using System;
    using System.Collections.Generic;

    using AORebirth.Interfaces.Persistence.Characters;

    /// <summary>A character mail can be sent to: their id, stored name and how many letters their mailbox holds.</summary>
    public sealed record MailRecipient(int CharacterId, string Name, int Letters);

    /// <summary>A mailbox as stored: its newest letters and the item rows those letters hold.</summary>
    public sealed record MailboxSnapshot(IReadOnlyList<PersistedMailData> Letters, IReadOnlyList<ItemInstanceRecord> Items);

    /// <summary>
    /// The reads behind mail (<see cref="ZoneEngine_New.Core.Mail.MailService"/>) and the expiry sweep. Every change to a
    /// letter is stored with its character's inventory transaction instead (<see cref="InventoryMutationBatch.Mail"/>).
    /// Blocking: call from a worker thread.
    /// </summary>
    public interface IMailRepository
    {
        /// <summary>The character with exactly this name, or null.</summary>
        MailRecipient? FindRecipient(string name);

        MailboxSnapshot LoadMailbox(int characterId, int limit);

        int CountUnread(int characterId);

        /// <summary>Deletes up to <paramref name="limit"/> letters sent before then that hold nothing. Returns how many.</summary>
        int DeleteExpired(DateTime sentBeforeUtc, int limit);

        /// <summary>Empties letters whose item was retired or is a mission key that opens nothing any more. Returns how many.</summary>
        int ReleaseDeadItems(int missionKeyLowId);
    }
}
