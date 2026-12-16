namespace ZoneEngine_New.Core.Configuration
{
    /// <summary>
    /// The mail section of Gameplay.json. Every letter goes express: one postage, whatever the client's express box says.
    /// A letter holding credits or an item never expires; a letter with nothing left to take is deleted
    /// <see cref="RetentionDays"/> after it was sent.
    /// </summary>
    public sealed class GameplayMail
    {
        /// <summary>Most letters a mailbox may be configured to hold.</summary>
        public const int MaxLettersLimit = 200;

        /// <summary>Longest subject that may be configured (the mail.Subject column holds 128).</summary>
        public const int MaxSubjectLengthLimit = 128;

        /// <summary>Longest body that may be configured (one 16-bit wire length, well inside the mail.Body column).</summary>
        public const int MaxBodyLengthLimit = 4000;

        /// <summary>Longest time an empty letter may be kept, in days.</summary>
        public const int MaxRetentionDaysLimit = 365;

        /// <summary>Credits every letter costs to send, taken with any credits it carries.</summary>
        public int Postage { get; init; } = 200_000;

        /// <summary>
        /// Letters a mailbox holds before players can no longer send to it. Returned letters and cash-on-delivery payments
        /// are delivered whatever the count, as they carry what a player already owns.
        /// </summary>
        public int MaxLetters { get; init; } = 50;

        public int MaxSubjectLength { get; init; } = 64;

        public int MaxBodyLength { get; init; } = 1000;

        /// <summary>Days an emptied or text-only letter is kept after it was sent.</summary>
        public int RetentionDays { get; init; } = 14;

        /// <summary>Seconds a character waits between two letters they send: a sent letter locks Computer Literacy this long.</summary>
        public int SendCooldownSeconds { get; init; } = 30;

        internal bool IsValid => Postage >= 0
            && MaxLetters is >= 1 and <= MaxLettersLimit
            && MaxSubjectLength is >= 1 and <= MaxSubjectLengthLimit
            && MaxBodyLength is >= 1 and <= MaxBodyLengthLimit
            && RetentionDays is >= 1 and <= MaxRetentionDaysLimit
            && SendCooldownSeconds is >= 0 and <= 3600;
    }
}
