namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

using AORebirth.World.Contracts.V1;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using WorldEngine;
using WorldEngine.State;
using WorldEngine.Teams;

/// <summary>
/// Open Teams on World (the live server's team path): a solo player or a team leader lists it, anyone joins without
/// an invite, and the leader alone is in charge of the listing, of ask requests and of kicks. A join is never made
/// before the zone confirmed the range World handed back, and kicks keep a griefer out.
/// </summary>
[TestClass]
public sealed class WorldOpenTeamTests
{
    // OpenTeamResult values (LostEden.Protocol.Extensions).
    const int Done = 0, NotLeader = 2, InTeam = 3, Gone = 4, Full = 5, Changed = 6, Blocked = 8, Suspended = 9, Cooldown = 10,
        Requested = 11, Declined = 12, Expired = 14;

    long _now = 1_000_000;

    [TestMethod]
    public void OnlyASoloPlayerOrTheLeaderListsAndUnlists()
    {
        var w = new World(this);
        w.Team(1, 2);

        Assert.AreEqual(NotLeader, w.Open(2).OpenResult, "a member is not the leader");
        Assert.AreEqual(Done, w.Open(1, note: "Temple, need a doc").OpenResult);
        Assert.AreEqual(NotLeader, w.Close(2).OpenResult);
        Assert.AreEqual(1, w.Board(3).Listings.Count);
        Assert.AreEqual(Done, w.Close(1).OpenResult);
        Assert.AreEqual(0, w.Board(3).Listings.Count);

        TeamCommandReply solo = w.Open(4, note: "  lf team\u0007 é  ");
        Assert.AreEqual(Done, solo.OpenResult);
        Assert.AreEqual("lf team", solo.Open.Note.TrimEnd(), "the note is printable ASCII, trimmed");
    }

    [TestMethod]
    public void AJoinIsMadeOnlyAfterTheZoneConfirmedTheRange()
    {
        var w = new World(this, levels: new() { [1] = 70, [2] = 15 });
        w.Open(1);
        OpenListing listing = w.Board(2).Listings.Single();
        Assert.AreEqual(1, listing.Leader);
        CollectionAssert.AreEqual(new[] { 70 }, listing.Levels.ToArray());

        TeamCommandReply unconfirmed = w.Join(2, listing.Listing, listing.Version);

        Assert.IsFalse(unconfirmed.Ok);
        Assert.IsNotNull(unconfirmed.Range, "World hands the levels back to be checked");
        Assert.AreEqual(15, unconfirmed.Range.Target.Level);
        CollectionAssert.AreEqual(new[] { 70 }, unconfirmed.Range.Members.Select(m => m.Level).ToArray());
        Assert.IsFalse(w.InTeam(2), "nothing is joined before the range is confirmed");
        Assert.IsFalse(w.InTeam(1));
    }

    [TestMethod]
    public void TheFirstJoinerMakesTheSoloListerTheLeaderOfANewListedTeam()
    {
        var w = new World(this);
        w.Open(1, note: "inferno");
        OpenListing listing = w.Board(2).Listings.Single();

        Assert.AreEqual(Done, w.JoinConfirmed(2, listing).OpenResult);

        TeamState team = w.LastTeamUpdate()!.Team;
        Assert.AreEqual(1, team.Leader);
        CollectionAssert.AreEqual(new[] { 1, 2 }, team.Members.Select(m => m.CharacterId).ToArray());
        Assert.AreEqual("inferno", team.Open?.Note, "the listing is the team's now");
        OpenListing again = w.Board(3).Listings.Single();
        Assert.AreEqual(listing.Listing, again.Listing, "the same listing, as a team");
        Assert.AreEqual(2, again.MemberCount);
        Assert.AreEqual(1, again.Members[0].Card.CharacterId, "the leader first");
        Assert.AreEqual(InTeam, w.Join(2, again.Listing, again.Version).OpenResult);
    }

    [TestMethod]
    public void AJoinIsHeldToTheListingAsTheJoinerSawIt()
    {
        var w = new World(this);
        w.Open(1);
        OpenListing seen = w.Board(3).Listings.Single();
        w.JoinConfirmed(2, seen);

        Assert.AreEqual(Changed, w.Join(3, seen.Listing, seen.Version).OpenResult);
        Assert.AreEqual(Gone, w.Join(3, 9999, 0).OpenResult);
    }

