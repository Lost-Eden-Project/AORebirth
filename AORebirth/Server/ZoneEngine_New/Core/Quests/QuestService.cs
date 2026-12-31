namespace ZoneEngine_New.Core.Quests
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Text.Json;

    using AORebirth.Database.Domain.Quests;
    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Helpers;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;

    /// <summary>
    /// Assigns quests to players and runs them. Template quests come from Quests.json and expire only when they set ExpiresAfterHours;
    /// generated quests live once in <c>generatedquests</c> (definition, expiry, ACG data) and can be shared.
    /// Each player's state is a <c>characterquests</c> row, written straight away on every change. A player's log is only touched on that player's playfield.
    /// Existing NPC objectives retain their triggers; generated Find Item advances only from its exact bound pickup.
    /// </summary>
    public sealed partial class QuestService
    {
        readonly QuestCatalog _catalog;
        readonly ICharacterQuestStore _store;
        readonly IItemBuilder _items;
        readonly InventoryFlushService _flush;
        readonly IZoneLogger _logger;
        readonly Func<DateTime> _now;
        readonly AORebirth.Interfaces.Persistence.Missions.IMissionDao? _completionDao;
        readonly ZoneEngine_New.Core.Characters.CharacterSnapshotService? _snapshot;
        readonly QuestRewardTable? _rewards;

        public QuestService(
            QuestCatalog catalog,
            ICharacterQuestStore store,
            IItemBuilder items,
            InventoryFlushService flush,
            IZoneLogger logger,
            AORebirth.Interfaces.Persistence.Missions.IMissionDao? completionDao = null,
            ZoneEngine_New.Core.Characters.CharacterSnapshotService? snapshot = null,
            QuestRewardTable? rewards = null)
            : this(catalog, store, items, flush, logger, () => DateTime.UtcNow, completionDao, snapshot, rewards)
        {
        }

        public QuestService(
            QuestCatalog catalog,
            ICharacterQuestStore store,
            IItemBuilder items,
            InventoryFlushService flush,
            IZoneLogger logger,
            Func<DateTime> now,
            AORebirth.Interfaces.Persistence.Missions.IMissionDao? completionDao = null,
            ZoneEngine_New.Core.Characters.CharacterSnapshotService? snapshot = null,
            QuestRewardTable? rewards = null)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _items = items ?? throw new ArgumentNullException(nameof(items));
            _flush = flush ?? throw new ArgumentNullException(nameof(flush));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _now = now ?? throw new ArgumentNullException(nameof(now));
            _completionDao = completionDao;
            _snapshot = snapshot;
            _rewards = rewards;
        }

        public QuestCatalog Catalog => _catalog;

        /// <summary>QuestRewards.json, when this zone loads it.</summary>
        public QuestRewardTable? Rewards => _rewards;

        /// <summary>
        /// A player's quest left the active state (abandoned, completed, failed or expired), after it was saved and removed
        /// from the journal. Raised on that player's playfield.
        /// </summary>
        public event Action<Player, PlayerQuest>? QuestEnded;

        /// <summary>
        /// Gives a Quests.json quest that has a <see cref="QuestTemplate.Dungeon"/> as a generated copy with its own
        /// dungeon and key (the quest dungeon service), at the mission quality the giver asked for (null: the quest's
        /// own). Returns null on success, else the reason. Unset: refused.
        /// </summary>
        internal Func<Player, QuestTemplate, int?, string?>? DungeonAssigner { get; set; }

        /// <summary>
        /// A generated copy of a Quests.json dungeon quest ended: its state is also stored under the Quests.json hash,
        /// so dialog conditions keep seeing the quest as done after the copy is purged. A newer or active entry stays.
        /// </summary>
        void RecordTemplateOutcome(Player player, PlayerQuest quest)
        {
            if (quest.Source != QuestSource.Generated || quest.IsActive
                || quest.Template.TemplateHash is not { Length: > 0 } hash || !_catalog.TryGet(hash, out QuestTemplate template))
                return;

            QuestLog log = GetLogWithoutExpiry(player);
            if (log.Quests.TryGetValue(hash, out PlayerQuest? existing)
                && (existing.IsActive || existing.AssignedAtUtc > quest.AssignedAtUtc
                    || (existing.AssignedAtUtc == quest.AssignedAtUtc && existing.State == quest.State)))
                return;

            var outcome = new PlayerQuest
            {
                QuestId = hash,
                Source = QuestSource.Template,
                Template = template,
                State = quest.State,
                Progress = quest.Progress,
                RequiredCount = quest.RequiredCount,
                AssignedAtUtc = quest.AssignedAtUtc
            };
            log.Quests[hash] = outcome;
            Save(player, outcome);
        }

        /// <summary>The quest left the active state: records a dungeon copy's outcome, then raises <see cref="QuestEnded"/>.</summary>
        void Ended(Player player, PlayerQuest quest)
        {
            try
            {
                RecordTemplateOutcome(player, quest);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Recording quest " + quest.QuestId + " under its Quests.json hash failed");
            }

            QuestEnded?.Invoke(player, quest);
        }

        QuestLog GetLogWithoutExpiry(Player player) => player.QuestLog ??= Load(player);

        /// <summary>The player's quests, loaded on first use. Expired quests are closed here.</summary>
        public QuestLog GetLog(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (player.QuestLog == null)
                player.QuestLog = Load(player);

            ExpireDue(player, player.QuestLog);
            return player.QuestLog;
        }

        /// <summary>
        /// Ends an active quest that is no longer an option (Steal the credits... once the card went back to Leonora
        /// Marty): saved as failed and taken out of the journal, with no reward. False when it is not active.
        /// </summary>
        public bool TryFail(Player player, PlayerQuest quest)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(quest);
            if (!quest.IsActive || quest.IsRewardPending)
                return false;

            quest.State = QuestState.Failed;
            Save(player, quest);
            QuestJournal.Delete(player, quest);
            _logger.Info(string.Format(CultureInfo.InvariantCulture, "Quest failed char={0} quest={1} ({2})",
                player.Identity.Instance, quest.QuestId, quest.Template.Name));
            Ended(player, quest);
            return true;
        }

        /// <summary>
        /// A teammate ended this team mission for the player: their copy, already closed in the database as
        /// <paramref name="state"/> (the quest store's CloseCharacterQuest), leaves the journal with no reward.
        /// <see cref="QuestState.Failed"/> with no <paramref name="text"/>: the team finished it while the player was not
        /// in its dungeon; the dungeon's end is left to the holders who finish it, so this never evicts them.
        /// <see cref="QuestState.Abandoned"/> with the line to show: the mission's roller or the team's leader deleted it
        /// for the whole team (the dungeon service ends the dungeon itself). Never raises <see cref="QuestEnded"/>: the
        /// row is closed already, and the dungeon's end is the caller's.
        /// </summary>
        internal void DropTeamCopy(Player player, string questId, QuestState state = QuestState.Failed, string? text = null)
        {
            ArgumentNullException.ThrowIfNull(player);
            lock (player.PersistenceGate)
            {
                if (player.QuestLog is not { } log || !log.Quests.TryGetValue(questId, out PlayerQuest? quest)
                    || !quest.IsActive || quest.IsRewardPending || !quest.Template.IsTeamScope)
                    return;

                quest.State = state;
                quest.SharedEarnPending = false;
                QuestJournal.Delete(player, quest);
                try
                {
                    RecordTemplateOutcome(player, quest);
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Recording quest " + quest.QuestId + " under its Quests.json hash failed");
                }
                if (text == null)
                    ClientFeedback.SendFormatted(player, ClientFeedback.PlainText, "Your team completed the mission without you.");
                else
                    ClientFeedback.SendFormatted(player, ClientFeedback.PlainText, text);
                _logger.Info(string.Format(CultureInfo.InvariantCulture, "Team mission copy dropped char={0} quest={1} state={2}",
                    player.Identity.Instance, quest.QuestId, state));
            }
        }

        /// <summary>
        /// The player deleted a journal entry. The client sends the delete request (QuestIIR_t, Gamecode.dll
        /// N3Msg_RemoveQuest) but leaves the entry until the server removes it. False when the id is not one of
        /// this player's active quests, so other quest systems can take it.
        /// </summary>
        public bool TryAbandon(Player player, int journalInstance)
        {
            ArgumentNullException.ThrowIfNull(player);
            foreach (PlayerQuest quest in GetLog(player).Quests.Values)
            {
                if (!quest.IsActive || QuestJournal.JournalInstance(quest.QuestId) != journalInstance)
                    continue;

                // NoDelete quests are blocked in the client already (flag 0x400); refuse a crafted request too.
                if (quest.Template.IsNoDelete || quest.IsRewardPending)
                {
                    if (quest.IsRewardPending)
                        ClientFeedback.SendFormatted(player, ClientFeedback.PlainText, "Your earned mission reward is pending. Make inventory space; delivery will retry automatically.");
                    return true;
                }

                quest.State = QuestState.Abandoned;
                Save(player, quest);
                QuestJournal.Delete(player, quest);
                _logger.Info(string.Format(CultureInfo.InvariantCulture, "Quest abandoned char={0} quest={1} ({2})",
                    player.Identity.Instance, quest.QuestId, quest.Template.Name));
                Ended(player, quest);
                return true;
            }

            return false;
        }

        /// <summary>
        /// GM <c>.quests drop</c>: closes one quest in the player's log as abandoned, whatever its state and NoDelete, so it
        /// no longer counts as held or done and a <c>{givequest}</c> starts it over. An active one leaves the journal. A
        /// quest with a reward still pending delivery is refused, so the reward is not lost.
        /// </summary>
        public bool TryDrop(Player player, string questId, out string result)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!GetLog(player).Quests.TryGetValue(questId ?? string.Empty, out PlayerQuest? quest))
            {
                result = string.Format(CultureInfo.InvariantCulture, "{0} has no quest {1}.", player.Name, questId);
                return false;
            }

            if (quest.IsRewardPending)
            {
                result = string.Format(CultureInfo.InvariantCulture, "{0} ({1}) has a reward pending delivery; not dropped.", quest.QuestId, quest.Template.Name);
                return false;
            }

            if (quest.State == QuestState.Abandoned)
            {
                result = string.Format(CultureInfo.InvariantCulture, "{0} ({1}) is already dropped.", quest.QuestId, quest.Template.Name);
                return false;
            }

            bool wasActive = quest.IsActive;
            QuestState before = quest.State;
            quest.State = QuestState.Abandoned;
            Save(player, quest);
            if (wasActive)
            {
                QuestJournal.Delete(player, quest);
                Ended(player, quest);
            }

            _logger.Info(string.Format(CultureInfo.InvariantCulture, "Quest dropped by GM char={0} quest={1} ({2}) was={3}",
                player.Identity.Instance, quest.QuestId, quest.Template.Name, before));
            result = string.Format(CultureInfo.InvariantCulture, "Dropped {0} ({1}) from {2} (was {3}).", quest.QuestId, quest.Template.Name, player.Name, before);
            return true;
        }

        /// <summary>World entry: loads the player's quests and puts every active one in the client journal.</summary>
        public void Restore(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            RetryPendingRewards(player, force: true);
            // Ending a dungeon copy records it under its Quests.json hash, which adds to the log.
            foreach (PlayerQuest quest in new List<PlayerQuest>(GetLog(player).Quests.Values))
            {
                if (quest.IsActive)
                    QuestJournal.Send(player, quest, announce: false);
                else if (quest.Source == QuestSource.Generated)
                    // A crash/uncertain commit may have paid the quest before its keys were retired.
                    Ended(player, quest);
            }
        }

        /// <summary>
        /// Gives a Quests.json quest. A completed or closed one is started over; an active one is refused. One with
        /// <see cref="QuestTemplate.ExpiresAfterHours"/> starts its timer now.
        /// </summary>
        public bool TryAssignTemplate(Player player, string hash, out string result, int? quality = null)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!_catalog.TryGet(hash, out QuestTemplate template))
            {
                result = "Unknown quest: " + hash;
                return false;
            }

            QuestLog log = GetLog(player);
            if (log.TryFind(template.Hash, out PlayerQuest? held) && held.IsActive)
            {
                result = string.Format(CultureInfo.InvariantCulture, "{0} already has quest {1} ({2}).", player.Name, template.Hash, template.Name);
                return false;
            }

            if (template.Dungeon != null)
            {
                string? refused = template.Dungeon.Problem(template.Action);
                if (refused == null && System.Threading.Monitor.IsEntered(player.PersistenceGate))
                {
                    if (TryDeferDungeon(player, template, quality))
                    {
                        result = string.Format(CultureInfo.InvariantCulture, "Dungeon quest {0} ({1}) queued for {2}.", template.Hash, template.Name, player.Name);
                        return true;
                    }

                    refused = "Mission acceptance is unavailable right now.";
                }

                refused ??= DungeonAssigner == null ? "Mission dungeons are unavailable." : DungeonAssigner(player, template, quality);
                if (refused != null)
                {
                    _logger.Warn(string.Format(CultureInfo.InvariantCulture, "Dungeon quest {0} not given char={1}: {2}",
                        template.Hash, player.Identity.Instance, refused));
                    result = string.Format(CultureInfo.InvariantCulture, "Quest {0} ({1}) not given: {2}", template.Hash, template.Name, refused);
                    return false;
                }

                result = string.Format(CultureInfo.InvariantCulture, "Gave dungeon quest {0} ({1}) to {2}.", template.Hash, template.Name, player.Name);
                return true;
            }

            Assign(player, log, template.Hash, QuestSource.Template, template, expiresAtUtc: null, acgJson: null);
            result = string.Format(CultureInfo.InvariantCulture, "Gave quest {0} ({1}) to {2}.", template.Hash, template.Name, player.Name);
            return true;
        }

        /// <summary>
        /// An item's OnUse SpawnQuest (<paramref name="spawnQuestHash"/>, its first argument): gives the Quests.json quest
        /// whose <see cref="QuestTemplate.SpawnQuest"/> it is, as live gave Dark Ruins Solo's steps from the Sacrificed
        /// Corpses, the Bookshelf and the Spirit Energy Bottle. Unlike <see cref="TryAssignTemplate"/> it never starts a
        /// quest over: one the player holds active or has completed is left alone, so using the item again cannot hand
        /// out the step (and its reward) a second time. A <see cref="QuestTemplate.Repeatable"/> step is given again once it is
        /// completed, never while it is active. False when nothing was given.
        /// </summary>
        public bool TryGiveSpawnQuest(Player player, string spawnQuestHash)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!_catalog.TryGetBySpawnQuest(spawnQuestHash, out QuestTemplate template))
            {
                _logger.Warn(string.Format(CultureInfo.InvariantCulture, "SpawnQuest {0} names no Quests.json quest; char={1}",
                    spawnQuestHash, player.Identity.Instance));
                return false;
            }

            if (GetLog(player).TryFind(template.Hash, out PlayerQuest? held)
                && (held.State == QuestState.Active || (held.State == QuestState.Completed && !template.Repeatable)))
                return false;

            bool given = TryAssignTemplate(player, template.Hash, out string result);
            _logger.Info(string.Format(CultureInfo.InvariantCulture, "SpawnQuest {0} char={1}: {2}",
                spawnQuestHash, player.Identity.Instance, result));
            return given;
        }

        /// <summary>
        /// An item's OnUse SolveQuest (<paramref name="solveQuestHash"/>, its first argument): the user's active quest it
        /// names completes as its objective would complete it, with reward and next step. A quest is named by its
        /// <see cref="QuestTemplate.SolveQuest"/>, else by its own hash. A mission with a bound objective is never solved
        /// this way. The syringe lists its steps last to first, so a next step given by one row is not solved by a later one.
        /// True when a quest was completed.
        /// </summary>
        public bool SolveQuest(Player player, string solveQuestHash)
        {
            ArgumentNullException.ThrowIfNull(player);
            foreach (PlayerQuest quest in GetLog(player).Quests.Values)
            {
                if (!quest.IsActive || RequiresBoundObjective(quest) || !IsSolvedBy(quest, solveQuestHash))
                    continue;

                Complete(player, quest);
                _logger.Info(string.Format(CultureInfo.InvariantCulture, "SolveQuest {0} char={1} quest={2} state={3}",
                    solveQuestHash, player.Identity.Instance, quest.QuestId, quest.State));
                return true;
            }

            return false;
        }

        /// <summary>The loaded content decides, so a held quest accepted before its SolveQuest was written is solved too.</summary>
        bool IsSolvedBy(PlayerQuest quest, string solveQuestHash)
        {
            string hash = string.IsNullOrEmpty(quest.Template.TemplateHash) ? quest.Template.Hash : quest.Template.TemplateHash;
            QuestTemplate template = _catalog.TryGet(hash, out QuestTemplate loaded) ? loaded : quest.Template;
            return string.Equals(string.IsNullOrWhiteSpace(template.SolveQuest) ? hash : template.SolveQuest,
                solveQuestHash, StringComparison.Ordinal);
        }

        /// <summary>
        /// True when <paramref name="item"/>'s own OnUse SolveQuest completes <paramref name="quest"/>: that use, with its
        /// ToUse checks, is then the only one that does. Dragging the item onto the NPC would skip them.
        /// </summary>
        bool IsSolvedByUsing(Item item, PlayerQuest quest)
            => item.SpellList.TryGetValue(EventType.OnUse, out List<ItemSpell>? spells)
                && spells.Exists(spell => spell.Is(FunctionType.SolveQuest)
                    && spell.TryReadString(0, out string hash) && IsSolvedBy(quest, hash));

        /// <summary>
        /// A dungeon quest given while the caller holds the player's persistence gate: a Knubot line applies its effects
        /// under it, and a completed quest gives its NextStep under it. Accepting a dungeon quest hard-flushes the
        /// player's write-behind lane before it takes that gate (lane first, then gate), so the give is queued on the
        /// player's playfield and runs once the gate is released: in the same drain when the caller is itself inbound
        /// work (a dialog answer), else on the next tick. Never run inline: <see cref="Playfield.Playfield.DispatchPlayerProjection"/>
        /// would run it here, still under the gate. False when the player has no playfield or it takes no more work.
        /// </summary>
        bool TryDeferDungeon(Player player, QuestTemplate template, int? quality)
        {
            if (player.Playfield is not ZoneEngine_New.Core.Playfield.Playfield playfield)
                return false;

            return playfield.TryEnqueue(new ZoneEngine_New.Core.Playfield.PlayerProjectionInboundItem
            {
                Player = player,
                Projection = () => GiveDeferredDungeon(player, template, quality)
            });
        }

        /// <summary>
        /// Runs a deferred dungeon give on the player's tick, outside their gate. Every check is made again: a quest
        /// that became active meanwhile (a second answer) is skipped, so it is never given twice. A refusal reaches the
        /// player as a message, since the line that gave it has already been said.
        /// </summary>
        void GiveDeferredDungeon(Player player, QuestTemplate template, int? quality)
        {
            string? refused;
            if (System.Threading.Monitor.IsEntered(player.PersistenceGate))
                // Never queued again: a drain that somehow runs under the gate would requeue it forever.
                refused = "Mission acceptance is unavailable right now.";
            else if (GetLog(player).TryFind(template.Hash, out PlayerQuest? held) && held.IsActive)
            {
                _logger.Info(string.Format(CultureInfo.InvariantCulture, "Deferred dungeon quest {0} skipped char={1}: already active",
                    template.Hash, player.Identity.Instance));
                return;
            }
            else
            {
                try
                {
                    refused = DungeonAssigner == null ? "Mission dungeons are unavailable." : DungeonAssigner(player, template, quality);
                }
                catch (Exception exception)
                {
                    // Inbound work: an escape would fail the whole playfield heartbeat.
                    _logger.Error(exception, string.Format(CultureInfo.InvariantCulture, "Deferred dungeon quest {0} failed char={1}",
                        template.Hash, player.Identity.Instance));
                    refused = "Mission acceptance is unavailable right now.";
                }
            }

            if (refused == null)
                return;

            _logger.Warn(string.Format(CultureInfo.InvariantCulture, "Deferred dungeon quest {0} not given char={1}: {2}",
                template.Hash, player.Identity.Instance, refused));
            if (player.Session != null)
                ClientFeedback.SendFormatted(player, ClientFeedback.PlainText, refused);
        }

        /// <summary>
        /// Completes an active quest on request (an NPC turn-in): saves it, removes the journal entry, grants the
        /// reward and assigns NextStep, exactly as a finished kill objective does. False when it is not active. A
        /// Quests.json quest completes on the tick with its transactions queued behind it; a generated mission's earn
        /// is read from storage off the tick first, so it reports true while that is in flight and pays moments later.
        /// </summary>
        public bool TryComplete(Player player, string questId, out string result)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!GetLog(player).TryFind(questId, out PlayerQuest? quest) || !quest.IsActive)
            {
                result = string.Format(CultureInfo.InvariantCulture, "{0} has no active quest {1}.", player.Name, questId);
                return false;
            }

            if (RequiresBoundObjective(quest) && !quest.IsRewardPending)
            {
                result = "The accepted mission's exact objective must be completed first.";
                return false;
            }
            Complete(player, quest);
            if (quest.State == QuestState.Completed)
            {
                result = "Quest completed.";
                return true;
            }
            if (quest.IsCommitInFlight(_now().Ticks))
            {
                result = "Mission completion is being stored.";
                return true;
            }
            result = "Mission reward remains pending delivery.";
            return false;
        }

        /// <summary>
        /// Creates a generated quest in Quests.json format without assigning it: a terminal offer, or one quest a
        /// whole team shares. It gets its own id, expires at <paramref name="expiresAtUtc"/>, and may carry ACG
        /// building generator data. Returns the id to assign with <see cref="TryAssignGenerated"/>.
        /// </summary>
        public string CreateGenerated(QuestTemplate template, DateTime expiresAtUtc, QuestOwnerType ownerType, int ownerId,
            string? acgBuildingGeneratorJson = null)
        {
            ArgumentNullException.ThrowIfNull(template);

            string id = "G" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
            DateTime now = _now();
            _store.SaveGenerated(new GeneratedQuestRow
            {
                QuestId = id,
                OwnerType = (int)ownerType,
                OwnerId = ownerId,
                DefinitionJson = JsonSerializer.Serialize(template, QuestTemplate.JsonOptions),
                AcgBuildingGeneratorJson = acgBuildingGeneratorJson,
                CreatedAtUtcTicks = now.Ticks,
                ExpiresAtUtcTicks = expiresAtUtc.Ticks,
                UpdatedAtUtcTicks = now.Ticks
            });
            return id;
        }

        /// <summary>Assigns an existing generated quest (an accepted offer, or a team member joining it).</summary>
        public bool TryAssignGenerated(Player player, string questId, out string result)
        {
            ArgumentNullException.ThrowIfNull(player);

            GeneratedQuestRow? row = _store.LoadGenerated(questId);
            QuestTemplate? template = row == null ? null : Deserialize(row.DefinitionJson);
            if (row == null || template == null)
            {
                result = "Unknown generated quest: " + questId;
                return false;
            }

            DateTime expires = new DateTime(row.ExpiresAtUtcTicks, DateTimeKind.Utc);
            if (_now() >= expires)
            {
                result = "Generated quest " + questId + " has expired.";
                return false;
            }

            QuestLog log = GetLog(player);
            if (log.Quests.TryGetValue(questId, out PlayerQuest? held) && held.IsActive)
            {
                result = string.Format(CultureInfo.InvariantCulture, "{0} already has quest {1} ({2}).", player.Name, questId, template.Name);
                return false;
            }

            Assign(player, log, questId, QuestSource.Generated, template, expires, row.AcgBuildingGeneratorJson);
            result = string.Format(CultureInfo.InvariantCulture, "Gave quest {0} ({1}) to {2}.", questId, template.Name, player.Name);
            return true;
        }

        /// <summary>Creates a generated quest owned by <paramref name="player"/> and assigns it.</summary>
        public PlayerQuest AssignGenerated(Player player, QuestTemplate template, DateTime expiresAtUtc, string? acgBuildingGeneratorJson = null)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(template);

            string id = CreateGenerated(template, expiresAtUtc, QuestOwnerType.Character, player.Identity.Instance, acgBuildingGeneratorJson);
            return Assign(player, GetLog(player), id, QuestSource.Generated, template, expiresAtUtc, acgBuildingGeneratorJson);
        }

        /// <summary>
        /// Puts a generated quest that another service already stored (quest, character row and any items in one
        /// transaction) into the player's log and journal, without writing it again.
        /// </summary>
        public PlayerQuest AdoptGenerated(Player player, string questId, QuestTemplate template, DateTime assignedAtUtc,
            DateTime expiresAtUtc, string? acgJson)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(template);

            var quest = new PlayerQuest
            {
                QuestId = questId,
                Source = QuestSource.Generated,
                Template = template,
                State = QuestState.Active,
                Progress = 0,
                RequiredCount = template.RequiredCount,
                AssignedAtUtc = assignedAtUtc,
                ExpiresAtUtc = expiresAtUtc,
                AcgBuildingGeneratorJson = acgJson
            };

            GetLog(player).Quests[questId] = quest;
            QuestJournal.Send(player, quest, announce: true);
            GrantStartItems(player, quest);
            return quest;
        }

        /// <summary>
        /// Kill credit for <paramref name="npc"/>: each player's active kill quests on that NPC advance by one.
        /// The NPC matches on the hash it was spawned from (the dump's META hash) or its resolved template.
        /// <paramref name="nearby"/> are those of them close enough to raise their mission dungeon reward chance (null: all).
        /// One player's failure is logged and never costs the others their credit, nor the NPC the rest of its death.
        /// </summary>
        public void OnNpcKilled(NpcCharacter npc, IReadOnlyList<Player> players, IReadOnlyList<Player>? nearby = null)
        {
            ArgumentNullException.ThrowIfNull(npc);
            ArgumentNullException.ThrowIfNull(players);

            // A kill in a mission dungeon counts toward its token chance and keeps that slot dead across an unload.
            if (npc.Playfield is ZoneEngine_New.Core.Playfield.QuestDungeonPlayfield dungeon)
            {
                try
                {
                    RecordDungeonKill(dungeon, npc, nearby ?? players);
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Recording mission dungeon kill failed pf=" + dungeon.Identity.Instance + " npc=" + npc.Name);
                }
            }

            for (int p = 0; p < players.Count; p++)
            {
                try
                {
                    CreditKill(players[p], npc);
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Kill quest credit failed char=" + players[p].Identity.Instance + " npc=" + npc.Name);
                }
            }
        }

        void CreditKill(Player player, NpcCharacter npc)
        {
            List<PlayerQuest>? advanced = null;
            foreach (PlayerQuest quest in GetLog(player).Quests.Values)
            {
                // A Find Person target can be fought; killing it locates it too, since nothing else can complete it then.
                if (quest.IsActive && RequiresBoundObjective(quest)
                    && (quest.Template.IsKill || quest.Template.Action == QuestTemplate.TargetNpcAction))
                {
                    TryEarnNpcObjective(player, quest, npc, targeted: false);
                    continue;
                }
                if (!npc.IsReturnedObjective && quest.IsActive && quest.Template.IsKill && Matches(npc, quest.Template.Objective.Npc))
                    (advanced ??= new List<PlayerQuest>()).Add(quest);
            }

            for (int i = 0; advanced != null && i < advanced.Count; i++)
                Advance(player, advanced[i], npc);
        }

        /// <summary>
        /// <paramref name="npc"/> died with nobody present who gets kill credit (whoever hurt it died or left). In a mission
        /// dungeon it is dead all the same: its corpse can be looted, so a rebuild must not bring it back.
        /// </summary>
        internal void OnNpcDiedUncredited(NpcCharacter npc)
        {
            ArgumentNullException.ThrowIfNull(npc);
            if (npc.Playfield is ZoneEngine_New.Core.Playfield.QuestDungeonPlayfield dungeon)
                RecordDungeonKill(dungeon, npc, Array.Empty<Player>());
        }

        /// <summary>
        /// <paramref name="player"/> selected <paramref name="npc"/>: active TargetNpc quests on that NPC complete when
        /// the player has line of sight to it. Matches the same way as kill credit; a generated Find Person mission
        /// completes on its own bound objective NPC.
        /// </summary>
        public void OnNpcTargeted(Player player, NpcCharacter npc)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(npc);

            TryEarnTargetedNpcObjectives(player, npc);

            List<PlayerQuest>? found = FindActiveOn(player, npc, QuestTemplate.TargetNpcAction);
            // Raycast only when something would complete.
            if (found == null)
                return;
            if (player.HasLineOfSightTo(npc))
                CompleteAll(player, found);
            else
                player.AwaitSightOf(npc, _now().Add(SightRecheck));
        }

        /// <summary>How often an NPC selected out of sight is looked for again.</summary>
        internal static readonly TimeSpan SightRecheck = TimeSpan.FromSeconds(1);

        /// <summary>
        /// The client reports a selection once. A quest NPC selected from behind something (the Dust Brigade terminals,
        /// bug #1351) completed nothing then, and walking up to it with it still selected never asked again. So while it
        /// stays the player's selection, shown to this client, on this playfield and wanted by an active step, the same
        /// check runs again once a second. Only a player waiting like that costs anything: one ray a second.
        /// </summary>
        internal void RecheckAwaitedNpc(Player player)
        {
            if (player.AwaitedSight is not NpcCharacter npc || _now() < player.NextSightCheckUtc)
                return;

            player.StopAwaitingSight();
            if (player.Target == npc.Identity && npc.Playfield != null && ReferenceEquals(npc.Playfield, player.Playfield)
                && player.Playfield.GetRequiredService<ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality>().IsVisibleTo(npc, player))
                OnNpcTargeted(player, npc);
        }

        /// <summary>
        /// <paramref name="player"/> selected <paramref name="target"/>, a world item standing on an ordinary playfield:
        /// active Quests.json Find Item steps whose <see cref="QuestObjective.WorldItem"/> hash covers its template
        /// complete when the player has line of sight to it (live: the Key to the Garden of Gilthar's "Find still intact
        /// Ark." closed on selecting the Ancient Control Panel in Adonis, nothing taken). The item stays in the world for
        /// every other holder of the step. A generated mission's Find Item completes only on its own bound objective
        /// (<see cref="TryEarnTargetedFindItem"/>).
        /// </summary>
        public void OnWorldItemTargeted(Player player, StaticDynel target)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(target);
            if (target is MissionObjectiveItem || player.Playfield?.GetService<IGameData>() is not IGameData gameData)
                return;

            int targetLowId = target.ItemTemplateLowId;
            int targetHighId = target is WorldItem worldItem ? worldItem.HighId : targetLowId;
            List<PlayerQuest>? found = null;
            foreach (PlayerQuest quest in GetLog(player).Quests.Values)
            {
                if (quest.IsActive && quest.Template.IsFindItem
                    && !RequiresBoundObjective(quest)
                    && quest.Template.Objective.WorldItem is { Length: > 0 } worldItemHash
                    && HashHolds(gameData, worldItemHash, targetLowId, targetHighId))
                    (found ??= new List<PlayerQuest>()).Add(quest);
            }

            // Raycast only when something would complete.
            if (found != null && player.HasLineOfSightTo(target))
                CompleteAll(player, found);
        }

        /// <summary>
        /// <paramref name="player"/> used <paramref name="item"/> on <paramref name="npc"/> (GenericCmd UseItemOnCharacter):
        /// active UseItemOnCharacter quests on that NPC whose <see cref="QuestObjective.SpecItem"/> hash covers the item
        /// complete when the player has line of sight to it. The item is kept. True when one completed. A quest the item's
        /// own use solves (<see cref="SolveQuest"/>) is left to that use.
        /// </summary>
        public bool OnItemUsedOnNpc(Player player, Item item, NpcCharacter npc)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(npc);
            if (player.Playfield?.GetService<IGameData>() is not IGameData gameData)
                return false;

            List<PlayerQuest>? found = null;
            foreach (PlayerQuest quest in GetLog(player).Quests.Values)
            {
                if (quest.IsActive
                    && string.Equals(quest.Template.Action, QuestTemplate.UseItemOnCharacterAction, StringComparison.Ordinal)
                    && !RequiresBoundObjective(quest)
                    && Matches(npc, quest.Template.Objective.Npc)
                    && quest.Template.Objective.SpecItem is { Length: > 0 } specItem
                    && HashHolds(gameData, specItem, item)
                    && !IsSolvedByUsing(item, quest))
                    (found ??= new List<PlayerQuest>()).Add(quest);
            }

            // Raycast only when something would complete.
            if (found == null || !player.HasLineOfSightTo(npc))
                return false;

            CompleteAll(player, found);
            return true;
        }

        /// <summary>
        /// <paramref name="player"/> used <paramref name="item"/> (from the main inventory, in use range; the caller checks)
        /// on <paramref name="target"/>: active EscortItem steps whose <see cref="QuestObjective.SpecItem"/> hash covers the
        /// item and whose <see cref="QuestObjective.WorldItem"/> hash covers the target complete. Both items stay where they
        /// are. A step with <see cref="QuestObjective.WorldItemInstance"/> completes only on that Terminal. True when one completed.
        /// </summary>
        public bool OnItemUsedOnWorldItem(Player player, Item item, StaticDynel target)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(target);
            if (player.Playfield?.GetService<IGameData>() is not IGameData gameData)
                return false;

            int targetLowId = target.ItemTemplateLowId;
            int targetHighId = target is WorldItem worldItem ? worldItem.HighId : targetLowId;
            List<PlayerQuest>? found = null;
            foreach (PlayerQuest quest in GetLog(player).Quests.Values)
            {
                if (quest.IsActive
                    && string.Equals(quest.Template.Action, QuestTemplate.EscortItemAction, StringComparison.Ordinal)
                    && !RequiresBoundObjective(quest)
                    && quest.Template.Objective.SpecItem is { Length: > 0 } specItem
                    && quest.Template.Objective.WorldItem is { Length: > 0 } worldItemHash
                    && (quest.Template.Objective.WorldItemInstance is not uint bound
                        || (target.Identity.Type == IdentityType.Terminal && unchecked((uint)target.Identity.Instance) == bound))
                    && HashHolds(gameData, specItem, item.LowId, item.HighId)
                    && HashHolds(gameData, worldItemHash, targetLowId, targetHighId))
                    (found ??= new List<PlayerQuest>()).Add(quest);
            }

            if (found == null)
                return false;

            CompleteAll(player, found);
            return true;
        }

        /// <summary>
        /// A tradeskill combine made <paramref name="result"/>: active Assemble quests whose
        /// <see cref="QuestObjective.SpecItem"/> hash covers that item complete.
        /// </summary>
        public void OnItemAssembled(Player player, Item result)
            => CompleteItemAction(player, QuestTemplate.AssembleAction, result);

        /// <summary>
        /// The player equipped <paramref name="item"/>: active Equip quests whose <see cref="QuestObjective.SpecItem"/>
        /// hash covers that item complete.
        /// </summary>
        public void OnItemEquipped(Player player, Item item)
            => CompleteItemAction(player, QuestTemplate.EquipAction, item);

        void CompleteItemAction(Player player, string action, Item item)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(item);
            if (player.Playfield?.GetService<IGameData>() is not IGameData gameData)
                return;

            List<PlayerQuest>? found = null;
            foreach (PlayerQuest quest in GetLog(player).Quests.Values)
            {
                if (quest.IsActive && string.Equals(quest.Template.Action, action, StringComparison.Ordinal)
                    && !RequiresBoundObjective(quest)
                    && quest.Template.Objective.SpecItem is { Length: > 0 } specItem
                    && HashHolds(gameData, specItem, item))
                    (found ??= new List<PlayerQuest>()).Add(quest);
            }

            if (found != null)
                CompleteAll(player, found);
        }

        /// <summary>Template ids each item hash covers (all its leaf families), resolved once per hash.</summary>
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<int>> _itemHashIds = new(StringComparer.Ordinal);

        bool HashHolds(IGameData gameData, string hash, Item item) => HashHolds(gameData, hash, item.LowId, item.HighId);

        bool HashHolds(IGameData gameData, string hash, int lowId, int highId)
        {
            if (string.IsNullOrEmpty(hash))
                return false;

            HashSet<int> ids = _itemHashIds.GetOrAdd(hash, key =>
            {
                var leaves = new List<HashInstance>();
                gameData.CollectHashLeafInstances(key, leaves);
                var set = new HashSet<int>();
                foreach (HashInstance leaf in leaves)
                    set.UnionWith(leaf.TemplateIds);
                return set;
            });
            return ids.Contains(lowId) || ids.Contains(highId);
        }

        List<PlayerQuest>? FindActiveOn(Player player, NpcCharacter npc, string action)
        {
            List<PlayerQuest>? found = null;
            foreach (PlayerQuest quest in GetLog(player).Quests.Values)
            {
                if (quest.IsActive && string.Equals(quest.Template.Action, action, StringComparison.Ordinal)
                    && !RequiresBoundObjective(quest)
                    && Matches(npc, quest.Template.Objective.Npc))
                    (found ??= new List<PlayerQuest>()).Add(quest);
            }

            return found;
        }

        /// <summary>Completing can assign a follow-up quest, so the log is not walked while completing.</summary>
        void CompleteAll(Player player, List<PlayerQuest> quests)
        {
            for (int i = 0; i < quests.Count; i++)
                Complete(player, quests[i]);
        }

        static bool Matches(NpcCharacter npc, string? objectiveNpc)
        {
            if (string.IsNullOrEmpty(objectiveNpc))
                return false;

            return string.Equals(npc.SpawnHash, objectiveNpc, StringComparison.Ordinal)
                || string.Equals(npc.MobTemplate?.Hash, objectiveNpc, StringComparison.Ordinal);
        }

        void Advance(Player player, PlayerQuest quest, NpcCharacter npc)
        {
            quest.Progress = Math.Min(quest.RequiredCount, quest.Progress + 1);
            // A search ("find a Bio Analyzing Computer by killing robots") can end on any kill.
            if (quest.Remaining > 0 && quest.Template.Objective.FindChance is int chance && Random.Shared.Next(100) < chance)
                quest.Progress = quest.RequiredCount;
            if (quest.Remaining > 0)
            {
                Save(player, quest);
                // Retail: category 110 id 204307477 with the remaining count and the NPC name as arguments.
                ClientFeedback.SendFormatted(player, ClientFeedback.KillsRemaining, quest.Remaining, npc.Name ?? string.Empty);
                return;
            }

            Complete(player, quest);
        }

        PlayerQuest Assign(Player player, QuestLog log, string questId, QuestSource source, QuestTemplate template,
            DateTime? expiresAtUtc, string? acgJson)
        {
            DateTime assignedAtUtc = _now();
            var quest = new PlayerQuest
            {
                QuestId = questId,
                Source = source,
                Template = template,
                State = QuestState.Active,
                Progress = 0,
                RequiredCount = template.RequiredCount,
                AssignedAtUtc = assignedAtUtc,
                ExpiresAtUtc = source == QuestSource.Generated ? expiresAtUtc : template.ExpiresAt(assignedAtUtc),
                AcgBuildingGeneratorJson = acgJson
            };

            log.Quests[questId] = quest;
            Save(player, quest);
            // The announce flag makes the client print "You got a new mission" itself.
            QuestJournal.Send(player, quest, announce: true);
            GrantStartItems(player, quest);
            return quest;
        }

        /// <summary>
        /// The step's <see cref="QuestTemplate.StartItems"/>, handed over as it is assigned: to the first free inventory
        /// slot, else overflow, like a Knubot <c>{spawn}</c>. A Unique item already held is left out; one whose item hash did
        /// not resolve at load is left out with a warning (the quest still runs).
        /// </summary>
        void GrantStartItems(Player player, PlayerQuest quest)
        {
            if (quest.Template.StartItems is not { Count: > 0 } startItems)
                return;

            foreach (QuestRewardItem definition in startItems)
            {
                if (definition.Id <= 0 || definition.HighId is <= 0 || definition.Quality <= 0)
                {
                    _logger.Warn(string.Format(CultureInfo.InvariantCulture, "Quest {0} start item {1} does not resolve; not given char={2}",
                        quest.QuestId, string.IsNullOrEmpty(definition.Hash) ? definition.Id.ToString(CultureInfo.InvariantCulture) : definition.Hash,
                        player.Identity.Instance));
                    continue;
                }

                Item item = _items.CreateWithNewInstance(definition.Id, definition.HighId ?? definition.Id, definition.Quality, ItemSource.Quest);
                if (UniqueItems.WouldDuplicate(player, item, out string uniqueName))
                {
                    ClientFeedback.SendFormatted(player, ClientFeedback.AlreadyHaveUniqueItem, uniqueName);
                    continue;
                }

                Knubot.KnubotItems.Give(player, item, _flush);
            }
        }

        void ExpireDue(Player player, QuestLog log)
        {
            DateTime now = _now();
            // Collected first (no allocation on the usual nothing-due call): ending a dungeon copy adds to the log.
            List<PlayerQuest>? due = null;
            foreach (PlayerQuest quest in log.Quests.Values)
            {
                if (quest.IsActive && !quest.IsRewardPending && quest.ExpiresAtUtc is DateTime expires && now >= expires)
                    (due ??= new List<PlayerQuest>()).Add(quest);
            }

            for (int i = 0; due != null && i < due.Count; i++)
            {
                PlayerQuest quest = due[i];
                quest.State = QuestState.Expired;
                Save(player, quest);
                QuestJournal.SendEnded(player, quest, CharacterActionType.QuestExpired);
                QuestJournal.Delete(player, quest);
                Ended(player, quest);
            }
        }

        /// <summary>
        /// The player's rows, with template quests read from Quests.json and generated quests (definition,
        /// expiry, ACG data) from generatedquests.
        /// </summary>
        QuestLog Load(Player player)
        {
            int characterId = player.Identity.Instance;
            var generated = new Dictionary<string, GeneratedQuestRow>(StringComparer.Ordinal);
            foreach (GeneratedQuestRow row in _store.LoadGeneratedFor(characterId))
                generated[row.QuestId] = row;

            var log = new QuestLog();
            foreach (CharacterQuestRow row in _store.Load(characterId))
            {
                var source = (QuestSource)row.Source;
                QuestTemplate? template = null;
                GeneratedQuestRow? definition = null;
                if (source == QuestSource.Template)
                    template = _catalog.TryGet(row.QuestId, out QuestTemplate found) ? found : null;
                else if (generated.TryGetValue(row.QuestId, out definition))
                    template = Deserialize(definition.DefinitionJson);

                if (template == null)
                {
                    _logger.Warn(string.Format(CultureInfo.InvariantCulture, "Quest {0} for char={1} has no definition; skipped",
                        row.QuestId, characterId));
                    continue;
                }

                var assignedAtUtc = new DateTime(row.AssignedAtUtcTicks, DateTimeKind.Utc);
                log.Quests[row.QuestId] = new PlayerQuest
                {
                    QuestId = row.QuestId,
                    Source = source,
                    Template = template,
                    State = (QuestState)row.State,
                    Progress = row.Progress,
                    RequiredCount = row.RequiredCount,
                    AssignedAtUtc = assignedAtUtc,
                    // A template quest's expiry follows from when it was assigned, so it needs no stored column.
                    ExpiresAtUtc = definition != null ? new DateTime(definition.ExpiresAtUtcTicks, DateTimeKind.Utc) : template.ExpiresAt(assignedAtUtc),
                    AcgBuildingGeneratorJson = definition?.AcgBuildingGeneratorJson
                };
                PlayerQuest loaded = log.Quests[row.QuestId];
            }

            return log;
        }

        static QuestTemplate? Deserialize(string? json)
        {
            if (string.IsNullOrEmpty(json))
                return null;

            try
            {
                return JsonSerializer.Deserialize<QuestTemplate>(json, QuestTemplate.JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// The player's state only; a generated quest's definition lives in generatedquests. A Quests.json quest's row is
        /// written behind, in order with its earn and reward; a generated mission's stays a direct write, read by its own
        /// transactions.
        /// </summary>
        void Save(Player player, PlayerQuest quest)
        {
            CharacterQuestRow row = new()
            {
                CharacterId = player.Identity.Instance,
                QuestId = quest.QuestId,
                Source = (int)quest.Source,
                State = (int)quest.State,
                Progress = quest.Progress,
                RequiredCount = quest.RequiredCount,
                AssignedAtUtcTicks = quest.AssignedAtUtc.Ticks,
                UpdatedAtUtcTicks = _now().Ticks
            };
            if (quest.Source != QuestSource.Template || player.Identity.Instance <= 0)
                _store.Save(row);
            else if (!player.IsPersistenceQuarantined) // A quarantined aggregate is reloaded from storage, never written.
                _flush.Enqueue(player, () => _store.Save(row));
        }
    }
}
