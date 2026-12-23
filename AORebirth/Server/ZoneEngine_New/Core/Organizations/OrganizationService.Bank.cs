namespace ZoneEngine_New.Core.Organizations
{
    using System;
    using System.Globalization;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>
    /// The organization bank. Credits only ever move so that a crash can lose them, never copy them: a deposit stores
    /// the character's lower cash before the bank grows; a withdrawal takes from the bank before the character is paid.
    /// </summary>
    public sealed partial class OrganizationService
    {
        void BankView(Player player)
        {
            if (!RequireOrganization(player, out int organizationId) || Cached(organizationId) is not { } state
                || state.Member(player.Identity.Instance) is not { } me)
                return;
            GoverningForm form = Rules.FormOf(state.GoverningForm);
            // The lowest rank may not look, except in a single-rank form (declared retail rule).
            if (!form.SingleRank && !state.IsLeader(me.CharacterId) && me.Rank >= form.LowestRank)
            {
                Reply(player, OrgText.Org(OrgText.BankRankTooLow));
                return;
            }

            Reply(player, OrgText.Org(OrgText.BankBalance, state.Bank));
        }

        static bool TryAmount(string text, out int amount)
            => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out amount) && amount > 0;

        void BankAdd(Player player, string args)
        {
            if (!RequireOrganization(player, out int organizationId))
                return;
            if (!TryAmount(args, out int amount))
            {
                Reply(player, OrgText.Org(OrgText.CreditsNotAllowed));
                return;
            }

            int cash = player.Stats.GetOrZero(CharacterStat.Cash, StatDetail.Base);
            if (cash < amount)
            {
                Reply(player, OrgText.Org(OrgText.NotEnoughCredits));
                return;
            }

            if (Cached(organizationId) is { } cached && cached.Bank + amount > Rules.BankCap)
            {
                Reply(player, OrgText.Org(OrgText.CreditsNotAllowed));
                return;
            }

            if (player.IsPersistenceQuarantined || player.Playfield is not Playfield playfield
                || playfield.GetService<CharacterSnapshotService>() is not { } snapshot
                || playfield.GetService<InventoryFlushService>() is not { } flush)
                return;
            int characterId = player.Identity.Instance;
            if (!_busy.TryAdd(characterId, 0))
                return;

            int after = cash - amount;
            using (Modules.StatChangeScope.Begin(AORebirth.Modules.Events.StatChangeReason.OrgBank, BankSource(organizationId)))
                player.Stats.Set(CharacterStat.Cash, after, StatDetail.Base, dirty: true);
            player.FlushDirtyStats();
            var record = new StatRecord { StatId = (int)CharacterStat.Cash, StatValue = after };
            try
            {
                // The player's write-behind lane: the lower cash is stored first (with the inventory changes it may come
                // from), then the bank grows.
                lock (player.PersistenceGate)
                {
                    CharacterSnapshotService.StatSync sync = snapshot.CaptureSync(player, [record]);
                    flush.Enqueue(player, () =>
                    {
                        Outcome? outcome = null;
                        try
                        {
                            snapshot.SyncStats(player, sync);
                            outcome = Deposit(player, organizationId, amount);
                        }
                        finally
                        {
                            _busy.TryRemove(characterId, out _);
                        }

                        Outcome done = outcome!;
                        if (done.State != null)
                            Deliver(player, done);
                        else if (!done.Uncertain)
                            PayOrElse(player, () => Refund(player, organizationId, amount, done),
                                () => _logger.Error(string.Format(CultureInfo.InvariantCulture,
                                    "Organization bank deposit was refused after the player left; owed to character={0} org={1} amount={2}",
                                    characterId, organizationId, amount)));
                        else
                        {
                            Deliver(player, done);
                            BankChangedElsewhere(organizationId);
                        }
                    });
                }
            }
            catch
            {
                _busy.TryRemove(characterId, out _);
                throw;
            }
        }

        // Runs in the player's lane. A deposit that did not commit returns an outcome without a state: the caller refunds.
        // EXPLOIT guard: when the connection broke during the commit nobody knows whether the bank grew. A refund then paid
        // the credits a second time, so that one is logged for staff and never refunded.
        Outcome Deposit(Player player, int organizationId, int amount)
        {
            try
            {
                return InOrganization(player, organizationId, (tx, state, me) =>
                    tx.TryAdjustBank(amount, Rules.BankCap) ? new Outcome() : ActorLine(player, OrgText.Org(OrgText.CreditsNotAllowed)));
            }
            catch (DatabaseCommitOutcomeUnknownException exception)
            {
                _logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                    "Organization bank deposit outcome unknown, not refunded character={0} org={1} amount={2}",
                    player.Identity.Instance, organizationId, amount));
                Outcome unsure = ActorLine(player, "Your deposit could not be confirmed. If your organization bank did not receive it, please contact a GM.");
                unsure.Uncertain = true;
                return unsure;
            }
            catch (Exception exception)
            {
                _logger.Error(exception, string.Format(CultureInfo.InvariantCulture,
                    "Organization bank deposit failed character={0} org={1} amount={2}; refunding", player.Identity.Instance, organizationId, amount));
                return new Outcome();
            }
        }

        void Refund(Player player, int organizationId, int amount, Outcome outcome)
        {
            int current = player.Stats.GetOrZero(CharacterStat.Cash, StatDetail.Base);
            int refunded = Math.Min(amount, CashLimit.Room(current));
            PayOnTick(player, organizationId, refunded);
            if (refunded < amount)
                _logger.Warn(string.Format(CultureInfo.InvariantCulture,
                    "Organization bank refund capped character={0} amount={1} refunded={2}", player.Identity.Instance, amount, refunded));
            foreach (LostEden.Protocol.Messages.MessageBody message in outcome.Actor)
                player.Session?.Send(message);
        }

        void BankRemove(Player player, string args)
        {
            if (!RequireOrganization(player, out int organizationId))
                return;
            if (Cached(organizationId) is { } cached && !cached.IsLeader(player.Identity.Instance))
            {
                Reply(player, OrgText.Org(OrgText.NotLeaderBankRemove));
                return;
            }

            // The character's own limit is checked first: credits taken out are never more than it can hold.
            if (!TryAmount(args, out int amount) || amount > CashLimit.Room(player.Stats.GetOrZero(CharacterStat.Cash, StatDetail.Base)))
            {
                Reply(player, OrgText.Org(OrgText.CreditsNotAllowed));
                return;
            }

            Run(player, () => InOrganization(player, organizationId, (tx, state, me) =>
            {
                if (!state.IsLeader(me.CharacterId))
                    return ActorLine(player, OrgText.Org(OrgText.NotLeaderBankRemove));
                if (state.Bank < amount || !tx.TryAdjustBank(-amount, Rules.BankCap))
                    return ActorLine(player, OrgText.Org(OrgText.BankInsufficient, state.Bank));
                _logger.Info(string.Format(CultureInfo.InvariantCulture,
                    "Organization bank withdrawal org={0} character={1} amount={2} balance={3}", state.Id, me.CharacterId, amount, state.Bank - amount));
                return Withdrawn(player, organizationId, amount);
            }));
        }

        /// <summary>
        /// The bank is <paramref name="amount"/> lower: the player gets it, or, should the player be gone before it is paid,
        /// the bank has it back.
        /// </summary>
        Outcome Withdrawn(Player player, int organizationId, int amount) => new()
        {
            Payout = () => PayOrElse(player, () => PayWithdrawal(player, organizationId, amount), () => ReturnToBank(organizationId, amount))
        };

        // The bank already paid: credit the character, and put back anything it can no longer hold.
        void PayWithdrawal(Player player, int organizationId, int amount)
        {
            if (player.IsPersistenceQuarantined)
            {
                // Its memory is being thrown away: credits paid into it would be gone.
                ReturnToBank(organizationId, amount);
                return;
            }

            int current = player.Stats.GetOrZero(CharacterStat.Cash, StatDetail.Base);
            int paid = Math.Min(amount, CashLimit.Room(current));
            PayOnTick(player, organizationId, paid);
            if (paid < amount)
                ReturnToBank(organizationId, amount - paid);
        }

        const int PayoutAttempts = 20;
        internal TimeSpan PayoutRetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

        /// <summary>
        /// Exactly one of the two: <paramref name="pay"/> on the player's tick, tried again for a while should the player be
        /// between playfields, or <paramref name="gone"/> once the player has left without being paid.
        /// </summary>
        void PayOrElse(Player player, Action pay, Action gone)
        {
            int settled = 0;
            void TryPay() => Dispatch(player, () =>
            {
                if (System.Threading.Interlocked.Exchange(ref settled, 1) == 0)
                    pay();
            });

            TryPay();
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    for (int attempt = 1; attempt <= PayoutAttempts; attempt++)
                    {
                        await System.Threading.Tasks.Task.Delay(PayoutRetryDelay).ConfigureAwait(false);
                        if (System.Threading.Volatile.Read(ref settled) != 0)
                            return;
                        if (attempt < PayoutAttempts)
                            TryPay();
                    }
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Organization payout retry failed character=" + player.Identity.Instance);
                }

                if (System.Threading.Interlocked.Exchange(ref settled, 1) == 0)
                    gone();
            });
        }

        void ReturnToBank(int organizationId, int amount)
        {
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    bool returned = _store.Transact(organizationId, tx => tx.Row != null && tx.TryAdjustBank(amount, Rules.BankCap));
                    if (returned)
                        BankChangedElsewhere(organizationId);
                    else
                        _logger.Warn(string.Format(CultureInfo.InvariantCulture,
                            "Organization bank could not take back {0} credits org={1}", amount, organizationId));
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Organization bank return failed org=" + organizationId);
                }
            });
        }

        /// <summary>The organization bank as a module audit source (module API 1.17): the org id and its name.</summary>
        AORebirth.Modules.Events.StatChangeSource BankSource(int organizationId)
            => new() { DetailId = organizationId, Name = Cached(organizationId)?.Name ?? string.Empty };

        /// <summary>On the player's tick: adds credits and stores them through its write-behind lane.</summary>
        void PayOnTick(Player player, int organizationId, int amount)
        {
            if (amount <= 0)
                return;
            int value = CashLimit.Clamp((long)player.Stats.GetOrZero(CharacterStat.Cash, StatDetail.Base) + amount);
            using (Modules.StatChangeScope.Begin(AORebirth.Modules.Events.StatChangeReason.OrgBank, BankSource(organizationId)))
                player.Stats.Set(CharacterStat.Cash, value, StatDetail.Base, dirty: true);
            player.FlushDirtyStats();
            if (player.IsPersistenceQuarantined || player.Playfield is not Playfield playfield
                || playfield.GetService<CharacterSnapshotService>() is not { } snapshot
                || playfield.GetService<InventoryFlushService>() is not { } flush)
            {
                player.SaveState.MarkDirty();
                return;
            }

            var record = new StatRecord { StatId = (int)CharacterStat.Cash, StatValue = value };
            lock (player.PersistenceGate)
            {
                CharacterSnapshotService.StatSync sync = snapshot.CaptureSync(player, [record]);
                flush.Enqueue(player, () => snapshot.SyncStats(player, sync));
            }
        }
    }
}
