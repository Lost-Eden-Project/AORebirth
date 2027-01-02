namespace ZoneEngine_New.Core.Characters
{
    using System;
    using System.Globalization;
    using System.Collections.Generic;
    using System.Linq;
    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Logging;

    public sealed class CharacterHydrationService : ICharacterHydrationService
    {
        private readonly ICharacterRepository _characters;
        private readonly IStatRepository _stats;
        private readonly IInventoryRepository _inventory;
        private readonly IUploadedNanoRepository _uploadedNanos;
        private readonly IActiveNanoRepository _activeNanos;
        private readonly ISkillLockRepository _skillLocks;
        private readonly ITrainedPerkRepository? _trainedPerks;
        private readonly IPerkLockRepository? _perkLocks;
        private readonly IResearchRepository? _research;
        private readonly INanoLineLockRepository? _nanoLineLocks;
        private readonly IPetNameRepository? _petNames;
        private readonly IRaidLockRepository? _raidLocks;
        private readonly IBagNameRepository? _bagNames;
        private readonly ZoneEngine_New.Core.Organizations.IOrganizationStore? _organizations;
        private readonly AORebirth.Core.Security.StaffRoleSource _roles;
        private readonly IZoneLogger _logger;

        public CharacterHydrationService(
            ICharacterRepository characters,
            IStatRepository stats,
            IInventoryRepository inventory,
            IUploadedNanoRepository uploadedNanos,
            IActiveNanoRepository activeNanos,
            ISkillLockRepository skillLocks,
            IZoneLogger logger,
            ITrainedPerkRepository? trainedPerks = null,
            IPerkLockRepository? perkLocks = null,
            IResearchRepository? research = null,
            INanoLineLockRepository? nanoLineLocks = null,
            IPetNameRepository? petNames = null,
            ZoneEngine_New.Core.Organizations.IOrganizationStore? organizations = null,
            IBagNameRepository? bagNames = null,
            AORebirth.Core.Security.StaffRoleSource? roles = null,
            IRaidLockRepository? raidLocks = null)
        {
            _raidLocks = raidLocks;
            _bagNames = bagNames;
            _roles = roles ?? AORebirth.Core.Security.StaffRoleCatalog.Empty;
            ArgumentNullException.ThrowIfNull(skillLocks);
            ArgumentNullException.ThrowIfNull(characters);
            ArgumentNullException.ThrowIfNull(stats);
            ArgumentNullException.ThrowIfNull(inventory);
            ArgumentNullException.ThrowIfNull(uploadedNanos);
            ArgumentNullException.ThrowIfNull(activeNanos);
            ArgumentNullException.ThrowIfNull(logger);

            _characters = characters;
            _stats = stats;
            _inventory = inventory;
            _uploadedNanos = uploadedNanos;
            _activeNanos = activeNanos;
            _skillLocks = skillLocks;
            _trainedPerks = trainedPerks;
            _perkLocks = perkLocks;
            _research = research;
            _nanoLineLocks = nanoLineLocks;
            _petNames = petNames;
            _organizations = organizations;
            _logger = logger;
        }

        public CharacterHydrationResult? LoadForLogin(int characterId)
        {
            if (characterId <= 0)
                return null;

            CharacterRecord? character = _characters.GetById(characterId);
            if (character == null || character.Playfield <= 0)
                return null;

            // GM roles are resolved here, at every zone-in, so a role granted or revoked meanwhile (or a role changed in
            // GmRoles.json) applies at the next login even when no refresh reached this zone.
            // Locked while a PIN is needed; AccountPinService.Restore unlocks them for a login that already entered it.
            character = character with { Access = _roles.Catalog.Resolve(character.Roles, AORebirth.Core.Security.StaffPin.Required) };

            var stats = RestoreLegacyDefaults(_stats.GetForCharacter(characterId));

            var result = new CharacterHydrationResult
            {
                Character = character,
                Stats = stats,
                // org_members is the authority; the stored Clan/ClanLevel stats are overwritten from it.
                Organization = _organizations?.LoadMembership(characterId),
                Items = _inventory.GetCarriedItems(characterId),
                UploadedNanoIds = _uploadedNanos.GetForCharacter(characterId),
                ActiveNanos = _activeNanos.GetForCharacter(characterId),
                SkillLocks = _skillLocks.GetForCharacter(characterId),
                TrainedPerkIds = _trainedPerks?.GetForCharacter(characterId) ?? [],
                PerkLocks = _perkLocks?.GetForCharacter(characterId) ?? [],
                Research = _research?.GetForCharacter(characterId) ?? [],
                NanoLineLocks = _nanoLineLocks?.GetForCharacter(characterId) ?? [],
                RaidLocks = _raidLocks?.GetForCharacter(characterId) ?? [],
                PetNames = _petNames?.GetForCharacter(characterId) ?? [],
                BagNames = _bagNames?.GetForCharacter(characterId) ?? []
            };

            CharacterHydrationValidationResult validation = CharacterHydrationValidator.Validate(result);
            if (!validation.IsValid)
            {
                _logger.Warn(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Character hydration incomplete for {0}: stats={1} errors={2}",
                        characterId,
                        result.Stats.Count,
                        string.Join(",", validation.Errors)));
                return null;
            }

            _logger.Info(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Character hydrated id={0} stats={1} items={2} nanos={3} perks={4} research={5} buffs={6}",
                    characterId,
                    result.Stats.Count,
                    result.Items.Count,
                    result.UploadedNanoIds.Count,
                    result.TrainedPerkIds.Count,
                    result.Research.Count,
                    result.ActiveNanos.Count));

            return result;
        }

        internal static IReadOnlyList<StatRecord> RestoreLegacyDefaults(IReadOnlyList<StatRecord> persisted)
        {
            // Legacy Stats.Write omits default-valued rows. Restore only the four
            // evidenced sparse fields; explicit values, duplicates and sentinels
            // still reach the validator unchanged. No database writes occur here.
            var result = new List<StatRecord>(persisted);
            // Exact Stats/StatNamesDefaults values; no general fallback for
            // missing identity, appearance, primary abilities or current vitals.
            foreach ((CharacterStat stat, int value) in new[]
            {
                (CharacterStat.Race, 1), (CharacterStat.VisualFlags, 31),
                (CharacterStat.Side, 0), (CharacterStat.RunSpeed, 5)
            })
                if (!persisted.Any(row => row.StatId == (int)stat))
                    result.Add(new StatRecord { StatId = (int)stat, StatValue = value });
            ApplyHeadSkinRace(result);
            return result;
        }

        /// <summary>
        /// Creation never stored Race, so every character carried the default light skin whatever head it chose.
        /// An African or Asian head lifts a default Race to the head's race, as the client's own head table does;
        /// any other stored race, and an unset sentinel, are left for the validator.
        /// </summary>
        static void ApplyHeadSkinRace(List<StatRecord> stats)
        {
            StatRecord? head = stats.FirstOrDefault(row => row.StatId == (int)CharacterStat.HeadMesh);
            if (head == null || !HeadSkinRace.TryGet(head.StatValue, out int race))
                return;

            for (int i = 0; i < stats.Count; i++)
            {
                if (stats[i].StatId == (int)CharacterStat.Race && stats[i].StatValue == HeadSkinRace.Default)
                    stats[i] = new StatRecord { StatId = (int)CharacterStat.Race, StatValue = race };
            }
        }
    }
}