    [TestMethod]
    public void AFullTeamLeavesTheBoardAndRefusesJoins()
    {
        var w = new World(this);
        for (int id = 2; id <= 6; id++) w.Team(1, id);
        w.Open(1);

        Assert.AreEqual(0, w.Board(7).Listings.Count);
        TeamCommandReply join = w.Join(7, 1, 0);
        Assert.IsTrue(join.OpenResult is Gone or Full, "a full team is not joined: " + join.OpenResult);
        Assert.IsFalse(w.InTeam(7));
    }

    [TestMethod]
    public void AKickedJoinerIsKeptOutOfTheLeadersListings()
    {
        var w = new World(this);
        w.Open(1);
        w.JoinConfirmed(2, w.Board(2).Listings.Single());
        Assert.IsTrue(w.Command(1, TeamOp.TeamKick, target: 2).Ok);
        _now += (long)TeamRegistry.OpenJoinCooldown.TotalMilliseconds;

        Assert.AreEqual(0, w.Board(2).Listings.Count, "the leader's listing is hidden from the kicked player");
        OpenListing listing = w.Board(3).Listings.Single();
        Assert.AreEqual(Blocked, w.Join(2, listing.Listing, listing.Version).OpenResult);

        // Long after, the block has lapsed.
        _now += (long)TeamRegistry.OpenKickBlock.TotalMilliseconds;
        listing = w.Board(2).Listings.Single();
        Assert.IsNotNull(w.Join(2, listing.Listing, listing.Version).Range);
    }

    [TestMethod]
    public void OnlyTheLeaderKicksAJoiner()
    {
        var w = new World(this);
        w.Open(1);
        w.JoinConfirmed(2, w.Board(2).Listings.Single());
        _now += (long)TeamRegistry.OpenJoinCooldown.TotalMilliseconds;
        w.JoinConfirmed(3, w.Board(3).Listings.Single());

        Assert.IsFalse(w.Command(2, TeamOp.TeamKick, target: 3).Ok, "a member who joined earlier cannot kick");
        Assert.IsTrue(w.InTeam(3));
    }

    [TestMethod]
    public void JoinersKickedSoonAfterJoiningAreSuspended()
    {
        var w = new World(this);
        for (int strike = 0; strike < TeamRegistry.OpenStrikeLimit; strike++)
        {
            int leader = 3 + strike;
            w.Open(leader);
            OpenListing listing = w.Board(2).Listings.Single(l => l.Leader == leader);
            Assert.AreEqual(Done, w.JoinConfirmed(2, listing).OpenResult);
            Assert.IsTrue(w.Command(leader, TeamOp.TeamKick, target: 2).Ok);
            _now += (long)TeamRegistry.OpenJoinCooldown.TotalMilliseconds;
        }

        w.Open(1);
        OpenListing other = w.Board(2).Listings.Single(l => l.Leader == 1);
        TeamCommandReply refused = w.Join(2, other.Listing, other.Version);
        Assert.AreEqual(Suspended, refused.OpenResult);
        Assert.IsTrue(refused.OpenSeconds > 0);

        // Normal invites still work.
        Assert.IsTrue(w.Invite(1, 2).Ok);
    }

    [TestMethod]
    public void AKickPastProbationIsNoStrike()
    {
        var w = new World(this);
        for (int strike = 0; strike < TeamRegistry.OpenStrikeLimit; strike++)
        {
            int leader = 3 + strike;
            w.Open(leader);
            w.JoinConfirmed(2, w.Board(2).Listings.Single(l => l.Leader == leader));
            _now += (long)TeamRegistry.OpenJoinProbation.TotalMilliseconds;
            Assert.IsTrue(w.Command(leader, TeamOp.TeamKick, target: 2).Ok);
        }

        w.Open(1);
        OpenListing other = w.Board(2).Listings.Single(l => l.Leader == 1);
        Assert.IsNotNull(w.Join(2, other.Listing, other.Version).Range);
    }

    [TestMethod]
    public void JoinsHaveACooldown()
    {
        var w = new World(this);
        w.Open(1);
        w.Open(3);
        w.JoinConfirmed(2, w.Board(2).Listings.Single(l => l.Leader == 1));
        Assert.IsTrue(w.Command(2, TeamOp.TeamLeave).Ok);

        OpenListing next = w.Board(2).Listings.Single(l => l.Leader == 3);
        TeamCommandReply refused = w.Join(2, next.Listing, next.Version);
        Assert.AreEqual(Cooldown, refused.OpenResult);
        _now += (long)TeamRegistry.OpenJoinCooldown.TotalMilliseconds;
        Assert.IsNotNull(w.Join(2, next.Listing, next.Version).Range);
    }

