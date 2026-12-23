namespace ZoneEngine_New.Core.Data
{
    using System;
    using System.Linq;

    using AORebirth.Interfaces.Persistence.Characters;

    using ZoneEngine_New.Core.Logging;

    using static SharedCharacterPersistence;

    /// <summary>Reads the mail table and the items letters hold through the shared character DAO.</summary>
    public sealed class MySqlMailRepository : IMailRepository
    {
        readonly IMailPersistenceDao _persistence;
        readonly IZoneLogger? _logger;

        public MySqlMailRepository(IZoneLogger? logger = null, IMailPersistenceDao? persistence = null)
        {
            _logger = logger;
            _persistence = persistence ?? (IMailPersistenceDao)Create();
        }

        public MailRecipient? FindRecipient(string name) => Run(() =>
        {
            MailRecipientData? found = _persistence.FindMailRecipient(name);
            return found == null ? null : new MailRecipient(found.CharacterId, found.Name ?? string.Empty, found.Letters);
        }, _logger);

        public MailboxSnapshot LoadMailbox(int characterId, int limit) => Run(() =>
        {
            PersistedMailboxData stored = _persistence.LoadMailbox(characterId, limit);
            return new MailboxSnapshot(stored.Letters.ToArray(), stored.Items.Select(Map).ToArray());
        }, _logger);

        public int CountUnread(int characterId) => Run(() => _persistence.CountUnreadMail(characterId), _logger);

        public int ReleaseDeadItems(int missionKeyLowId) => Run(() => _persistence.ReleaseDeadMailItems(missionKeyLowId), _logger);

        public int DeleteExpired(DateTime sentBeforeUtc, int limit) => Run(() => _persistence.DeleteExpiredMail(sentBeforeUtc, limit), _logger);
    }
}
