namespace ZoneEngine_New.Core.Characters
{
    using System;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Nanos;

    using Quaternion = AORebirth.Core.Vector.Quaternion;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    public sealed class PlayerHydrator
    {
        private readonly IItemBuilder _items;
        private readonly IGameData _gameData;

        public PlayerHydrator(IItemBuilder items, IGameData gameData)
        {
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(gameData);
            _items = items;
            _gameData = gameData;
        }

        /// <summary>
        /// Builds the shared definitions of the character's items and running nanos into the item builder's cache, off the
        /// tick that is about to apply <paramref name="hydration"/>: about 5 ms for 250 items nobody else has. Changes
        /// nothing else, and a definition that cannot be built is left for <see cref="Apply"/> to deal with.
        /// </summary>
        public void PrepareDefinitions(CharacterHydrationResult hydration)
        {
            ArgumentNullException.ThrowIfNull(hydration);
            foreach (ItemInstanceRecord row in hydration.Items)
                Prepare(row.LowId, row.HighId, row.Quality);
            foreach (ActiveNanoRecord nano in hydration.ActiveNanos)
                Prepare(nano.NanoId, nano.NanoId, 1);

            void Prepare(int lowId, int highId, int quality)
            {
                try
                {
                    _items.CreateTemplate(lowId, highId, quality);
                }
                catch (Exception)
                {
                    // Apply builds it again, and reports or skips it as it always did.
                }
            }
        }

        public void Apply(Player player, CharacterHydrationResult hydration)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(hydration);

            CharacterHydrationValidator.RequireValid(hydration);

            CharacterRecord character = hydration.Character;
            player.Name = character.Name;
            player.FirstName = character.FirstName ?? string.Empty;
            player.LastName = character.LastName ?? string.Empty;
            player.Position = new Vector3(character.X, character.Y, character.Z);
            player.Rotation = new Quaternion(
                character.HeadingX,
                character.HeadingY,
                character.HeadingZ,
                character.HeadingW);

            foreach (StatRecord stat in hydration.Stats)
            {
                // Runtime-only stats are rebuilt by rebase; a stale stored Pets would block every summon.
                if (StatCollection.IsRuntimeOnly((CharacterStat)stat.StatId))
                    continue;

                player.Stats.Set((CharacterStat)stat.StatId, stat.StatValue, StatDetail.Base);
            }

            // The account owns AccountFlags: refreshed from login.AccountFlags on every zone-in. Left unset, requirement
            // checks read the Unset sentinel, whose bits fail "NOT (AccountFlags & n)" gates such as zone doors.
            player.Stats.Set(CharacterStat.AccountFlags, character.AccountFlags, StatDetail.Base);

            // The account also owns its GM roles (account_gm_roles) and the GmLevel they give: refreshed on every zone-in,
            // so a promotion or demotion applies at the next login instead of only to characters created afterwards.
            player.Access = character.Access;
            player.StaffUnlockedLogin = character.StaffUnlockedLogin;
            player.Stats.Set(CharacterStat.GmLevel, character.GmLevel, StatDetail.Base);

            ApplyXpThresholds(player);

            player.Inventory.Apply(hydration, character.Id, _items);

            player.UploadedNanoIds.Clear();
            foreach (int nanoId in hydration.UploadedNanoIds)
                player.TryAddUploadedNano(nanoId);

            RestoreActiveNanos(player, hydration);

            player.LoadTrainedPerks(hydration.TrainedPerkIds);
            player.LoadResearch(hydration.Research);

            DateTime nowUtc = DateTime.UtcNow;
            foreach (SkillLockRecord record in hydration.SkillLocks)
                player.SkillLocks.Restore(record.StatId, new DateTime(record.ExpiresAtUtcTicks, DateTimeKind.Utc), nowUtc);
            foreach (SkillLockRecord record in hydration.PerkLocks)
                player.PerkLocks.Restore(record.StatId, new DateTime(record.ExpiresAtUtcTicks, DateTimeKind.Utc), nowUtc);
            foreach (SkillLockRecord record in hydration.NanoLineLocks)
                player.NanoLineLocks.Restore(record.StatId, new DateTime(record.ExpiresAtUtcTicks, DateTimeKind.Utc), nowUtc);
            player.RaidLocks.Restore(hydration.RaidLocks, nowUtc);
            player.PetNames.Restore(hydration.PetNames);
            player.BagNames.Restore(hydration.BagNames);
            // After the stored stats: the Clan and ClanLevel stats come from org_members, not from the stats table.
            ZoneEngine_New.Core.Organizations.OrganizationService.ApplyHydratedMembership(player, hydration.Organization, _gameData.Organizations);
        }