    [TestMethod]
    public void AnAskListingAsksTheLeaderAndOnlyTheLeaderAnswers()
    {
        var w = new World(this);
        w.Team(1, 3);
        w.Open(1, mode: 1);
        OpenListing listing = w.Board(2).Listings.Single();
        w.Drain();

        TeamCommandReply asked = w.JoinConfirmed(2, listing);
        Assert.AreEqual(Requested, asked.OpenResult);
        Assert.AreEqual((int)TeamRegistry.OpenRequestLifetime.TotalSeconds, asked.OpenSeconds);
        OpenJoinRequest request = w.Events().Select(e => e.OpenJoinRequest).Single(r => r != null);
        Assert.AreEqual((1, 2), (request.Leader, request.Requester.CharacterId));
        Assert.IsFalse(w.InTeam(2), "asking joins nothing");

        Assert.AreEqual(NotLeader, w.Answer(3, 2, accept: true).OpenResult, "a member does not answer");
        TeamCommandReply unconfirmed = w.Answer(1, 2, accept: true);
        Assert.IsNotNull(unconfirmed.Range, "the leader's zone checks the range too");
        Assert.IsFalse(w.InTeam(2));
        Assert.AreEqual(Done, w.Answer(1, 2, accept: true, confirmed: true, version: unconfirmed.Range.Version).OpenResult);
        Assert.IsTrue(w.InTeam(2));
        Assert.AreEqual(Done, w.Events().Select(e => e.OpenNotice).Last(n => n != null).Result, "the requester is told");
    }

    [TestMethod]
    public void ADeclinedRequesterCannotAskThatLeaderAgainAtOnce()
    {
        var w = new World(this);
        w.Open(1, mode: 1);
        OpenListing listing = w.Board(2).Listings.Single();
        w.JoinConfirmed(2, listing);
        w.Drain();

        Assert.AreEqual(Done, w.Answer(1, 2, accept: false).OpenResult);

        Assert.AreEqual(Declined, w.Events().Select(e => e.OpenNotice).Single(n => n != null).Result);
        Assert.AreEqual(Expired, w.Answer(1, 2, accept: true).OpenResult, "the request is spent");
        _now += (long)TeamRegistry.OpenJoinCooldown.TotalMilliseconds;
        Assert.AreEqual(0, w.Board(2).Listings.Count);
        _now += (long)TeamRegistry.OpenDeclineBlock.TotalMilliseconds;
        Assert.AreEqual(1, w.Board(2).Listings.Count);
    }

    [TestMethod]
    public void ALeaderLeftAloneKeepsTheListingAnyoneElseLosesIt()
    {
        var w = new World(this);
        w.Open(1, note: "keep");
        w.JoinConfirmed(2, w.Board(2).Listings.Single());
        w.Drain();

        Assert.IsTrue(w.Command(2, TeamOp.TeamLeave).Ok);
        TeamUpdate disband = w.LastTeamUpdate()!;
        Assert.IsTrue(disband.Disbanded);
        Assert.AreEqual("keep", disband.LastMemberOpen?.Note);
        Assert.AreEqual(1, w.Board(3).Listings.Single().Leader);

        _now += (long)TeamRegistry.OpenJoinCooldown.TotalMilliseconds;
        w.JoinConfirmed(4, w.Board(4).Listings.Single());
        w.Drain();
        Assert.IsTrue(w.Command(1, TeamOp.TeamLeave).Ok, "the leader walks out");
        Assert.IsNull(w.LastTeamUpdate()!.LastMemberOpen, "the member left alone did not list it");
        Assert.AreEqual(0, w.Board(3).Listings.Count);
    }

    [TestMethod]
    public void ALoggedOutSoloListerLeavesTheBoard()
    {
        var w = new World(this);
        w.Open(1);
        Assert.AreEqual(1, w.Board(2).Listings.Count);

        w.Command(1, TeamOp.TeamLogout);

        Assert.AreEqual(0, w.Board(2).Listings.Count);
    }

