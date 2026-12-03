namespace ZoneEngine_New.Core.Teams
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;

    using AORebirth.World.Contracts.V1;

    using LostEden.Protocol.Messages.N3Messages;

    using ZoneEngine_New.Core.Entities;

    /// <summary>
    /// Open Teams for an updated client (OpenTeamActionMessage): the board, listing and unlisting, joining and the
    /// leader's answers. World keeps the board and every rule but one: the level range, which is GameData's and this
    /// instance's. A join (and a leader's accept) goes to World unconfirmed; World answers with the joiner's and the
    /// members' levels at the listing's version, this instance holds the joiner to every member's range, and only then
    /// confirms at that version. The client's own range mark only filters what it shows.
    /// </summary>
    public sealed partial class TeamService
    {
        static readonly TimeSpan OpenQueryInterval = TimeSpan.FromSeconds(1);
        static readonly TimeSpan OpenActionInterval = TimeSpan.FromMilliseconds(250);

        readonly Dictionary<int, DateTime> _openQueriedAt = new();
        readonly Dictionary<int, DateTime> _openActedAt = new();
        // A solo player's own listing as World last told this instance (a team's rides in its mirror).
        readonly Dictionary<int, OpenListingState> _soloOpen = new();
        // The listing each local player was last sent, so an update that changes nothing in it sends nothing.
        readonly Dictionary<int, (bool Open, int Mode, int Leader, string Note)> _openSent = new();

        /// <summary>An Open Teams action from the player's client, on its playfield tick.</summary>
        public void HandleOpenTeam(Player player, OpenTeamActionMessage message)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(message);
            lock (_sync)
            {
                if (!IsActive(player) || !player.SpeaksExtendedMessages) return;
                int id = player.Identity.Instance;
                DateTime now = _utcNow();
                Dictionary<int, DateTime> stamps = message.Action == OpenTeamAction.Query ? _openQueriedAt : _openActedAt;
                TimeSpan interval = message.Action == OpenTeamAction.Query ? OpenQueryInterval : OpenActionInterval;
                if (stamps.TryGetValue(id, out DateTime last) && now - last < interval) return;
                stamps[id] = now;
                if (_world == null)
                {
                    SendOpenResult(player, message.Action, OpenTeamResult.Unavailable);
                    return;
                }

                switch (message.Action)
                {
                    case OpenTeamAction.Query:
                        OpenCall(player, message.Action, new TeamCommand { Op = TeamOp.TeamBoardList, Actor = id });
                        break;
                    case OpenTeamAction.Open:
                        if (message.Mode is not (OpenTeamJoinMode.Instant or OpenTeamJoinMode.Ask))
                        {
                            SendOpenResult(player, message.Action, OpenTeamResult.Unavailable);
                            return;
                        }

                        OpenCall(player, message.Action, new TeamCommand
                        {
                            Op = TeamOp.TeamBoardOpen, Actor = id, OpenMode = (int)message.Mode, OpenNote = message.Note ?? string.Empty
                        });
                        break;
                    case OpenTeamAction.Close:
                        OpenCall(player, message.Action, new TeamCommand { Op = TeamOp.TeamBoardClose, Actor = id });
                        break;
                    case OpenTeamAction.Join:
                        OpenCall(player, message.Action, new TeamCommand
                        {
                            Op = TeamOp.TeamBoardJoin, Actor = id, Listing = message.Listing, Version = (uint)message.Version
                        });
                        break;
                    case OpenTeamAction.Accept:
                    case OpenTeamAction.Decline:
                        if (message.Target <= 0) return;
                        OpenCall(player, message.Action, new TeamCommand
                        {
                            Op = TeamOp.TeamBoardAnswer, Actor = id, Target = message.Target, Accept = message.Action == OpenTeamAction.Accept
                        });
                        break;
                }
            }
        }

        /// <summary>
        /// Sends an Open Teams command for <paramref name="player"/> and answers the client. A reply carrying a range
        /// (an unconfirmed join or accept) is checked here and, inside every member's range, sent again confirmed at the
        /// version World named.
        /// </summary>
        void OpenCall(Player player, OpenTeamAction action, TeamCommand command)
        {
            _ = Task.Run(async () =>
            {
                TeamCommandReply? reply = await CallWorld(command).ConfigureAwait(false);
                lock (_sync)
                {
                    if (!IsActive(player)) return;
                    if (reply == null)
                    {
                        SendOpenResult(player, action, OpenTeamResult.Unavailable);
                        return;
                    }

                    if (reply.Range != null)
                    {
                        TeamCommand? confirmed = ConfirmRange(command, reply.Range, out OpenTeamResult refusal);
                        if (confirmed == null)
                        {
                            string? name = action == OpenTeamAction.Accept ? reply.Range.Target?.Name : null;
                            SendOpenResult(player, action, refusal, 0, name);
                            return;
                        }

                        OpenCall(player, action, confirmed);
                        return;
                    }

                    if (command.Op == TeamOp.TeamBoardList)
                    {
                        SendBoard(player, reply);
                        return;
                    }

                    if (command.Op is TeamOp.TeamBoardOpen or TeamOp.TeamBoardClose && reply.Ok
                        && !_membership.ContainsKey(player.Identity.Instance))
                    {
                        if (reply.Open != null) _soloOpen[player.Identity.Instance] = reply.Open;
                        else _soloOpen.Remove(player.Identity.Instance);
                        SendOpenState(player);
                    }

                    // A refusal World gives as text only (an actor it does not hold, a bad mode) is no Open Teams result.
                    OpenTeamResult result = !reply.Ok && reply.OpenResult == 0 ? OpenTeamResult.Unavailable : (OpenTeamResult)reply.OpenResult;
                    SendOpenResult(player, action, result, reply.OpenSeconds, reply.OpenName);
                }
            });
        }

        /// <summary>
        /// The confirmed command for a join or accept World answered with a range, or null with the refusal: the joiner
        /// outside a member's range, or a range answer to a command already confirmed (which World never sends).
        /// </summary>
        internal TeamCommand? ConfirmRange(TeamCommand command, RangeCheck range, out OpenTeamResult refusal)
        {
            refusal = OpenTeamResult.Unavailable;
            if (command.ConfirmedRange || range.Target == null) return null;
            if (!InRange(range.Members.Select(m => m.Level), range.Target.Level))
            {
                refusal = OpenTeamResult.OutOfRange;
                return null;
            }

            TeamCommand confirmed = command.Clone();
            confirmed.ConfirmedRange = true;
            confirmed.Version = range.Version;
            return confirmed;
        }

        /// <summary>
        /// Whether a joiner of <paramref name="joinerLevel"/> is inside every member's team range (the invite rule,
        /// <see cref="FindLevelConflict"/>). A member whose level is not known holds no one out; an unknown joiner level
        /// is out of range.
        /// </summary>
        internal bool InRange(IEnumerable<int> memberLevels, int joinerLevel)
        {
            if (joinerLevel is < 1 or > 220) return false;
            foreach (int level in memberLevels)
            {
                if (level is < 1 or > 220) continue;
                if (_eligibility.IsTooHighForMember(level, joinerLevel) || _eligibility.IsTooLowForMember(level, joinerLevel))
                    return false;
            }

            return true;
        }

        /// <summary>The board World sent, marked in or out of the viewer's range, in parts. Caller holds _sync.</summary>
        void SendBoard(Player viewer, TeamCommandReply reply)
        {
            int level = TryLevel(viewer, out int known) ? known : 0;
            var listings = new List<OpenTeamListing>(reply.Listings.Count);
            foreach (OpenListing row in reply.Listings)
            {
                int flags = (row.Mode == (int)OpenTeamJoinMode.Ask ? OpenTeamListing.AskFlag : 0)
                    | (row.Raid ? OpenTeamListing.RaidFlag : 0)
                    | (level > 0 && InRange(row.Levels, level) ? OpenTeamListing.InRangeFlag : 0);
                var members = new OpenTeamMember[Math.Min(row.Members.Count, OpenTeamListMessage.MaxMembersShown)];
                for (int i = 0; i < members.Length; i++)
                {
                    OpenListingMember member = row.Members[i];
                    PlayerCard card = member.Card ?? new PlayerCard();
                    members[i] = new OpenTeamMember(card.CharacterId, card.Name, card.Level, card.Profession, card.Side, member.Playfield);
                }

                listings.Add(new OpenTeamListing(row.Listing, unchecked((int)row.Version), row.Leader, flags, row.MemberCount, row.Note, members));
            }

            int parts = Math.Max(1, (listings.Count + OpenTeamListMessage.MaxListingsPerPart - 1) / OpenTeamListMessage.MaxListingsPerPart);
            for (int part = 0; part < parts; part++)
            {
                Send(viewer, new OpenTeamListMessage
                {
                    Identity = viewer.Identity,
                    Flags = (part == 0 ? OpenTeamListMessage.FirstPartFlag : 0) | (part == parts - 1 ? OpenTeamListMessage.LastPartFlag : 0),
                    Listings = listings.Skip(part * OpenTeamListMessage.MaxListingsPerPart).Take(OpenTeamListMessage.MaxListingsPerPart).ToList()
                });
            }
        }

        /// <summary>The client's hello: it is told its own listing (closed when there is none).</summary>
        public void SendOpenStateOnHello(Player player)
        {
            ArgumentNullException.ThrowIfNull(player);
            lock (_sync)
            {
                if (!Owns(player)) return;
                _openSent.Remove(player.Identity.Instance);
                SendOpenState(player);
            }
        }

        /// <summary>
        /// Tells the player its own listing: its team's (the mirror's) or, solo, the one World last named. Nothing when
        /// that is what it was last sent. Caller holds _sync.
        /// </summary>
        void SendOpenState(Player player)
        {
            if (!player.SpeaksExtendedMessages) return;
            int id = player.Identity.Instance;
            (bool Open, int Mode, int Leader, string Note) state = (false, 0, 0, string.Empty);
            if (_membership.TryGetValue(id, out Team? team))
            {
                if (team.Open != null) state = (true, team.Open.Mode, team.Leader, team.Open.Note);
            }
            else if (_soloOpen.TryGetValue(id, out OpenListingState? solo))
                state = (true, solo.Mode, id, solo.Note);

            if (_openSent.TryGetValue(id, out var sent) && sent == state) return;
            _openSent[id] = state;
            Send(player, new OpenTeamStateMessage
            {
                Identity = player.Identity,
                Open = state.Open,
                Mode = (OpenTeamJoinMode)state.Mode,
                Leader = state.Leader,
                Note = state.Note
            });
        }

        void SendOpenResult(Player player, OpenTeamAction action, OpenTeamResult result, int value = 0, string? name = null)
        {
            if (!player.SpeaksExtendedMessages) return;
            Send(player, new OpenTeamResultMessage
            {
                Identity = player.Identity, Action = action, Result = result, Value = value, Name = name ?? string.Empty
            });
        }

        // ------------------------------------------------------------------------------------------------ World pushes

        void OnOpenJoinRequest(OpenJoinRequest request)
        {
            lock (_sync)
            {
                if (!_players.TryGetValue(request.Leader, out Player? leader) || !IsActive(leader) || !leader.SpeaksExtendedMessages
                    || request.Requester == null)
                    return;
                PlayerCard card = request.Requester;
                Send(leader, new OpenTeamJoinRequestMessage
                {
                    Identity = leader.Identity,
                    Requester = card.CharacterId,
                    Name = card.Name,
                    Level = card.Level,
                    Profession = card.Profession,
                    Side = card.Side,
                    Seconds = request.Seconds
                });
            }
        }

        void OnOpenNotice(OpenNotice notice)
        {
            lock (_sync)
            {
                if (!_players.TryGetValue(notice.Character, out Player? player) || !IsActive(player)) return;
                SendOpenResult(player, (OpenTeamAction)notice.Action, (OpenTeamResult)notice.Result, 0, notice.Name);
            }
        }

        void OnOpenState(OpenStateChanged changed)
        {
            lock (_sync)
            {
                if (!_players.TryGetValue(changed.Character, out Player? player) || !Owns(player)) return;
                if (changed.Open != null) _soloOpen[changed.Character] = changed.Open;
                else _soloOpen.Remove(changed.Character);
                SendOpenState(player);
            }
        }

        /// <summary>A local player's Open Teams tracking ends (logout, zoning away). Caller holds _sync.</summary>
        void ForgetOpen(int id)
        {
            _openQueriedAt.Remove(id);
            _openActedAt.Remove(id);
            _soloOpen.Remove(id);
            _openSent.Remove(id);
        }
    }
}