        /// <summary>
        /// Puts stored NCU back. A buff saved at logout resumes with the time it had left; one saved with a deadline
        /// (the character never logged out cleanly) keeps it, and is not restored once that has passed. The next flush
        /// drops the rows of buffs that were not restored.
        /// </summary>
        void RestoreActiveNanos(Player player, CharacterHydrationResult hydration)
        {
            DateTime nowUtc = DateTime.UtcNow;
            foreach (ActiveNanoRecord record in hydration.ActiveNanos)
            {
                if (record.NanoId <= 0 || record.ExpiresAtUtcTicks <= 0)
                    continue;

                DateTime expiresAtUtc = record.ResolveExpiry(nowUtc);
                if (expiresAtUtc <= nowUtc)
                    continue;

                NanoSpell spell = NanoSpell.From(
                    _items.CreateTemplate(record.NanoId, record.NanoId, quality: 1));
                player.TryRestoreBuff(spell, player.Identity, record.NanoInstance, expiresAtUtc);
            }

            // The absorb pools came back with the stats; hand them to the buffs that grant them, and drop the rest.
            player.ReconcileAbsorbs();
        }

        void ApplyXpThresholds(Player player)
        {
            int level = player.Stats.GetOrOne(CharacterStat.Level);
            if (_gameData.TryGetXpLevel(level, out XpLevelEntry entry))
            {
                // XP totals below 200, SK totals from 200 (Character.LevelBounds): live sends 0 / 80,000 at 200.
                (int last, int next) = Character.LevelBounds(_gameData, entry);
                player.Stats.Set(CharacterStat.NextXP, next, StatDetail.Base);
                player.Stats.Set(CharacterStat.LastXP, last, StatDetail.Base);
                if (level >= Character.ShadowLevelStart)
                    CarryShadowLevelProgress(player, last, next);
            }
            else
            {
                player.Stats.Set(CharacterStat.NextXP, GetNextXp(level), StatDetail.Base);
                player.Stats.Set(CharacterStat.LastXP, level > 1 ? GetNextXp(level - 1) : 0, StatDetail.Base);
            }

            // The SK bar is drawn from these totals only while PlayerOptions carries the option; without it the client
            // draws SK / NextXP, and every shadowlevel after 200 starts with the bar part full. Set for every character,
            // as live sends PlayerOptions in FullCharacter, so it is in place before a character reaches 200.
            int options = player.Stats.Get(CharacterStat.PlayerOptions, StatDetail.Base);
            options = StatCollection.IsUnset(options) ? 0 : options;
            if ((options & Character.CumulativeShadowKnowledgeOption) == 0)
                player.Stats.Set(CharacterStat.PlayerOptions, options | Character.CumulativeShadowKnowledgeOption, StatDetail.Base);

            // AlienXP is progress inside the alien level; AlienNextXP is the AlienXp.json step out of it.
            // A character that never earned alien XP has neither stored, and Unset would reach the client.
            if (StatCollection.IsUnset(player.Stats.Get(CharacterStat.AlienLevel)))
                player.Stats.Set(CharacterStat.AlienLevel, 0, StatDetail.Base);
            if (StatCollection.IsUnset(player.Stats.Get(CharacterStat.AlienXP)))
                player.Stats.Set(CharacterStat.AlienXP, 0, StatDetail.Base);

            int alienLevel = player.Stats.GetOrZero(CharacterStat.AlienLevel);
            int alienNext = _gameData.TryGetAlienXpLevel(alienLevel + 1, out AlienXpLevelEntry step) && step.NextLevelXp > 0
                ? step.NextLevelXp
                : 0;
            player.Stats.Set(CharacterStat.AlienNextXP, alienNext, StatDetail.Base);
        }

        /// <summary>
        /// A shadowlevel character with no SK, or less than its level starts at, leveled before shadowlevels paid SK: XP
        /// carried its progress then, on the same Xp.json scale SK uses (its XP less 200's floor). That progress becomes its
        /// SK, held inside the current level (never below its start, never at the next level), so no level is lost or
        /// given. A character reaching 200 now has its SK set to 0 then, so what its XP carried past 200 is not paid twice.
        /// </summary>
        void CarryShadowLevelProgress(Player player, int last, int next)
        {
            int sk = player.Stats.Get(CharacterStat.SK, StatDetail.Base);

            // 220 is the cap: SK earned there before the cap held gives no progress, so it rests at 220's start.
            if (player.Stats.GetOrOne(CharacterStat.Level) >= Character.MaxXpLevel)
            {
                player.Stats.Set(CharacterStat.SK, last, StatDetail.Base);
                return;
            }

            if (!StatCollection.IsUnset(sk) && sk >= last)
                return;

            long carried = _gameData.TryGetXpLevel(Character.ShadowLevelStart, out XpLevelEntry start)
                ? (long)player.Stats.GetOrZero(CharacterStat.XP, StatDetail.Base) - start.FloorXp
                : 0;
            long ceiling = next > last ? next - 1 : Math.Max(last, carried);
            player.Stats.Set(CharacterStat.SK, (int)Math.Clamp(carried, last, ceiling), StatDetail.Base);
        }

        int GetNextXp(int level)
        {
            if (!_gameData.TryGetXpLevel(level, out XpLevelEntry entry) || entry.NextLevelXp <= 0)
                return 0;

            return entry.FloorXp + entry.NextLevelXp;
        }
    }
}