    [TestMethod]
    public void AnInvitedSoloListerLeavesTheBoardAndIsInOneTeam()
    {
        var w = new World(this);
        w.Open(1);
        w.Team(2, 1);

        Assert.AreEqual(0, w.Board(3).Listings.Count, "the invitee's solo listing ended when it joined a team");
        Assert.AreEqual(Gone, w.Join(3, 1, 0, confirmed: true).OpenResult, "its old listing makes no second team");
        Assert.AreEqual(1, w.TeamsHolding(1));
        Assert.IsFalse(w.InTeam(3));

        // A kick takes the member out of the one team it is in.
        Assert.IsTrue(w.Command(2, TeamOp.TeamKick, target: 1).Ok);
        Assert.AreEqual(0, w.TeamsHolding(1));
    }

    [TestMethod]
    public void ASoloListerWhoInvitesTakesTheListingIntoTheTeam()
    {
        var w = new World(this);
        w.Open(1, note: "inferno");
        w.Team(1, 2);

        OpenListing listing = w.Board(3).Listings.Single();
        Assert.AreEqual(1, listing.Leader);
        Assert.AreEqual(2, listing.MemberCount, "the listing is the team's, not a second solo one");
        CollectionAssert.AreEqual(new[] { 60, 60 }, listing.Levels.ToArray(), "a joiner is held to every member's range");
        Assert.AreEqual(Done, w.JoinConfirmed(3, listing).OpenResult);

        Assert.AreEqual(1, w.TeamsHolding(1), "the lister leads one team");
        Assert.AreEqual(1, w.TeamsHolding(3));
        Assert.AreEqual(3, w.LastTeamUpdate()!.Team.Members.Count);
    }

    [TestMethod]
    public void AnAskRequestToASoloListerWhoJoinedATeamMakesNoSecondTeam()
    {
        var w = new World(this);
        w.Open(1, mode: 1);
        OpenListing listing = w.Board(3).Listings.Single();
        Assert.AreEqual(Requested, w.JoinConfirmed(3, listing).OpenResult);
        w.Team(2, 1);

        TeamCommandReply accept = w.Answer(1, 3, accept: true, confirmed: true, version: listing.Version);

        Assert.AreNotEqual(Done, accept.OpenResult);
        Assert.AreEqual(1, w.TeamsHolding(1));
        Assert.IsFalse(w.InTeam(3));
    }

    sealed class World
    {
        readonly WorldOpenTeamTests _clock;
        readonly WorldState _state;
        readonly ServiceInstance _zone;
        readonly ServiceInstance _chat;
        readonly TeamRegistry _teams;
        readonly List<WorldToService> _sent = new();

        public World(WorldOpenTeamTests clock, Dictionary<int, int>? levels = null)
        {
            _clock = clock;
            var options = new WorldOptions
            {
                ListenAddress = IPAddress.Loopback,
                Port = 7600,
                StatusPort = 0,
                LeaseTtl = TimeSpan.FromSeconds(60),
                LeaseGrace = TimeSpan.FromSeconds(5),
                Heartbeat = TimeSpan.FromSeconds(1),
                HandoffLifetime = TimeSpan.FromSeconds(30),
                Token = string.Empty
            };
            _state = new WorldState(options, NullLogger<WorldState>.Instance, () => _clock._now);
            _chat = Register("chat", ServiceRole.RoleChat, null);
            _zone = Register("zone-a", ServiceRole.RoleZone, new Endpoint { Address = "127.0.0.1", Port = 7501 });
            _clock._now += (long)options.RecoveryWindow.TotalMilliseconds + 1;
            _state.Heartbeat(_chat, new Heartbeat { Ready = true });
            _state.Heartbeat(_zone, new Heartbeat { Ready = true });
            _teams = new TeamRegistry(_state, NullLogger<TeamRegistry>.Instance, () => _clock._now);
            for (int id = 1; id <= 8; id++) LogIn(id, levels?.GetValueOrDefault(id, 60) ?? 60);
            Drain();
        }

        ServiceInstance Register(string name, ServiceRole role, Endpoint? game)
        {
            var instance = new ServiceInstance(name, role, Guid.NewGuid().ToString("N"), _clock._now);
            var register = new Register { Role = role, Instance = name, Build = "build", GameData = "gamedata", Ready = true };
            if (game != null) register.Game = game;
            _state.Register(instance, register);
            _state.AfterRegister();
            return instance;
        }

