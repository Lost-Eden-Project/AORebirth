namespace WorldEngine.Teams
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;

    using AORebirth.World.Contracts.V1;

    using Microsoft.Extensions.Logging;

    using WorldEngine.State;

    /// <summary>
    /// Open Teams: a board of solo players and teams anyone may join without an invite. A solo player or a team's leader
    /// lists it (TEAM_BOARD_OPEN) and takes it down (TEAM_BOARD_CLOSE); a joiner is put in at once (instant) or the leader is asked
    /// first (ask). A solo listing becomes a team on its first joiner, the lister its leader. Every join is held to
    /// the joiner being inside each member's team level range: the zone checks that against GameData on the range this
    /// registry hands back, then confirms at the version it checked. Griefing: a kicked player is kept out of every
    /// listing the kicking leader is in; a player kicked soon after joining through the board takes a strike, and
    /// enough strikes suspend their board joins; joins and requests have a cooldown; a declined request keeps the
    /// requester from asking that leader again for a while. All of it is in memory: a World restart forgets it.
    /// </summary>
    public sealed partial class TeamRegistry
    {
        // OpenTeamResult (LostEden.Protocol.Extensions): the values the zone hands the client unchanged.
        static class OpenResult
        {
            public const int Done = 0;
            public const int Unavailable = 1;
            public const int NotLeader = 2;
            public const int InTeam = 3;
            public const int Gone = 4;
            public const int Full = 5;
            public const int Changed = 6;
            public const int Blocked = 8;
            public const int Suspended = 9;
            public const int Cooldown = 10;
            public const int Requested = 11;
            public const int Declined = 12;
            public const int RequestPending = 13;
            public const int Expired = 14;
        }

        // OpenTeamAction.Join: the action an OpenNotice about a join or a request answers.
        const int OpenJoinAction = 4;

        const int OpenInstantMode = 0;
        const int OpenAskMode = 1;
        internal const int OpenNoteMaxLength = 80;
        const int OpenMembersShown = 12;
        const int OpenListingsSent = 200;

        /// <summary>A joiner kicked within this long of joining through the board takes a strike.</summary>
        public static readonly TimeSpan OpenJoinProbation = TimeSpan.FromMinutes(10);

        /// <summary>A kicked player stays out of every listing the kicking leader is in for this long.</summary>
        public static readonly TimeSpan OpenKickBlock = TimeSpan.FromHours(6);

        /// <summary>A declined requester cannot ask that leader again for this long.</summary>
        public static readonly TimeSpan OpenDeclineBlock = TimeSpan.FromMinutes(2);

        /// <summary>This many strikes within <see cref="OpenStrikeWindow"/> suspend a player's board joins.</summary>
        public const int OpenStrikeLimit = 3;

        public static readonly TimeSpan OpenStrikeWindow = TimeSpan.FromHours(1);

        public static readonly TimeSpan OpenSuspension = TimeSpan.FromHours(1);

        /// <summary>Least time between one player's board joins and requests.</summary>
        public static readonly TimeSpan OpenJoinCooldown = TimeSpan.FromSeconds(30);

        /// <summary>How long an ask request waits for the leader.</summary>
        public static readonly TimeSpan OpenRequestLifetime = TimeSpan.FromSeconds(60);

        sealed class Listing(int id)
        {
            public int Id { get; } = id;
            // The team listed; null for a solo listing, whose owner is Solo.
            public Team? Team;
            public int Solo;
            public int Mode;
            public string Note = string.Empty;
            // A solo listing's version (a team's is the team's own).
            public ulong SoloVersion;
        }

        sealed record JoinRequest(int Requester, int ListingId, long ExpiresMs);

        readonly Dictionary<int, Listing> _listings = new();
        readonly Dictionary<int, Listing> _soloListings = new();
        readonly Dictionary<int, JoinRequest> _joinRequests = new();
        // Joiner -> (blocker -> until).
        readonly Dictionary<int, Dictionary<int, long>> _openBlocks = new();
        readonly Dictionary<int, (int TeamId, long AtMs)> _boardJoins = new();
        readonly Dictionary<int, List<long>> _openStrikes = new();
        readonly Dictionary<int, long> _openSuspendedUntil = new();
        readonly Dictionary<int, long> _openReadyAt = new();
        int _nextListingId = 1;

        // ---------------------------------------------------------------------------------------------- commands

        TeamCommandReply OpenListing(WorldState.MemberView actor, int mode, string? note)
        {
            if (mode is not (OpenInstantMode or OpenAskMode)) return Refused("Unknown join mode.");
            int id = actor.CharacterId;
            Listing listing;
            if (_membership.TryGetValue(id, out Team? team))
            {
                if (team.Leader != id) return OpenReply(OpenResult.NotLeader);
                if (team.Listing == null)
                {
                    listing = NewListing();
                    listing.Team = team;
                    team.Listing = listing;
                }
                else listing = team.Listing;
            }
            else if (!_soloListings.TryGetValue(id, out listing!))
            {
                listing = NewListing();
                listing.Solo = id;
                _soloListings[id] = listing;
            }

            listing.Mode = mode;
            listing.Note = CleanNote(note);
            if (listing.Team != null) Publish(listing.Team, new TeamUpdate());
            else listing.SoloVersion = ++_version;
            TeamCommandReply reply = OpenReply(OpenResult.Done);
            reply.Open = StateOf(listing);
            return reply;
        }

        TeamCommandReply CloseListing(WorldState.MemberView actor)
        {
            int id = actor.CharacterId;
            if (_membership.TryGetValue(id, out Team? team))
            {
                if (team.Leader != id) return OpenReply(OpenResult.NotLeader);
                if (team.Listing != null)
                {
                    DropListing(team.Listing);
                    Publish(team, new TeamUpdate());
                }
            }
            else if (_soloListings.TryGetValue(id, out Listing? solo))
                DropListing(solo);

            return OpenReply(OpenResult.Done);
        }

        TeamCommandReply ListOpen(WorldState.MemberView viewer)
        {
            var reply = OpenReply(OpenResult.Done);
            foreach (Listing listing in _listings.Values.OrderByDescending(l => l.Id))
            {
                if (reply.Listings.Count >= OpenListingsSent) break;
                if (!IsJoinable(listing) || IsBlocked(viewer.CharacterId, listing)) continue;
                List<int> members = MembersOf(listing);
                var row = new OpenListing
                {
                    Listing = listing.Id,
                    Version = VersionOf(listing),
                    Leader = LeaderOf(listing),
                    Mode = listing.Mode,
                    Raid = listing.Team?.IsRaid == true,
                    Note = listing.Note,
                    MemberCount = members.Count
                };
                foreach (int id in members)
                {
                    WorldState.MemberView? member = _state.View(id);
                    row.Levels.Add(member?.Card?.Level ?? 0);
                    if (row.Members.Count < OpenMembersShown)
                        row.Members.Add(new OpenListingMember
                        {
                            Card = member?.Card ?? new PlayerCard { CharacterId = id },
                            Playfield = member?.PlayfieldId ?? 0
                        });
                }

                reply.Listings.Add(row);
            }

            return reply;
        }

        TeamCommandReply OpenJoin(WorldState.MemberView joiner, TeamCommand command)
        {
            int id = joiner.CharacterId;
            if (_membership.ContainsKey(id)) return OpenReply(OpenResult.InTeam);
            if (SecondsLeft(_openSuspendedUntil, id) is int suspended and > 0) return OpenReply(OpenResult.Suspended, suspended);
            if (SecondsLeft(_openReadyAt, id) is int cooldown and > 0) return OpenReply(OpenResult.Cooldown, cooldown);
            if (!_listings.TryGetValue(command.Listing, out Listing? listing) || !IsJoinable(listing) || MembersOf(listing).Contains(id))
                return OpenReply(OpenResult.Gone);
            if (IsBlocked(id, listing)) return OpenReply(OpenResult.Blocked);
            if (!SameVersion(listing, command.Version)) return OpenReply(OpenResult.Changed);
            if (!HasRoom(listing)) return OpenReply(OpenResult.Full);
            if (!command.ConfirmedRange) return RangeReply(joiner.Card, listing);

            string leaderName = _state.View(LeaderOf(listing))?.Card?.Name ?? string.Empty;
            if (listing.Mode == OpenAskMode)
            {
                if (_joinRequests.TryGetValue(id, out JoinRequest? pending) && Now < pending.ExpiresMs)
                    return OpenReply(OpenResult.RequestPending);
                _joinRequests[id] = new JoinRequest(id, listing.Id, Now + (long)OpenRequestLifetime.TotalMilliseconds);
                _openReadyAt[id] = Now + (long)OpenJoinCooldown.TotalMilliseconds;
                SendEvent(LeaderOf(listing), new TeamEvent
                {
                    OpenJoinRequest = new OpenJoinRequest
                    {
                        Leader = LeaderOf(listing), Requester = joiner.Card, Seconds = (int)OpenRequestLifetime.TotalSeconds
                    }
                });
                return OpenReply(OpenResult.Requested, (int)OpenRequestLifetime.TotalSeconds, leaderName);
            }

            if (!JoinListing(listing, id)) return OpenReply(OpenResult.Unavailable);
            _openReadyAt[id] = Now + (long)OpenJoinCooldown.TotalMilliseconds;
            return OpenReply(OpenResult.Done, name: leaderName);
        }

        TeamCommandReply OpenAnswer(WorldState.MemberView leader, TeamCommand command)
        {
            int requester = command.Target;
            if (!_joinRequests.TryGetValue(requester, out JoinRequest? request) || Now >= request.ExpiresMs)
            {
                _joinRequests.Remove(requester);
                return OpenReply(OpenResult.Expired);
            }

            if (!_listings.TryGetValue(request.ListingId, out Listing? listing))
            {
                _joinRequests.Remove(requester);
                Notify(requester, OpenResult.Gone, string.Empty);
                return OpenReply(OpenResult.Gone);
            }

            if (LeaderOf(listing) != leader.CharacterId) return OpenReply(OpenResult.NotLeader);
            WorldState.MemberView? joiner = _state.View(requester);
            string requesterName = joiner?.Card?.Name ?? string.Empty;
            if (!command.Accept)
            {
                _joinRequests.Remove(requester);
                Block(requester, leader.CharacterId, OpenDeclineBlock);
                Notify(requester, OpenResult.Declined, leader.Card?.Name ?? string.Empty);
                return OpenReply(OpenResult.Done, name: requesterName);
            }

            if (joiner == null || joiner.Value.LinkDead || _membership.ContainsKey(requester))
            {
                _joinRequests.Remove(requester);
                return OpenReply(OpenResult.Expired, name: requesterName);
            }

            if (!HasRoom(listing))
            {
                _joinRequests.Remove(requester);
                Notify(requester, OpenResult.Full, leader.Card?.Name ?? string.Empty);
                return OpenReply(OpenResult.Full, name: requesterName);
            }

            if (!command.ConfirmedRange) return RangeReply(joiner.Value.Card, listing);
            if (!SameVersion(listing, command.Version)) return OpenReply(OpenResult.Changed, name: requesterName);
            _joinRequests.Remove(requester);
            if (!JoinListing(listing, requester)) return OpenReply(OpenResult.Unavailable);
            Notify(requester, OpenResult.Done, leader.Card?.Name ?? string.Empty);
            return OpenReply(OpenResult.Done, name: requesterName);
        }

        // ---------------------------------------------------------------------------------------------- hooks

        /// <summary>A leader kicked <paramref name="target"/> out of <paramref name="teamId"/>. Caller holds the lock.</summary>
        void OnKicked(int leader, int target, int teamId)
        {
            Block(target, leader, OpenKickBlock);
            if (!_boardJoins.Remove(target, out var joined) || joined.TeamId != teamId
                || Now - joined.AtMs >= (long)OpenJoinProbation.TotalMilliseconds)
                return;
            if (!_openStrikes.TryGetValue(target, out List<long>? strikes)) _openStrikes[target] = strikes = new List<long>();
            strikes.RemoveAll(at => Now - at >= (long)OpenStrikeWindow.TotalMilliseconds);
            strikes.Add(Now);
            if (strikes.Count < OpenStrikeLimit) return;
            strikes.Clear();
            _openSuspendedUntil[target] = Now + (long)OpenSuspension.TotalMilliseconds;
            _log.LogInformation("Open Teams joins suspended for {Character}", target);
        }

        /// <summary>
        /// The team lost its second-to-last member: the leader left alone keeps the listing as a solo player, anyone
        /// else loses it. Returns the state to tell the last member. Caller holds the lock.
        /// </summary>
        OpenListingState? OnDisbanded(Team team, int last, int leaderBefore)
        {
            if (team.Listing is not Listing listing) return null;
            team.Listing = null;
            listing.Team = null;
            if (last != leaderBefore)
            {
                DropListing(listing);
                return null;
            }

            listing.Solo = last;
            listing.SoloVersion = ++_version;
            _soloListings[last] = listing;
            return StateOf(listing);
        }

        /// <summary>
        /// <paramref name="leader"/>, who was in no team, now leads <paramref name="team"/> (an invite accepted, or the
        /// first joiner of its listing): a solo listing it had becomes the team's, and its own join request ends.
        /// Caller holds the lock.
        /// </summary>
        void OnLeadsNewTeam(int leader, Team team)
        {
            _joinRequests.Remove(leader);
            if (!_soloListings.Remove(leader, out Listing? listing)) return;
            listing.Solo = 0;
            listing.Team = team;
            team.Listing = listing;
        }

        /// <summary>
        /// The character joined a team it does not lead (an invite, a board join, a team adopted after a restart): its
        /// solo listing and its join request end, so no listing of its own can put it in a second team. Caller holds the lock.
        /// </summary>
        void OnJoinedTeam(int id)
        {
            if (_soloListings.TryGetValue(id, out Listing? own)) DropListing(own);
            _joinRequests.Remove(id);
        }

        /// <summary>The character is gone for good (logout, lease end): its solo listing and its requests go. Caller holds the lock.</summary>
        void OnOpenGone(int id)
        {
            if (_soloListings.TryGetValue(id, out Listing? listing)) DropListing(listing);
            _joinRequests.Remove(id);
            _boardJoins.Remove(id);
        }

        /// <summary>Drops lapsed requests and blocks. Caller holds the lock.</summary>
        void SweepOpen()
        {
            foreach (int id in _joinRequests.Where(r => Now >= r.Value.ExpiresMs).Select(r => r.Key).ToList())
                _joinRequests.Remove(id);
            foreach ((int joiner, Dictionary<int, long> blocks) in _openBlocks.ToList())
            {
                foreach (int blocker in blocks.Where(b => Now >= b.Value).Select(b => b.Key).ToList()) blocks.Remove(blocker);
                if (blocks.Count == 0) _openBlocks.Remove(joiner);
            }

            foreach (int id in _openSuspendedUntil.Where(s => Now >= s.Value).Select(s => s.Key).ToList()) _openSuspendedUntil.Remove(id);
            foreach (int id in _openReadyAt.Where(s => Now >= s.Value).Select(s => s.Key).ToList()) _openReadyAt.Remove(id);
            foreach (int id in _boardJoins.Where(j => Now - j.Value.AtMs >= (long)OpenJoinProbation.TotalMilliseconds).Select(j => j.Key).ToList())
                _boardJoins.Remove(id);
        }

        // ---------------------------------------------------------------------------------------------- helpers

        Listing NewListing()
        {
            var listing = new Listing(_nextListingId++);
            _listings[listing.Id] = listing;
            return listing;
        }

        /// <summary>Takes the listing off the board; requests waiting on it end. Caller holds the lock.</summary>
        void DropListing(Listing listing)
        {
            _listings.Remove(listing.Id);
            if (listing.Team != null && ReferenceEquals(listing.Team.Listing, listing)) listing.Team.Listing = null;
            if (listing.Solo > 0 && _soloListings.TryGetValue(listing.Solo, out Listing? solo) && ReferenceEquals(solo, listing))
                _soloListings.Remove(listing.Solo);
            foreach (JoinRequest request in _joinRequests.Values.Where(r => r.ListingId == listing.Id).ToList())
            {
                _joinRequests.Remove(request.Requester);
                Notify(request.Requester, OpenResult.Gone, string.Empty);
            }
        }

        /// <summary>Puts <paramref name="joiner"/> in the listing's team (made now for a solo listing). Caller holds the lock.</summary>
        bool JoinListing(Listing listing, int joiner)
        {
            Team? team = listing.Team;
            if (team == null)
            {
                // A solo listing makes a team only while it is its owner's and the owner is in none: never a second team.
                int owner = listing.Solo;
                if (_membership.ContainsKey(owner) || !_soloListings.TryGetValue(owner, out Listing? current)
                    || !ReferenceEquals(current, listing))
                {
                    DropListing(listing);
                    return false;
                }

                // The owner's solo listing becomes the new team's (OnLeadsNewTeam).
                team = NewTeam(owner);
                if (team == null) return false;
            }

            if (team.IsRaid) team.RaidTeamIndex[joiner] = FirstRaidGroupWithRoom(team);
            team.Members.Add(joiner);
            _membership[joiner] = team;
            CancelInvitations(joiner);
            // The joiner's own listing and requests end: it is in a team it does not lead.
            OnJoinedTeam(joiner);
            _boardJoins[joiner] = (team.Id, Now);
            Publish(team, new TeamUpdate { Joined = joiner });
            _log.LogInformation("Team {Team} joined by {Character} through Open Teams", team.Id, joiner);
            return true;
        }

        /// <summary>A listing shows on the board while its leader is in play, not link-dead, and the team has room.</summary>
        bool IsJoinable(Listing listing)
            => _state.View(LeaderOf(listing)) is { LinkDead: false } && HasRoom(listing)
                && (listing.Team != null || !_membership.ContainsKey(listing.Solo));

        static bool HasRoom(Listing listing)
            => listing.Team is not Team team || (team.IsRaid ? FirstRaidGroupWithRoom(team) >= 0 : !IsFullTeam(team));

        bool IsBlocked(int joiner, Listing listing)
        {
            if (!_openBlocks.TryGetValue(joiner, out Dictionary<int, long>? blocks)) return false;
            foreach (int member in MembersOf(listing))
                if (blocks.TryGetValue(member, out long until) && Now < until)
                    return true;
            return false;
        }

        void Block(int joiner, int blocker, TimeSpan duration)
        {
            if (!_openBlocks.TryGetValue(joiner, out Dictionary<int, long>? blocks)) _openBlocks[joiner] = blocks = new Dictionary<int, long>();
            long until = Now + (long)duration.TotalMilliseconds;
            blocks[blocker] = Math.Max(until, blocks.GetValueOrDefault(blocker));
        }

        static int LeaderOf(Listing listing) => listing.Team?.Leader ?? listing.Solo;

        static ulong VersionOf(Listing listing) => listing.Team?.Version ?? listing.SoloVersion;

        /// <summary>The client carries a version's low 32 bits; those are what a command's version is held to.</summary>
        static bool SameVersion(Listing listing, ulong version) => (uint)VersionOf(listing) == (uint)version;

        /// <summary>The listing's members, the leader first.</summary>
        static List<int> MembersOf(Listing listing)
        {
            if (listing.Team is not Team team) return [listing.Solo];
            var members = new List<int>(team.Members.Count) { team.Leader };
            members.AddRange(team.Members.Where(id => id != team.Leader));
            return members;
        }

        TeamCommandReply RangeReply(PlayerCard target, Listing listing)
        {
            var range = new RangeCheck { Target = target, Version = VersionOf(listing) };
            foreach (int id in MembersOf(listing))
                if (_state.View(id) is { } member)
                    range.Members.Add(member.Card);
            return new TeamCommandReply { Ok = false, Range = range };
        }

        static OpenListingState StateOf(Listing listing) => new() { Mode = listing.Mode, Note = listing.Note };

        int? SecondsLeft(Dictionary<int, long> untilMs, int id)
            => untilMs.TryGetValue(id, out long until) && Now < until ? (int)Math.Ceiling((until - Now) / 1000.0) : null;

        void Notify(int character, int result, string name)
            => SendEvent(character, new TeamEvent
            {
                OpenNotice = new OpenNotice { Character = character, Action = OpenJoinAction, Result = result, Name = name }
            });

        void SendEvent(int characterId, TeamEvent team)
        {
            if (_state.View(characterId) is { } member)
                member.Owner.Send(new WorldToService { Team = team });
        }

        static TeamCommandReply OpenReply(int result, int seconds = 0, string name = "")
            => new()
            {
                Ok = result is OpenResult.Done or OpenResult.Requested,
                OpenResult = result,
                OpenSeconds = seconds,
                OpenName = name ?? string.Empty
            };

        /// <summary>Printable ASCII, trimmed, at most <see cref="OpenNoteMaxLength"/> characters.</summary>
        internal static string CleanNote(string? note)
        {
            if (string.IsNullOrWhiteSpace(note)) return string.Empty;
            var text = new StringBuilder(Math.Min(note.Length, OpenNoteMaxLength));
            foreach (char c in note.Trim())
            {
                if (text.Length >= OpenNoteMaxLength) break;
                text.Append(c is >= ' ' and <= '~' ? c : ' ');
            }

            return text.ToString().Trim();
        }
    }
}
