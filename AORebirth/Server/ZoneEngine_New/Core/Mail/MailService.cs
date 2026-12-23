namespace ZoneEngine_New.Core.Mail
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using System.Threading.Tasks;

    using AORebirth.Interfaces.Persistence.Characters;
    using AORebirth.Modules.Events;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Configuration;
    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Logging;
    using ZoneEngine_New.Core.Modules;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Trade;
    using ZoneEngine_New.Core.World;

    /// <summary>
    /// Mail between characters, at Mail Terminals (<see cref="MailTerminal"/>): a letter has a subject and body and may
    /// carry credits, or an item with or without a cash-on-delivery charge. Every letter costs the same postage and goes
    /// express. The recipient takes what a letter holds, deletes it once it holds nothing, or returns it to its sender
    /// (only a cash-on-delivery letter, or one holding a unique item the reader already has; never twice).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Storage decides. A letter is a mail row; the item it holds keeps its instance id and its item_instances row moves
    /// into the letter (container 0xC773, the mail id) and out to its reader, never reminted. Only the character whose
    /// mailbox holds a letter changes it, in their own write-behind lane, in the same transaction as their items and
    /// credits (<see cref="InventoryActionService.TryCommit"/>); a send only inserts. The database refuses a take or a
    /// return unless the letter still holds exactly what memory read, and locks the item where the letter holds it, so a
    /// second take of the same letter can never store.
    /// </para>
    /// <para>
    /// Memory follows each action at once on the reader's tick (a taken letter is empty before its write stores), so
    /// nothing can be taken twice in memory either. A mailbox is read from storage only while none of its reader's
    /// writes are outstanding, and a read that finishes after a newer action is dropped: a stale read never puts back
    /// what was taken. A send reads its recipient off the tick, then charges and removes the item on the sender's tick
    /// once everything is checked again.
    /// </para>
    /// <para>
    /// Letters to a character on another zone instance are announced through World (<see cref="ArrivedCommand"/>):
    /// their mailbox reads storage again the next time it is opened and the envelope shows the unread count.
    /// </para>
    /// </remarks>
    public sealed class MailService : IDisposable
    {
        /// <summary>World command: a letter reached the character whose id is the argument.</summary>
        public const string ArrivedCommand = "mail.arrived";

        /// <summary>Most letters one mailbox read holds; above the most a mailbox may be configured to hold.</summary>
        internal const int LoadLimit = GameplayMail.MaxLettersLimit + 50;

        /// <summary>Writes a mailbox may have outstanding at once; more are refused as busy.</summary>
        const int MaxPendingWrites = 32;

        /// <summary>How long a read or a send may be outstanding before another may start (its tick work was dropped).</summary>
        const long InFlightMs = 30_000;

        /// <summary>The skill a sent letter locks for the send cooldown, as the retail mail system did.</summary>
        const int SendLockStat = (int)CharacterStat.ComputerLiteracy;

        /// <summary>Longest recipient name accepted.</summary>
        const int MaxNameLength = 32;

        /// <summary>Flags every letter shows; bit 0 read, bit 1 nothing left to take.</summary>
        const int BaseFlags = 0x7C;

        const int SweepBatch = 500;
        const int MaxSweepBatches = 20;

        /// <summary>item_instances.ContainerType of an item a letter holds.</summary>
        internal const IdentityType ItemContainerType = IdentityType.MailTerminal;

        static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);
        static readonly TimeSpan FirstSweep = TimeSpan.FromMinutes(2);

        readonly InventoryActionService _inventory;
        readonly TradeService _trades;
        readonly IMailRepository _repository;
        readonly IItemBuilder _items;
        readonly IItemInstanceIdAllocator _ids;
        readonly GameplayMail _rules;
        readonly Lazy<PlayfieldManager> _playfields;
        readonly IZoneLogger _logger;
        readonly WorldCommands? _commands;
        readonly ConditionalWeakTable<Player, Mailbox> _boxes = new();
        Timer? _sweep;
        int _sweeping;
        int _started;
        volatile bool _disposed;

        public MailService(InventoryActionService inventory, TradeService trades, IMailRepository repository, IItemBuilder items,
            IItemInstanceIdAllocator ids, GameplaySettings settings, Lazy<PlayfieldManager> playfields, IZoneLogger logger,
            WorldCommands? commands = null)
        {
            _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
            _trades = trades ?? throw new ArgumentNullException(nameof(trades));
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
            _items = items ?? throw new ArgumentNullException(nameof(items));
            _ids = ids ?? throw new ArgumentNullException(nameof(ids));
            _rules = (settings ?? throw new ArgumentNullException(nameof(settings))).Mail;
            _playfields = playfields ?? throw new ArgumentNullException(nameof(playfields));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _commands = commands;
            FindOnline = id => _playfields.Value.FindPlayer(id, out Player player) ? player : null;
            Background = work => Task.Run(work);
            Dispatch = DispatchOnTick;
        }

        public GameplayMail Rules => _rules;

        /// <summary>Now; tests move it on.</summary>
        internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

        /// <summary>The character's authoritative player on this instance, or null. Tests replace it.</summary>
        internal Func<int, Player?> FindOnline { get; set; }

        /// <summary>Runs a blocking read off the tick. Tests run it at once.</summary>
        internal Action<Action> Background { get; set; }

        /// <summary>Runs an action on the player's tick, if they are still in play here. Tests run it at once.</summary>
        internal Action<Player, Action> Dispatch { get; set; }

        /// <summary>Hooks logins and other instances' deliveries and starts the expiry sweep. Call once PlayfieldManager exists.</summary>
        public void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
                return;
            _playfields.Value.PlayerRegistered += OnPlayerRegistered;
            _commands?.Register(ArrivedCommand, OnArrivedElsewhere);
            _sweep = new Timer(_ => Sweep(), null, FirstSweep, SweepInterval);
        }

        public void Dispose()
        {
            _disposed = true;
            _sweep?.Dispose();
            if (_started != 0)
                _playfields.Value.PlayerRegistered -= OnPlayerRegistered;
        }

        // ------------------------------------------------------------------------------------------------ messages

        /// <summary>A <see cref="MailMessage"/> from the client, on its playfield's tick.</summary>
        public void Handle(Player player, MailMessage message)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(message);
            if (!MailTerminal.TryGetOpened(player, out MailTerminal terminal))
            {
                if (message.Action is MailAction.OpenOrRequest or MailAction.SendMail or MailAction.TakeAll or MailAction.Delete
                    or MailAction.ReturnToSender)
                    RequirementFeedback.SendText(player, "You must be at a mail terminal.");
                return;
            }
            if (!CanAct(player))
                return;

            Mailbox box = Box(player);
            try
            {
                switch (message.Action)
                {
                    case MailAction.OpenOrRequest:
                        if (message.MailId == 0)
                            Open(player, box);
                        else
                            Read(player, box, message.MailId);
                        return;
                    case MailAction.SendMail:
                        BeginSend(player, box, terminal, message);
                        return;
                    case MailAction.TakeAll:
                        Take(player, box, terminal, message.MailId);
                        return;
                    case MailAction.Delete:
                        Delete(player, box, message.MailId);
                        return;
                    case MailAction.ReturnToSender:
                        Return(player, box, message.MailId);
                        return;
                    default:
                        // Flags and the server's own actions are never taken from a client.
                        return;
                }
            }
            catch (Exception exception)
            {
                // A failed apply: TryCommit quarantined and closed the player when memory had changed.
                _logger.Error(exception, "Mail action failed char=" + player.Identity.Instance + " action=" + message.Action);
            }
        }

        /// <summary>
        /// Who may use mail: in play, alive, with a loaded inventory that is not quarantined, and not trading (a trade
        /// window holds items and credits the mail must not touch).
        /// </summary>
        bool CanAct(Player player)
            => player.Session?.State == SessionState.InPlay && !player.IsDead && !player.IsPersistenceQuarantined
                && player.Inventory.IsHydrated && player.Identity.Instance > 0 && !_trades.TryGetSession(player, out _);

        // ------------------------------------------------------------------------------------------------ mailbox

        Mailbox Box(Player player) => _boxes.GetValue(player, _ => new Mailbox());

        /// <summary>The mailbox list: read from storage when not read yet or something arrived, otherwise from memory.</summary>
        void Open(Player player, Mailbox box)
        {
            long now = Environment.TickCount64;
            lock (box.Sync)
            {
                if (now < box.LoadingUntil)
                    return;
                if (box.Loaded && !box.Stale)
                {
                    SendList(player, box);
                    return;
                }
                if (box.PendingWrites > 0)
                {
                    // Storage is behind memory: never read it over the outstanding writes.
                    if (box.Loaded)
                        SendList(player, box);
                    else
                        RequirementFeedback.SendText(player, "Your mailbox is busy; try again in a moment.");
                    return;
                }
                box.LoadingUntil = now + InFlightMs;
            }
            Load(player, box, attempt: 0);
        }

        void Load(Player player, Mailbox box, int attempt)
        {
            int version, arrivals;
            lock (box.Sync)
            {
                version = box.Version;
                arrivals = box.Arrivals;
            }
            int characterId = player.Identity.Instance;
            Background(() =>
            {
                MailboxSnapshot snapshot;
                try
                {
                    snapshot = _repository.LoadMailbox(characterId, LoadLimit);
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Mailbox read failed char=" + characterId);
                    lock (box.Sync)
                        box.LoadingUntil = 0;
                    Dispatch(player, () => RequirementFeedback.SendText(player, "Your mailbox could not be read; try again later."));
                    return;
                }
                Dispatch(player, () => ApplyLoad(player, box, snapshot, version, arrivals, attempt));
            });
        }

        void ApplyLoad(Player player, Mailbox box, MailboxSnapshot snapshot, int version, int arrivals, int attempt)
        {
            lock (box.Sync)
            {
                if (box.Version != version || box.PendingWrites > 0)
                {
                    // An action changed the mailbox while it was read: the read may be older than memory.
                    box.Stale = true;
                    if (box.Loaded || attempt >= 2 || box.PendingWrites > 0)
                    {
                        box.LoadingUntil = 0;
                        if (box.Loaded)
                            SendList(player, box);
                        return;
                    }
                }
                else
                {
                    Dictionary<int, ItemInstanceRecord> rows = new();
                    foreach (ItemInstanceRecord row in snapshot.Items)
                    {
                        if (row.ContainerType == (int)ItemContainerType && row.ContainerPlacement == 0)
                            rows.TryAdd(row.ContainerInstance, row);
                    }
                    box.Letters.Clear();
                    foreach (PersistedMailData stored in snapshot.Letters)
                        box.Letters[stored.MailId] = ToLetter(player, stored, rows);
                    box.Loaded = true;
                    box.LoadingUntil = 0;
                    box.Stale = box.Arrivals != arrivals;
                    SendList(player, box);
                    SetUnread(player, box.Letters.Values.Count(letter => !letter.Read));
                    return;
                }
            }
            Load(player, box, attempt + 1);
        }

        Letter ToLetter(Player player, PersistedMailData stored, Dictionary<int, ItemInstanceRecord> rows)
        {
            var letter = new Letter
            {
                MailId = stored.MailId, SenderId = stored.SenderId, SenderName = stored.SenderName ?? string.Empty,
                Subject = stored.Subject ?? string.Empty, Body = stored.Body ?? string.Empty, Credits = stored.Credits, Cod = stored.Cod,
                ItemInstanceId = stored.ItemInstanceId, Returned = stored.Returned, SentAtUtc = stored.SentAtUtc, Read = stored.Read,
                SenderExists = stored.SenderExists
            };
            if (stored.ItemInstanceId <= 0)
                return letter;
            if (!rows.TryGetValue(stored.MailId, out ItemInstanceRecord? row) || row.InstanceId != stored.ItemInstanceId
                || !_items.TryFromInstanceRecord(row, out Item item))
            {
                // Shown, but nothing can be taken or returned until storage holds the item where the letter says.
                letter.Broken = true;
                _logger.Error("Mail " + stored.MailId + " of char=" + player.Identity.Instance + " holds item " + stored.ItemInstanceId
                    + " that is not stored in it or has no template");
                return letter;
            }
            letter.ItemRow = row;
            letter.Item = item;
            return letter;
        }

        /// <summary>The letter's details; reading an unread letter marks it read.</summary>
        void Read(Player player, Mailbox box, ulong requested)
        {
            Letter? letter = Find(box, requested);
            if (letter == null)
            {
                RequirementFeedback.SendText(player, "That mail was not found.");
                return;
            }
            SendDetail(player, letter);
            if (letter.Read)
                return;
            if (!CanWrite(player, box))
                return;

            bool committed = _inventory.TryCommit(player, [],
                () => !letter.Read && Find(box, requested) == letter,
                () =>
                {
                    lock (box.Sync)
                    {
                        letter.Read = true;
                        box.Version++;
                        box.PendingWrites++;
                    }
                },
                mail: new MailMutationData { Kind = MailMutationKind.MarkRead, MailId = letter.MailId, RecipientId = player.Identity.Instance },
                stored: () => Stored(box));
            if (!committed)
                return;
            SendList(player, box);
            SetUnread(player, CountUnread(box));
        }

        // ------------------------------------------------------------------------------------------------ send

        /// <summary>
        /// Checks the letter, then reads the recipient off the tick (<see cref="FinishSend"/> charges and sends on the
        /// tick once everything is checked again). One send at a time per character, at most one per cooldown: a sent
        /// letter locks Computer Literacy for <see cref="GameplayMail.SendCooldownSeconds"/>, so the client shows the
        /// timer and the wait survives a relog (skill locks are persisted with an absolute expiry).
        /// </summary>
        void BeginSend(Player player, Mailbox box, MailTerminal terminal, MailMessage message)
        {
            if (Check(player, message, out Draft draft) is string refused)
            {
                RequirementFeedback.SendText(player, refused);
                return;
            }
            TimeSpan remaining = player.SkillLocks.Remaining(SendLockStat, DateTime.UtcNow);
            if (remaining > TimeSpan.Zero)
            {
                int seconds = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
                RequirementFeedback.SendText(player, "You must wait " + seconds.ToString(CultureInfo.InvariantCulture)
                    + (seconds == 1 ? " second" : " seconds") + " before sending another letter.");
                return;
            }
            long now = Environment.TickCount64;
            lock (box.Sync)
            {
                if (now < box.SendingUntil)
                {
                    RequirementFeedback.SendText(player, "Your last letter is still being sent.");
                    return;
                }
                box.SendingUntil = now + InFlightMs;
            }

            Background(() =>
            {
                MailRecipient? recipient;
                try
                {
                    recipient = _repository.FindRecipient(draft.RecipientName);
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Mail recipient read failed char=" + player.Identity.Instance);
                    lock (box.Sync)
                        box.SendingUntil = 0;
                    Dispatch(player, () => RequirementFeedback.SendText(player, "The letter could not be sent; try again later."));
                    return;
                }
                Dispatch(player, () =>
                {
                    try
                    {
                        FinishSend(player, box, terminal, draft, recipient);
                    }
                    catch (Exception exception)
                    {
                        _logger.Error(exception, "Mail send failed char=" + player.Identity.Instance);
                    }
                    finally
                    {
                        lock (box.Sync)
                            box.SendingUntil = 0;
                    }
                });
            });
        }

        /// <summary>Everything about a letter that needs no recipient: its text, credits, charge, item and postage.</summary>
        string? Check(Player player, MailMessage message, out Draft draft)
        {
            draft = default;
            string recipient = (message.Recipient ?? string.Empty).Trim();
            if (!IsName(recipient))
                return "There is no character by that name.";
            if (string.Equals(recipient, player.Name, StringComparison.OrdinalIgnoreCase))
                return "You can not send mail to yourself.";
            string subject = (message.Subject ?? string.Empty).Trim();
            if (!IsText(subject, _rules.MaxSubjectLength, multiline: false) || subject.Length == 0)
                return "A subject is 1 to " + _rules.MaxSubjectLength.ToString(CultureInfo.InvariantCulture)
                    + " letters, digits, spaces or punctuation (no < or >).";
            string body = (message.Body ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd();
            if (!IsText(body, _rules.MaxBodyLength, multiline: true))
                return "A letter is at most " + _rules.MaxBodyLength.ToString(CultureInfo.InvariantCulture)
                    + " letters, digits, spaces, line breaks or punctuation (no < or >).";

            long credits = message.Credits > 0 ? message.Credits : 0;
            long cod = message.Credits < 0 ? -(long)message.Credits : 0;
            if (credits > TradeRules.MaxCash || cod > TradeRules.MaxCash)
                return "That is more credits than a letter can carry.";

            Item? item = null;
            int slot = 0;
            if (message.Item.Type != IdentityType.None || message.Item.Instance != 0)
            {
                if (message.Item.Type == IdentityType.Container)
                    return "You can not send containers by mail.";
                if (message.Item.Type != IdentityType.Inventory
                    || !player.Inventory.Inventory.Content.TryGetValue(message.Item.Instance, out Item? held))
                    return "The item must be in your main inventory.";
                if (RefuseItem(player, held) is string refusedItem)
                    return refusedItem;
                item = held;
                slot = message.Item.Instance;
            }
            if (cod > 0 && item == null)
                return "Cash on delivery mail must contain an item.";

            long cost = _rules.Postage + credits;
            if (Cash(player) < cost)
                return "You do not have the " + cost.ToString("N0", CultureInfo.InvariantCulture) + " credits this letter costs to send.";
            draft = new Draft(recipient, subject, body, credits, cod, item, slot, cost);
            return null;
        }

        /// <summary>
        /// Why an item cannot be sent, or null: a loose main-inventory item with a stored or storable instance, not a bag
        /// (its contents would go with it), not NoDrop or temporary, not locked for a move, trade or use.
        /// </summary>
        static string? RefuseItem(Player player, Item item)
        {
            if (InventoryMoveService.IsBagItem(item))
                return "You can not send containers by mail.";
            if (item.ExpiresAtUtc != null)
                return "You can not send temporary items by mail.";
            if (TradeRules.IsMissionKey(item))
                return "You can not send mission keys by mail.";
            if (TradeRules.IsNoDrop(item))
                return "You can not send nodrop items by mail.";
            if (item.InstanceId <= 0 || item.StackCount <= 0 || item.Locked || player.Inventory.IsLockedForTransfer(item))
                return "That item can not be sent right now.";
            return null;
        }

        void FinishSend(Player player, Mailbox box, MailTerminal terminal, Draft draft, MailRecipient? recipient)
        {
            if (!CanAct(player) || !MailTerminal.TryGetOpened(player, out MailTerminal current) || !ReferenceEquals(current, terminal))
            {
                RequirementFeedback.SendText(player, "You must be at a mail terminal.");
                return;
            }
            if (recipient == null || recipient.CharacterId <= 0)
            {
                RequirementFeedback.SendText(player, "There is no character by that name.");
                return;
            }
            int me = player.Identity.Instance;
            if (recipient.CharacterId == me)
            {
                RequirementFeedback.SendText(player, "You can not send mail to yourself.");
                return;
            }
            if (recipient.Letters >= _rules.MaxLetters)
            {
                RequirementFeedback.SendText(player, "The recipient's mailbox is full.");
                return;
            }

            Container page = player.Inventory.Inventory;
            Item? item = draft.Item;
            bool StillHeld() => item == null
                || (page.Content.TryGetValue(draft.Slot, out Item? held) && ReferenceEquals(held, item) && RefuseItem(player, item) == null);
            if (!StillHeld())
            {
                RequirementFeedback.SendText(player, "The item is no longer where it was.");
                return;
            }
            if (Cash(player) < draft.Cost)
            {
                RequirementFeedback.SendText(player, "You do not have the " + draft.Cost.ToString("N0", CultureInfo.InvariantCulture)
                    + " credits this letter costs to send.");
                return;
            }

            int mailId = _ids.Allocate();
            int cash = Cash(player);
            int newCash = (int)(cash - draft.Cost);
            var letterContainer = new Identity { Type = ItemContainerType, Instance = mailId };
            string senderName = player.Name ?? string.Empty;
            int recipientId = recipient.CharacterId;
            var mutation = new MailMutationData
            {
                Kind = MailMutationKind.Send, MailId = mailId, RecipientId = recipientId, SenderId = me, SenderName = senderName,
                Subject = draft.Subject, Body = draft.Body, Credits = draft.Credits, Cod = draft.Cod, ItemInstanceId = item?.InstanceId ?? 0
            };
            bool committed = _inventory.TryCommit(player,
                item != null ? [new InventoryRowChange(item, letterContainer, 0, item.StackCount)] : [],
                () => StillHeld() && Cash(player) == cash && !player.IsDead && senderName.Length > 0,
                () =>
                {
                    if (item != null)
                    {
                        page.Content.Remove(draft.Slot);
                        player.Session?.Send(new CharacterActionMessage
                        {
                            Identity = player.Identity,
                            Action = CharacterActionType.DeleteItem,
                            Target = new Identity { Type = IdentityType.Inventory, Instance = draft.Slot }
                        });
                    }
                    if (draft.Cost > 0)
                        SetCash(player, newCash, terminal);
                },
                draft.Cost > 0 ? [new StatRecord { StatId = (int)CharacterStat.Cash, StatValue = newCash }] : null,
                mail: mutation,
                stored: () =>
                {
                    if (mutation.Undeliverable)
                        CameBack(player, "The recipient of your letter no longer exists. It is in your own mailbox.");
                    else
                        Delivered(recipientId);
                });
            if (!committed)
            {
                RequirementFeedback.SendText(player, "The letter could not be sent.");
                return;
            }

            if (_rules.SendCooldownSeconds > 0)
            {
                int locked = player.LockSkill(SendLockStat, _rules.SendCooldownSeconds, DateTime.UtcNow);
                player.ShowSkillLock(SendLockStat, _rules.SendCooldownSeconds, locked);
            }
            player.FlushDirtyStats();
            if (item != null)
                ModuleHooks.ItemMoved(player, item, ModuleHooks.Place(ItemPlaceKind.Inventory), ModuleHooks.Place(ItemPlaceKind.Mail, terminal.Identity));
            player.Session?.Send(new MailMessage
            {
                Identity = player.Identity, Action = MailAction.SendAccepted, EchoAction = (short)MailAction.SendMail, AcceptedMailId = mailId
            });
            Audit("send", player, mailId, recipientId, draft.Credits, draft.Cod, item, draft.Cost);
            RequirementFeedback.SendText(player, "Mail sent to " + recipient.Name + ".");
        }

        // ------------------------------------------------------------------------------------------------ take, delete, return

        /// <summary>
        /// Takes everything the letter holds: its credits, or its item (paying the cash-on-delivery charge, which goes to
        /// the sender in a letter of its own, in the same transaction).
        /// </summary>
        void Take(Player player, Mailbox box, MailTerminal terminal, ulong requested)
        {
            Letter? letter = Find(box, requested);
            if (letter == null)
            {
                RequirementFeedback.SendText(player, "That mail was not found.");
                return;
            }
            if (letter.IsEmpty)
            {
                RequirementFeedback.SendText(player, "The contents of this mail have already been taken.");
                return;
            }
            if (letter.Broken)
            {
                // The sweep may have emptied it since: read it again.
                lock (box.Sync)
                    box.Stale = true;
                RequirementFeedback.SendText(player, "The contents of this mail can not be taken right now.");
                return;
            }
            if (HoldsMissionKey(player, box, letter))
                return;
            if (!CanWrite(player, box))
                return;

            int cash = Cash(player);
            long newCash = cash - letter.Cod + letter.Credits;
            if (newCash < 0)
            {
                RequirementFeedback.SendText(player, "You do not have the " + letter.Cod.ToString("N0", CultureInfo.InvariantCulture)
                    + " credits to pay for this mail.");
                return;
            }
            if (newCash > TradeRules.MaxCash)
            {
                RequirementFeedback.SendText(player, "You cannot hold that many credits.");
                return;
            }

            Container page = player.Inventory.Inventory;
            Item? item = letter.Item;
            ItemInstanceRecord? source = letter.ItemRow;
            int free = -1;
            if (item != null)
            {
                free = page.FindFreeSlot();
                if (free < 0)
                {
                    RequirementFeedback.SendText(player, "You have no room in your inventory.");
                    return;
                }
                if (TradeRules.IsUnique(item) && TradeRules.WouldDuplicateUnique(player, item.LowId, item.HighId))
                {
                    RequirementFeedback.SendText(player, "You already have one of those.");
                    return;
                }
            }

            int me = player.Identity.Instance;
            int senderId = letter.SenderId;
            long credits = letter.Credits, cod = letter.Cod;
            int paymentId = cod > 0 ? _ids.Allocate() : 0;
            string payer = player.Name ?? string.Empty;
            var mutation = new MailMutationData
            {
                Kind = MailMutationKind.Take, MailId = letter.MailId, RecipientId = me, ExpectedSenderId = senderId, Credits = credits,
                Cod = cod, ItemInstanceId = letter.ItemInstanceId, PaymentMailId = paymentId
            };
            if (cod > 0)
            {
                mutation.PaymentSenderName = payer;
                mutation.PaymentSubject = Clip("Payment: " + letter.Subject, GameplayMail.MaxSubjectLengthLimit);
                mutation.PaymentBody = payer + " paid " + cod.ToString("N0", CultureInfo.InvariantCulture)
                    + " credits cash on delivery for your mail \"" + letter.Subject + "\".";
            }
            bool committed = _inventory.TryCommit(player,
                item != null ? [new InventoryRowChange(item, page.Identity, free, item.StackCount)] : [],
                () => Find(box, requested) == letter && !letter.IsEmpty && letter.Item == item && Cash(player) == cash
                    && (item == null || !page.Content.ContainsKey(free)) && !player.IsDead,
                () =>
                {
                    lock (box.Sync)
                    {
                        letter.Credits = 0;
                        letter.Cod = 0;
                        letter.ItemInstanceId = 0;
                        letter.Item = null;
                        letter.ItemRow = null;
                        letter.Read = true;
                        box.Version++;
                        box.PendingWrites++;
                    }
                    if (item != null)
                    {
                        if (!page.Add(free, item))
                            throw new InvalidOperationException("Reserved inventory slot changed.");
                        SendGrant(player, item);
                    }
                    if (newCash != cash)
                        SetCash(player, (int)newCash, terminal);
                },
                newCash != cash ? [new StatRecord { StatId = (int)CharacterStat.Cash, StatValue = (int)newCash }] : null,
                source != null ? [source] : null,
                mail: mutation,
                stored: () =>
                {
                    Stored(box);
                    if (cod > 0)
                        Delivered(senderId);
                });
            if (!committed)
            {
                RequirementFeedback.SendText(player, "The contents of this mail can not be taken right now.");
                return;
            }

            player.FlushDirtyStats();
            if (item != null)
                ModuleHooks.ItemMoved(player, item, ModuleHooks.Place(ItemPlaceKind.Mail, terminal.Identity), ModuleHooks.Place(ItemPlaceKind.Inventory));
            Audit("take", player, letter.MailId, senderId, credits, cod, item, 0);
            SendDetail(player, letter);
            SendFlags(player, letter);
            SendList(player, box);
            SetUnread(player, CountUnread(box));
        }

        /// <summary>
        /// A letter from before keys were refused still holds a mission key: it stays closed. The key's mission may end at
        /// any moment and take the key out of the letter in storage, and a change expecting it would then be refused there
        /// and disconnect the reader. The mailbox is read again when next opened, which shows the letter empty by then.
        /// </summary>
        static bool HoldsMissionKey(Player player, Mailbox box, Letter letter)
        {
            if (letter.Item == null || !TradeRules.IsMissionKey(letter.Item))
                return false;
            lock (box.Sync)
                box.Stale = true;
            RequirementFeedback.SendText(player, "This mail holds a mission key. The key leaves the mail when its mission ends.");
            return true;
        }

        /// <summary>Deletes a letter that holds nothing.</summary>
        void Delete(Player player, Mailbox box, ulong requested)
        {
            Letter? letter = Find(box, requested);
            if (letter == null)
            {
                SendList(player, box);
                return;
            }
            if (HoldsMissionKey(player, box, letter))
                return;
            if (!letter.IsEmpty)
            {
                RequirementFeedback.SendText(player, "Take what the mail holds, or return it, before deleting it.");
                return;
            }
            if (!CanWrite(player, box))
                return;

            bool committed = _inventory.TryCommit(player, [],
                () => Find(box, requested) == letter && letter.IsEmpty,
                () =>
                {
                    lock (box.Sync)
                    {
                        box.Letters.Remove(letter.MailId);
                        box.Version++;
                        box.PendingWrites++;
                    }
                },
                mail: new MailMutationData { Kind = MailMutationKind.Delete, MailId = letter.MailId, RecipientId = player.Identity.Instance },
                stored: () => Stored(box));
            if (!committed)
                return;
            SendList(player, box);
            SetUnread(player, CountUnread(box));
        }

        /// <summary>
        /// Gives a letter back to its sender with what it holds, without its charge: only a cash-on-delivery letter or
        /// one holding a unique item the reader already has, from a character that still exists, and never twice.
        /// </summary>
        void Return(Player player, Mailbox box, ulong requested)
        {
            Letter? letter = Find(box, requested);
            if (letter == null)
            {
                SendList(player, box);
                return;
            }
            if (HoldsMissionKey(player, box, letter))
                return;
            bool uniqueHeld = letter.Item != null && TradeRules.IsUnique(letter.Item)
                && TradeRules.WouldDuplicateUnique(player, letter.Item.LowId, letter.Item.HighId);
            int me = player.Identity.Instance;
            if (letter.Returned || letter.SenderId <= 0 || letter.SenderId == me || letter.Broken || (letter.Cod <= 0 && !uniqueHeld))
            {
                RequirementFeedback.SendText(player, "To return the mail, it must either be cash on delivery, or you must already have the "
                    + "unique item. In addition, the mail must not have been returned before.");
                return;
            }
            if (!letter.SenderExists)
            {
                RequirementFeedback.SendText(player, "The sender of this mail no longer exists.");
                return;
            }
            if (!CanWrite(player, box))
                return;

            int senderId = letter.SenderId;
            string returner = player.Name ?? string.Empty;
            var mutation = new MailMutationData
            {
                Kind = MailMutationKind.Return, MailId = letter.MailId, RecipientId = me, ExpectedSenderId = senderId,
                Credits = letter.Credits, Cod = letter.Cod, ItemInstanceId = letter.ItemInstanceId, SenderName = returner,
                Subject = Clip("Returned: " + letter.Subject, GameplayMail.MaxSubjectLengthLimit)
            };
            bool committed = _inventory.TryCommit(player, [],
                () => Find(box, requested) == letter && !letter.Returned && returner.Length > 0,
                () =>
                {
                    lock (box.Sync)
                    {
                        box.Letters.Remove(letter.MailId);
                        box.Version++;
                        box.PendingWrites++;
                    }
                },
                mail: mutation,
                stored: () =>
                {
                    Stored(box);
                    if (mutation.Undeliverable)
                        CameBack(player, "The sender of that mail no longer exists. It is still in your mailbox.");
                    else
                        Delivered(senderId);
                });
            if (!committed)
                return;
            Audit("return", player, letter.MailId, senderId, mutation.Credits, mutation.Cod, letter.Item, 0);
            SendList(player, box);
            SetUnread(player, CountUnread(box));
            RequirementFeedback.SendText(player, "The mail was returned to its sender.");
        }

        /// <summary>A write may be queued: the mailbox is read and not swamped with outstanding writes.</summary>
        static bool CanWrite(Player player, Mailbox box)
        {
            lock (box.Sync)
            {
                if (box.Loaded && box.PendingWrites < MaxPendingWrites)
                    return true;
            }
            RequirementFeedback.SendText(player, "Your mailbox is busy; try again in a moment.");
            return false;
        }

        static Letter? Find(Mailbox box, ulong requested)
        {
            if (requested == 0 || requested > int.MaxValue)
                return null;
            lock (box.Sync)
                return box.Loaded && box.Letters.TryGetValue((int)requested, out Letter? letter) ? letter : null;
        }

        /// <summary>On the lane's writer once a mailbox write stored.</summary>
        static void Stored(Mailbox box)
        {
            lock (box.Sync)
                box.PendingWrites--;
        }

        static int CountUnread(Mailbox box)
        {
            lock (box.Sync)
                return box.Letters.Values.Count(letter => !letter.Read);
        }

        // ------------------------------------------------------------------------------------------------ deliveries

        /// <summary>A letter for <paramref name="characterId"/> stored: tell whichever instance has them.</summary>
        void Delivered(int characterId)
        {
            if (characterId <= 0)
                return;
            if (FindOnline(characterId) is Player player)
            {
                Arrived(player);
                return;
            }
            if (_commands != null)
                _ = _commands.ToCharacterAsync(characterId, ArrivedCommand, characterId.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// On the lane's writer: the character a letter was for is gone, and storage left it with <paramref name="player"/>.
        /// Their mailbox is read again when next opened.
        /// </summary>
        void CameBack(Player player, string line)
        {
            Arrived(player);
            Dispatch(player, () => RequirementFeedback.SendText(player, line));
        }

        void OnArrivedElsewhere(AORebirth.World.Contracts.V1.InstanceCommand command)
        {
            if (command.Arguments.Count == 1 && int.TryParse(command.Arguments[0], NumberStyles.None, CultureInfo.InvariantCulture, out int id)
                && FindOnline(id) is Player player)
                Arrived(player);
        }

        /// <summary>New mail: the mailbox reads storage again when next opened, and the envelope and a line say so.</summary>
        void Arrived(Player player)
        {
            Mailbox box = Box(player);
            lock (box.Sync)
            {
                box.Arrivals++;
                box.Stale = true;
            }
            RefreshUnread(player, announce: true);
        }

        void OnPlayerRegistered(Player player)
        {
            if (!_disposed)
                RefreshUnread(player, announce: false);
        }

        /// <summary>Counts the unread letters in storage, then shows the count on the player's tick.</summary>
        void RefreshUnread(Player player, bool announce)
        {
            int characterId = player.Identity.Instance;
            if (characterId <= 0)
                return;
            Background(() =>
            {
                int unread;
                try
                {
                    unread = _repository.CountUnread(characterId);
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Unread mail count failed char=" + characterId);
                    return;
                }
                Dispatch(player, () =>
                {
                    SetUnread(player, unread);
                    if (announce && unread > 0)
                        RequirementFeedback.SendText(player, "You have new mail. Visit a mail terminal to read it.");
                });
            });
        }

        /// <summary>The envelope: the unread count, to this player only (nobody else needs their mail).</summary>
        static void SetUnread(Player player, int unread)
        {
            unread = Math.Max(0, unread);
            player.Stats.Set(CharacterStat.UnreadMailCount, unread, StatDetail.Base);
            player.Session?.Send(StatMessages.For(player.Identity, [new GameTuple<Stat, int>((Stat)CharacterStat.UnreadMailCount, unread)]));
        }

        void DispatchOnTick(Player player, Action action)
        {
            if (_disposed || player.Playfield is not ZoneEngine_New.Core.Playfield.Playfield playfield)
                return;
            playfield.DispatchPlayerProjection(player, () =>
            {
                if (!ReferenceEquals(player.Playfield, playfield) || player.Session == null || FindOnline(player.Identity.Instance) != player)
                    return;
                try
                {
                    action();
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Mail update failed char=" + player.Identity.Instance);
                }
            });
        }

        /// <summary>Deletes letters that hold nothing once they are older than the retention, a batch at a time.</summary>
        internal int Sweep()
        {
            if (_disposed || Interlocked.Exchange(ref _sweeping, 1) == 1)
                return 0;
            int deleted = 0;
            try
            {
                _repository.ReleaseDeadItems(Quests.Dungeons.QuestDungeonService.KeyLowId);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Releasing the dead items held by mail failed");
            }

            try
            {
                DateTime before = Clock() - TimeSpan.FromDays(_rules.RetentionDays);
                for (int batch = 0; batch < MaxSweepBatches; batch++)
                {
                    int count = _repository.DeleteExpired(before, SweepBatch);
                    deleted += count;
                    if (count < SweepBatch)
                        break;
                }
                if (deleted > 0)
                    _logger.Info("Mail sweep deleted " + deleted.ToString(CultureInfo.InvariantCulture) + " empty letters");
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Mail sweep failed");
            }
            finally
            {
                Interlocked.Exchange(ref _sweeping, 0);
            }
            return deleted;
        }

        // ------------------------------------------------------------------------------------------------ wire

        void SendList(Player player, Mailbox box)
        {
            List<MailEntry> entries;
            lock (box.Sync)
                entries = box.Letters.Values.OrderByDescending(letter => letter.SentAtUtc).ThenByDescending(letter => letter.MailId)
                    .Select(letter => Entry(letter, summary: true)).ToList();
            player.Session?.Send(new MailMessage { Identity = player.Identity, Action = MailAction.MailboxList, Entries = entries });
        }

        void SendDetail(Player player, Letter letter)
        {
            player.Session?.Send(new MailMessage { Identity = player.Identity, Action = MailAction.MailDetail, Detail = Entry(letter, summary: false) });
            SendFlags(player, letter);
        }

        static void SendFlags(Player player, Letter letter)
            => player.Session?.Send(new MailMessage
            {
                Identity = player.Identity, Action = MailAction.UpdateMailFlags, MailId = (ulong)letter.MailId, Flags = Flags(letter)
            });

        MailEntry Entry(Letter letter, bool summary)
        {
            int sent = (int)Math.Clamp(new DateTimeOffset(DateTime.SpecifyKind(letter.SentAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds(), 0, int.MaxValue);
            var entry = new MailEntry
            {
                MailId = (ulong)letter.MailId,
                From = letter.SenderName,
                Subject = letter.Subject,
                SentUnix = sent,
                // A letter that holds something is kept until it is emptied.
                ExpiresUnix = letter.IsEmpty ? (int)Math.Min(int.MaxValue, sent + (long)_rules.RetentionDays * 86400) : int.MaxValue,
                Flags = Flags(letter),
                IsSummary = summary
            };
            if (summary)
                return entry;
            entry.Credits = letter.Cod > 0 ? -(int)letter.Cod : (int)letter.Credits;
            if (letter.Item is Item item)
            {
                entry.ItemLowId = item.LowId;
                entry.ItemHighId = item.HighId;
                entry.ItemQuality = item.Quality;
                entry.ItemCount = item.StackCount;
            }
            entry.Body = letter.Body;
            return entry;
        }

        static int Flags(Letter letter) => BaseFlags | (letter.Read ? 1 : 0) | (letter.IsEmpty ? 2 : 0);

        // ------------------------------------------------------------------------------------------------ helpers

        static int Cash(Player player) => player.Stats.GetOrZero(CharacterStat.Cash, StatDetail.Base);

        static void SetCash(Player player, int cash, MailTerminal terminal)
        {
            using (StatChangeScope.Begin(StatChangeReason.Shop, ModuleHooks.SourceOf(terminal)))
                player.Stats.Set(CharacterStat.Cash, TradeRules.ClampCash(cash), StatDetail.Base, dirty: true);
        }

        /// <summary>The item appeared in the player's main inventory: the client places it in its first free slot.</summary>
        static void SendGrant(Player player, Item item)
            => player.Session?.Send(new AddTemplateMessage
            {
                Identity = player.Identity, HighId = item.HighId, LowId = item.LowId, Quality = item.Quality, Count = item.StackCount
            });

        /// <summary>A character name: letters, digits and hyphens.</summary>
        static bool IsName(string name)
        {
            if (name.Length == 0 || name.Length > MaxNameLength)
                return false;
            foreach (char c in name)
            {
                if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-'))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Printable ASCII (and line breaks in a body), no angle brackets: the client reads markup (&lt;font&gt;, links)
        /// in text it shows.
        /// </summary>
        internal static bool IsText(string text, int maxLength, bool multiline)
        {
            if (text.Length > maxLength)
                return false;
            foreach (char c in text)
            {
                if (c == '\n' && multiline)
                    continue;
                if (c is < ' ' or > '~' or '<' or '>')
                    return false;
            }
            // "~&" starts a client text reference, which it expands before it reads the markup.
            return !text.Contains("~&", StringComparison.Ordinal);
        }

        static string Clip(string text, int maxLength) => text.Length <= maxLength ? text : text[..maxLength];

        void Audit(string action, Player player, int mailId, int otherId, long credits, long cod, Item? item, long cost)
            => _logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Mail {0} char={1} mail={2} other={3} credits={4} cod={5} item={6} low={7} ql={8} count={9} cost={10}",
                action, player.Identity.Instance, mailId, otherId, credits, cod, item?.InstanceId ?? 0, item?.LowId ?? 0, item?.Quality ?? 0,
                item?.StackCount ?? 0, cost));

        // ------------------------------------------------------------------------------------------------ state

        /// <summary>A letter checked before its recipient is read.</summary>
        readonly record struct Draft(string RecipientName, string Subject, string Body, long Credits, long Cod, Item? Item, int Slot, long Cost);

        /// <summary>One character's mailbox as this instance last read it, changed by their actions on their tick.</summary>
        internal sealed class Mailbox
        {
            public readonly object Sync = new();
            public readonly Dictionary<int, Letter> Letters = new();
            public bool Loaded;

            /// <summary>A read is outstanding until then (Environment.TickCount64); 0 when none is.</summary>
            public long LoadingUntil;

            /// <summary>Something may have arrived since the last read: the next open reads storage again.</summary>
            public bool Stale;

            /// <summary>Changes on every action applied here; a read started before one is dropped.</summary>
            public int Version;

            /// <summary>Changes on every delivery announced.</summary>
            public int Arrivals;

            /// <summary>Writes queued in the lane and not stored yet. Storage is not read while any are.</summary>
            public int PendingWrites;

            /// <summary>A send is between its recipient read and its commit until then; 0 when none is.</summary>
            public long SendingUntil;
        }

        internal sealed class Letter
        {
            public int MailId;
            public int SenderId;
            public string SenderName = string.Empty;
            public string Subject = string.Empty;
            public string Body = string.Empty;
            public long Credits;
            public long Cod;
            public int ItemInstanceId;
            public ItemInstanceRecord? ItemRow;
            public Item? Item;
            public bool Returned;
            public DateTime SentAtUtc;
            public bool Read;
            public bool SenderExists;

            /// <summary>Stored as holding an item that could not be read: nothing can be taken or returned.</summary>
            public bool Broken;

            public bool IsEmpty => Credits <= 0 && Cod <= 0 && ItemInstanceId <= 0;
        }

        internal bool TryGetMailbox(Player player, out Mailbox box) => _boxes.TryGetValue(player, out box!);
    }
}