        void LogIn(int id, int level)
        {
            string account = "account" + id;
            string generation = _state.BeginLogin(account, out string? refused);
            Assert.IsNull(refused, refused);
            SelectCharacterReply selected = _state.SelectCharacter(new SelectCharacterRequest
            {
                Account = account, Generation = generation, CharacterId = id, StoredPlayfield = 4582
            });
            Assert.IsTrue(selected.Accepted, selected.Reason);
            ClaimReply claimed = _state.Claim(_zone, new ClaimRequest { CharacterId = id, Cookie1 = selected.Cookie1, Cookie2 = selected.Cookie2 });
            Assert.IsTrue(claimed.Accepted, claimed.Reason);
            Ack presence = _state.UpdatePresence(_zone, new PresenceUpdate
            {
                CharacterId = id, Token = claimed.Token, Name = "Member" + id, PlayfieldId = 4582, Level = level, Profession = 3
            });
            Assert.IsTrue(presence.Ok, presence.Reason);
        }

        /// <summary>How many of World's teams list <paramref name="id"/> as a member (its snapshot).</summary>
        public int TeamsHolding(int id)
        {
            object snapshot = _teams.Snapshot();
            var teams = (System.Collections.IEnumerable)snapshot.GetType().GetProperty("teams")!.GetValue(snapshot)!;
            int holding = 0;
            foreach (object team in teams)
                if (((List<int>)team.GetType().GetProperty("members")!.GetValue(team)!).Contains(id))
                    holding++;
            return holding;
        }

        public TeamCommandReply Command(int actor, TeamOp op, int target = 0)
            => _teams.Command(_zone, new TeamCommand { Op = op, Actor = actor, Target = target });

        public TeamCommandReply Invite(int inviter, int invitee)
            => _teams.Command(_zone, new TeamCommand { Op = TeamOp.TeamInvite, Actor = inviter, Target = invitee, ConfirmedRange = true });

        /// <summary>An ordinary invited team (confirmed invite, accepted).</summary>
        public void Team(int leader, int member)
        {
            Assert.IsTrue(Invite(leader, member).Ok);
            Assert.IsTrue(Command(member, TeamOp.TeamAccept, leader).Ok);
        }

        public TeamCommandReply Open(int actor, int mode = 0, string note = "")
            => _teams.Command(_zone, new TeamCommand { Op = TeamOp.TeamBoardOpen, Actor = actor, OpenMode = mode, OpenNote = note });

        public TeamCommandReply Close(int actor) => Command(actor, TeamOp.TeamBoardClose);

        public TeamCommandReply Board(int viewer) => Command(viewer, TeamOp.TeamBoardList);

        public TeamCommandReply Join(int joiner, int listing, ulong version, bool confirmed = false)
            => _teams.Command(_zone, new TeamCommand
            {
                Op = TeamOp.TeamBoardJoin, Actor = joiner, Listing = listing, Version = version, ConfirmedRange = confirmed
            });

        /// <summary>The zone's two steps: the unconfirmed join, then (the range accepted) the confirmed one at World's version.</summary>
        public TeamCommandReply JoinConfirmed(int joiner, OpenListing listing)
        {
            TeamCommandReply first = Join(joiner, listing.Listing, listing.Version);
            Assert.IsNotNull(first.Range, "expected a range to check, got result " + first.OpenResult);
            return Join(joiner, listing.Listing, first.Range.Version, confirmed: true);
        }

        public TeamCommandReply Answer(int leader, int requester, bool accept, bool confirmed = false, ulong version = 0)
            => _teams.Command(_zone, new TeamCommand
            {
                Op = TeamOp.TeamBoardAnswer, Actor = leader, Target = requester, Accept = accept, ConfirmedRange = confirmed, Version = version
            });

        /// <summary>A loot mode request answers "not a member" only to someone in no team (it changes nothing: free for all stays).</summary>
        public bool InTeam(int id)
            => _teams.Command(_zone, new TeamCommand { Op = TeamOp.TeamSetLootMode, Actor = id, LootMode = 0 }).Feedback
                != "Feedback_YouAreNotMemberOfTeam";

        /// <summary>Everything World pushed to the zone since the last call.</summary>
        public List<TeamEvent> Events()
        {
            Drain();
            return _sent.Where(m => m.BodyCase == WorldToService.BodyOneofCase.Team).Select(m => m.Team).ToList();
        }

        public TeamUpdate? LastTeamUpdate() => Events().Select(e => e.Update).LastOrDefault(u => u != null);

        public void Drain()
        {
            while (_zone.Outbound.TryRead(out WorldToService? message)) _sent.Add(message);
        }
    }
}
