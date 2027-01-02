namespace ZoneEngine_New.Core.LandControl
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Runtime.CompilerServices;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Network;

    using PlayfieldInstance = ZoneEngine_New.Core.Playfield.Playfield;

    /// <summary>
    /// Organization contracts (universal advantages): items an organization's leader installs in the contract container
    /// (/org contract, the 0xDEAA container), whose ScalingModify functions (53175: value x level / 200) every member
    /// carries while the organization's controllers allow them. Retail caps: 3 advantages per controller, their total QL
    /// at most twice the controllers' total QL, activated in install order, the rest disabled; each takes effect a while
    /// after it is installed (Delmus: 2 hours).
    /// </summary>
    public sealed partial class LandControlService
    {
        /// <summary>OrgServer subtypes the client reads for contracts (Gamecode.dll OrgServerIIR_c 0x10126b69).</summary>
        const byte OrgServerContractList = 1, OrgServerAdvantage = 6;

        volatile IReadOnlyDictionary<int, LandControlContract[]> _contracts = new Dictionary<int, LandControlContract[]>();

        /// <summary>The active advantage set each organization had at its last evaluation, so a change (an activation coming due) reaches its members.</summary>
        readonly Dictionary<int, string> _activeSignatures = new();
        readonly object _contractLock = new();

        /// <summary>The advantages each player's client was told are on (OrgServer 6), so only changes are sent.</summary>
        readonly ConditionalWeakTable<Player, HashSet<(int Low, int High, int Quality)>> _sentContracts = new();

        void ReloadContracts()
        {
            IReadOnlyList<LandControlContract> all = _store.LoadContracts();
            _contracts = all.GroupBy(c => c.OrganizationId).ToDictionary(g => g.Key, g => g.ToArray());
            var organizations = new HashSet<int>(_contracts.Keys);
            lock (_contractLock)
                organizations.UnionWith(_activeSignatures.Keys);
            foreach (int organizationId in organizations)
                RefreshContractsIfChanged(organizationId);
        }

        IReadOnlyList<LandControlContract> ContractsOf(int organizationId)
            => _contracts.TryGetValue(organizationId, out LandControlContract[]? contracts) ? contracts : [];

        /// <summary>
        /// The organization's contracts in effect now: installed past their activation delay, in install order, while the
        /// organization's planted controllers allow them (count and total QL).
        /// </summary>
        internal IReadOnlyList<LandControlContract> ActiveContracts(int organizationId, DateTime nowUtc)
        {
            if (!Enabled || organizationId <= 0)
                return [];
            LandControlSiteState[] controllers = SitesOf(organizationId).Where(s => s.IsPlanted).ToArray();
            int countCap = Rules.ContractsPerController * controllers.Length;
            long qualityCap = (long)Rules.ContractQualityPerControllerQuality * controllers.Sum(s => (long)s.ControllerQuality);
            var active = new List<LandControlContract>();
            long quality = 0;
            foreach (LandControlContract contract in ContractsOf(organizationId).Where(c => !c.Pending)
                .OrderBy(c => c.InstalledAtUtc).ThenBy(c => c.Slot))
            {
                if (contract.InstalledAtUtc + Rules.ContractActivation > nowUtc)
                    continue;
                if (active.Count >= countCap || quality + contract.Quality > qualityCap)
                    break;
                active.Add(contract);
                quality += contract.Quality;
            }

            return active;
        }

        void RefreshContracts(int organizationId)
        {
            lock (_contractLock)
                _activeSignatures.Remove(organizationId);
            RefreshContractsIfChanged(organizationId);
        }

        void RefreshContractsIfChanged(int organizationId)
        {
            string signature = string.Join(",", ActiveContracts(organizationId, DateTime.UtcNow).Select(c => c.Slot + ":" + c.ItemLowId + ":" + c.Quality));
            lock (_contractLock)
            {
                if (_activeSignatures.TryGetValue(organizationId, out string? previous) && previous == signature)
                    return;
                _activeSignatures[organizationId] = signature;
            }

            foreach (Player member in OnlineMembers(organizationId))
                Dispatch(member, () => ApplyContracts(member));
        }

        /// <summary>On the player's tick: their organization's active advantages as a stat layer, and their client told the changes.</summary>
        void ApplyContracts(Player player)
        {
            DateTime now = DateTime.UtcNow;
            int organizationId = player.Organization?.Id ?? 0;
            bool eligible = IsEligibleForContracts(player, organizationId, now);
            _contractEligible.AddOrUpdate(player, new StrongBox<bool>(eligible));
            IReadOnlyList<LandControlContract> active = eligible ? ActiveContracts(organizationId, now) : [];
            player.SetLandControlContracts(active.Select(c => _items.CreateTemplate(c.ItemLowId, c.ItemHighId, c.Quality)).ToArray());
            if (player.Session is not { } session || player.Playfield is not PlayfieldInstance playfield)
                return;
            HashSet<(int, int, int)> sent = _sentContracts.GetValue(player, _ => []);
            var wanted = active.Select(c => (c.ItemLowId, c.ItemHighId, c.Quality)).ToHashSet();
            foreach ((int low, int high, int quality) in sent.Except(wanted).ToArray())
            {
                session.Send(Advantage(player, playfield, low, high, quality, active: false));
                sent.Remove((low, high, quality));
            }

            foreach ((int low, int high, int quality) in wanted.Except(sent).ToArray())
            {
                session.Send(Advantage(player, playfield, low, high, quality, active: true));
                sent.Add((low, high, quality));
            }
        }

        /// <summary>Whether each player was last given its organization's contracts (a new member waits out the activation delay).</summary>
        readonly ConditionalWeakTable<Player, StrongBox<bool>> _contractEligible = new();

        /// <summary>
        /// A member gets the organization's contracts once they have been in it for <see cref="LandControlRules.ContractActivation"/>
        /// (AO-Universe: joining an organization with contracts gives the advantages within about 2 hours). A member whose
        /// join this instance does not know (not cached) is taken as eligible.
        /// </summary>
        bool IsEligibleForContracts(Player player, int organizationId, DateTime nowUtc)
            => organizationId > 0
                && (!_organizations.TryGetJoinedAt(organizationId, player.Identity.Instance, out DateTime joined)
                    || joined + Rules.ContractActivation <= nowUtc);

        /// <summary>Every online member whose waiting period ended (or began) since their contracts were last applied gets them again. Off the tick.</summary>
        void RefreshContractEligibility()
        {
            DateTime now = DateTime.UtcNow;
            foreach (Player player in _playfields.Value.SnapshotPlayers())
            {
                int organizationId = player.Organization?.Id ?? 0;
                if (organizationId <= 0 || player.Session == null || ContractsOf(organizationId).Count == 0)
                    continue;
                bool eligible = IsEligibleForContracts(player, organizationId, now);
                if (_contractEligible.TryGetValue(player, out StrongBox<bool>? last) && last.Value == eligible)
                    continue;
                Dispatch(player, () => ApplyContracts(player));
            }
        }

        /// <summary>A new playfield's client holds no advantages: everything is sent again.</summary>
        void ResetSentContracts(Player player) => _sentContracts.AddOrUpdate(player, []);

        // ------------------------------------------------------------------------------------------------ the container

        /// <summary>OrgClient Contract (3), "/org contract": the organization's contract container opens with what is installed.</summary>
        public void OpenContracts(Player player)
        {
            if (!Enabled || player.Session is not { } session || player.Playfield is not PlayfieldInstance playfield)
                return;
            int organizationId = player.Organization?.Id ?? 0;
            if (organizationId <= 0)
            {
                SendText(player, "You're not in an organization.");
                return;
            }

            session.Send(ContractList(player, playfield, organizationId, ContractsOf(organizationId).Where(c => !c.Pending), open: true));
            IReadOnlyList<LandControlContract> active = ActiveContracts(organizationId, DateTime.UtcNow);
            int installed = ContractsOf(organizationId).Count(c => !c.Pending);
            SendText(player, string.Format(CultureInfo.InvariantCulture,
                "{0} of {1} installed advantages are active. Your organization's controllers allow {2} advantages of {3} combined quality.",
                active.Count, installed, Rules.ContractsPerController * SitesOf(organizationId).Count(s => s.IsPlanted),
                Rules.ContractQualityPerControllerQuality * SitesOf(organizationId).Where(s => s.IsPlanted).Sum(s => s.ControllerQuality)));
        }

        /// <summary>Whether <paramref name="item"/> is a universal advantage: its use is level-scaled modifiers only (RDB DynelType 51031).</summary>
        static bool IsContractItem(Item item)
            => item.Definition.SpellList.TryGetValue(EventType.OnUse, out List<ItemSpell>? spells) && spells.Count > 0
                && spells.All(s => s.Is(FunctionType.ScalingModify));

        /// <summary>
        /// ClientContainerAddItem onto the organization's contract container (0xDEAA): the leader installs an advantage. The
        /// slot is reserved first, then the item is retired in the leader's lane, then the contract is confirmed behind it.
        /// On the tick. True when the request was this service's (whatever its outcome).
        /// </summary>
        public bool InstallContract(Player player, Identity container, Identity source)
        {
            if (container.Type != IdentityType.Organization)
                return false;
            if (!Enabled || player.Session == null || player.IsDead || player.IsPersistenceQuarantined)
                return true;
            int organizationId = player.Organization?.Id ?? 0;
            if (organizationId <= 0 || container.Instance != organizationId
                || !_organizations.TryGetStanding(organizationId, player.Identity.Instance, out _, out _, out bool leader) || !leader)
            {
                SendText(player, "Only your organization's leader can install advantages.");
                return true;
            }

            if (source.Type != IdentityType.Inventory || !player.Inventory.IsHydrated
                || !player.Inventory.Inventory.Content.TryGetValue(source.Instance, out Item? item)
                || item.StackCount != 1 || item.Locked || item.InstanceId <= 0 || _trades.TryGetSession(player, out _))
            {
                SendText(player, "The advantage must be in your inventory (one item, not a stack).");
                return true;
            }

            if (!IsContractItem(item))
            {
                ClientFeedbackItemNotAdded(player);
                return true;
            }

            if (!BeginWork(player))
                return true;
            int instanceId = item.InstanceId, low = item.LowId, high = item.HighId, quality = item.Quality;
            string family = FamilyOf(low);
            Queue((-1, organizationId), () =>
            {
                ContractReserveResult reserved;
                try
                {
                    reserved = _store.ReserveContract(organizationId, player.Identity.Instance, low, high, quality, family, FamilyOf);
                }
                catch
                {
                    EndWork(player);
                    throw;
                }

                if (reserved.Status != ContractReserveStatus.Reserved)
                {
                    EndWork(player);
                    Dispatch(player, () => SendText(player, reserved.Status switch
                    {
                        ContractReserveStatus.AlreadyInstalled => "Your organization already has this advantage installed.",
                        ContractReserveStatus.Full => "Your organization's contract container is full.",
                        _ => "Only your organization's leader can install advantages.",
                    }));
                    return;
                }

                int slot = reserved.Slot;
                DispatchOrElse(player, () => TakeContractItem(player, organizationId, slot, source, instanceId),
                    () => Queue((-1, organizationId), () =>
                    {
                        try
                        {
                            _store.AbandonContract(organizationId, slot);
                        }
                        finally
                        {
                            EndWork(player);
                        }
                    }), TickStepTimeout);
            });
            return true;
        }

        void TakeContractItem(Player player, int organizationId, int slot, Identity source, int instanceId)
        {
            Container page = player.Inventory.Inventory;
            bool committed = false;
            if (!player.IsPersistenceQuarantined && player.Session != null && player.Organization?.Id == organizationId
                && !_trades.TryGetSession(player, out _)
                && page.Content.TryGetValue(source.Instance, out Item? item) && item.InstanceId == instanceId && !item.Locked
                && item.StackCount == 1)
            {
                var graveyard = new Identity { Type = IdentityType.None, Instance = player.Identity.Instance };
                committed = _inventory.TryCommit(player,
                    [new InventoryRowChange(item, graveyard, item.InstanceId, item.StackCount, Retired: true)],
                    () => page.Content.TryGetValue(source.Instance, out Item? current) && ReferenceEquals(current, item)
                        && item.InstanceId == instanceId && !item.Locked && item.StackCount == 1,
                    () =>
                    {
                        page.Content.Remove(source.Instance);
                        player.Session?.Send(new CharacterActionMessage
                        {
                            Identity = player.Identity, Action = CharacterActionType.DeleteItem, Target = source
                        });
                    });
            }

            if (!committed)
            {
                Queue((-1, organizationId), () =>
                {
                    try
                    {
                        _store.AbandonContract(organizationId, slot);
                    }
                    finally
                    {
                        EndWork(player);
                    }
                });
                ClientFeedbackItemNotAdded(player);
                return;
            }

            // Behind the retire in the same lane: the contract never counts while its item is still stored.
            _flush.Enqueue(player, () =>
            {
                bool confirmed;
                try
                {
                    confirmed = _store.ConfirmContract(organizationId, slot);
                }
                finally
                {
                    EndWork(player);
                }

                _logger.Info(string.Format(CultureInfo.InvariantCulture, "Land control contract installed org={0} slot={1} confirmed={2} character={3}",
                    organizationId, slot, confirmed, player.Identity.Instance));
                ReloadContracts();
                Dispatch(player, () =>
                {
                    if (player.Playfield is PlayfieldInstance playfield)
                        player.Session?.Send(ContractList(player, playfield, organizationId, ContractsOf(organizationId).Where(c => !c.Pending), open: true));
                    SendText(player, string.Format(CultureInfo.InvariantCulture,
                        "The advantage is installed. It takes effect in {0} minutes, while your organization's controllers allow it.",
                        Rules.ContractActivationMinutes));
                });
            });
        }

        /// <summary>
        /// The leader takes an installed advantage out of the contract container (ClientMoveItemToInventory from the
        /// container's slot, Identity(Contract, slot)). Only the leader may (LDB 100/73 "Only organization leaders can
        /// remove items from the contract."). The contract's row goes first, under the organization's lock; then the item
        /// is handed over on the leader's tick, or, when that step can not run, the row is put back. A crash between can
        /// lose the advantage, never copy it. On the tick. True when the request was this service's.
        /// </summary>
        public bool RemoveContract(Player player, Identity source, int slot)
        {
            if (source.Type != IdentityType.Contract && source.Type != IdentityType.Organization)
                return false;
            int containerSlot = source.Type == IdentityType.Contract ? source.Instance : slot;
            if (!Enabled || player.Session == null || player.IsDead || player.IsPersistenceQuarantined)
                return true;
            int organizationId = player.Organization?.Id ?? 0;
            if (organizationId <= 0 || !_organizations.TryGetStanding(organizationId, player.Identity.Instance, out _, out _, out bool leader) || !leader)
            {
                SendText(player, "Only organization leaders can remove items from the contract.");
                return true;
            }

            if (!player.Inventory.IsHydrated || !player.Inventory.HasFreeInventorySlots(1) || _trades.TryGetSession(player, out _))
            {
                SendText(player, "You need a free inventory slot to take an advantage out of the contract.");
                return true;
            }

            if (!BeginWork(player))
                return true;
            int characterId = player.Identity.Instance;
            Queue((-1, organizationId), () =>
            {
                LandControlContract? removed;
                try
                {
                    removed = _store.RemoveContract(organizationId, containerSlot, characterId);
                }
                catch
                {
                    EndWork(player);
                    throw;
                }

                if (removed == null)
                {
                    EndWork(player);
                    Dispatch(player, () => SendText(player, "There is no advantage in that slot of the contract."));
                    return;
                }

                ReloadContracts();
                DispatchOrElse(player, () => HandOverContract(player, removed), () => Queue((-1, organizationId), () =>
                {
                    try
                    {
                        _store.RestoreContract(removed);
                        ReloadContracts();
                    }
                    finally
                    {
                        EndWork(player);
                    }
                }), TickStepTimeout);
            });
            return true;
        }

        /// <summary>
        /// On the leader's tick, the contract's row gone: its advantage item goes into a free inventory slot (written by the
        /// leader's write-behind lane, as any new item), or the row comes back when no slot is free any more.
        /// </summary>
        void HandOverContract(Player player, LandControlContract contract)
        {
            try
            {
                Item item = _items.CreateWithNewInstance(contract.ItemLowId, contract.ItemHighId, contract.Quality, ItemSource.Other);
                Container page = null!;
                int placed = 0;
                // EXPLOIT guard: a player being handed to another zone server is already saved; an item put here is lost.
                if (player.IsPersistenceQuarantined || player.Session is not { IsTransferring: false } || !player.Inventory.IsHydrated || !player.Inventory.TryPlace(item, out page, out placed))
                {
                    Queue((-1, contract.OrganizationId), () =>
                    {
                        _store.RestoreContract(contract);
                        ReloadContracts();
                    });
                    SendText(player, "You need a free inventory slot to take an advantage out of the contract.");
                    return;
                }

                player.Inventory.MarkDirty(item, page, placed);
                _flush.NotifyDirty(player);
                if (ReferenceEquals(page, player.Inventory.Overflow))
                {
                    // A full inventory (filled since the request): it waits in overflow, as any granted item does.
                    OverflowGrants.Send(player, item);
                    OverflowGrants.Trim(player, 1, "land control contract");
                }
                else
                {
                    player.Session?.Send(new AddTemplateMessage
                    {
                        Identity = player.Identity, HighId = item.HighId, LowId = item.LowId, Quality = item.Quality, Count = item.StackCount
                    });
                }
                _logger.Info(string.Format(CultureInfo.InvariantCulture, "Land control contract removed org={0} slot={1} item={2} character={3}",
                    contract.OrganizationId, contract.Slot, contract.ItemLowId, player.Identity.Instance));
                if (player.Playfield is PlayfieldInstance playfield)
                    player.Session?.Send(ContractList(player, playfield, contract.OrganizationId,
                        ContractsOf(contract.OrganizationId).Where(c => !c.Pending), open: true));
            }
            finally
            {
                EndWork(player);
            }
        }

        static void ClientFeedbackItemNotAdded(Player player)
            => Helpers.ClientFeedback.Send(player, "Feedback_ItWasNotPossibleToAddItemToContract");

        // ------------------------------------------------------------------------------------------------ wire

        /// <summary>
        /// OrgServer 1: the contract container's contents (Gamecode.dll 0x10126b69 / activate 0x10126d2e): the common
        /// header with the container (0xDEAA, organization) as its second identity, a 0x3F1-counted list of
        /// {int slot, short flags, short, Identity, ACGItem}, then a byte the client passes to the window (1 opens it).
        /// LostEden.Protocol 0.5.3 writes no trailing byte, so the body is written here.
        /// </summary>
        static byte[] ContractList(Player recipient, PlayfieldInstance playfield, int organizationId, IEnumerable<LandControlContract> contracts, bool open)
        {
            LandControlContract[] list = contracts.OrderBy(c => c.Slot).ToArray();
            var body = new byte[1 + 8 + 8 + 4 + list.Length * (4 + 2 + 2 + 8 + 16) + 1];
            Span<byte> span = body;
            int at = WriteHeader(span, OrgServerContractList, organizationId);
            BinaryPrimitives.WriteInt32BigEndian(span[at..], (list.Length + 1) * 0x3F1);
            at += 4;
            foreach (LandControlContract contract in list)
            {
                BinaryPrimitives.WriteInt32BigEndian(span[at..], contract.Slot);
                BinaryPrimitives.WriteInt16BigEndian(span[(at + 4)..], 0);
                BinaryPrimitives.WriteInt16BigEndian(span[(at + 6)..], 1);
                BinaryPrimitives.WriteInt32BigEndian(span[(at + 8)..], 0);
                BinaryPrimitives.WriteInt32BigEndian(span[(at + 12)..], 0);
                BinaryPrimitives.WriteInt32BigEndian(span[(at + 16)..], contract.ItemLowId);
                BinaryPrimitives.WriteInt32BigEndian(span[(at + 20)..], contract.ItemHighId);
                BinaryPrimitives.WriteInt32BigEndian(span[(at + 24)..], contract.Quality);
                BinaryPrimitives.WriteInt32BigEndian(span[(at + 28)..], 0);
                at += 32;
            }

            span[at] = open ? (byte)1 : (byte)0;
            return Encode(recipient, playfield, body);
        }

        /// <summary>
        /// OrgServer 6: one advantage on or off for the recipient's own character (int QL, int low, int high, byte on;
        /// Gamecode.dll 10126f5a applies the item's effects locally when the byte is set and removes them when it is clear).
        /// </summary>
        static byte[] Advantage(Player recipient, PlayfieldInstance playfield, int low, int high, int quality, bool active)
        {
            var body = new byte[1 + 8 + 8 + 12 + 1];
            Span<byte> span = body;
            int at = WriteHeader(span, OrgServerAdvantage, recipient.Organization?.Id ?? 0);
            BinaryPrimitives.WriteInt32BigEndian(span[at..], quality);
            BinaryPrimitives.WriteInt32BigEndian(span[(at + 4)..], low);
            BinaryPrimitives.WriteInt32BigEndian(span[(at + 8)..], high);
            span[at + 12] = active ? (byte)1 : (byte)0;
            return Encode(recipient, playfield, body);
        }

        static int WriteHeader(Span<byte> span, byte subtype, int organizationId)
        {
            span[0] = subtype;
            BinaryPrimitives.WriteInt32BigEndian(span[1..], 0);
            BinaryPrimitives.WriteInt32BigEndian(span[5..], 0);
            BinaryPrimitives.WriteInt32BigEndian(span[9..], (int)IdentityType.Organization);
            BinaryPrimitives.WriteInt32BigEndian(span[13..], organizationId);
            return 17;
        }

        static byte[] Encode(Player recipient, PlayfieldInstance playfield, byte[] body)
        {
            byte[] packet = ModuleRawMessage.Encode((int)N3MessageType.OrgServer, recipient.Identity, playfield.ClientPlayfieldId,
                recipient.Identity.Instance, body);
            // Retail OrgServer packets carry 0 in the N3 header byte (capture 20260623-084448).
            packet[ModuleRawMessage.N3HeaderLength - 1] = 0;
            return packet;
        }
    }
}
