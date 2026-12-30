namespace ZoneEngine_New.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;
    using LostEden.Protocol.Messages.N3Messages;
    using Microsoft.VisualStudio.TestTools.UnitTesting;
    using ZoneEngine_New.Core.Characters;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Network;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Teams;
    using Vector3 = AORebirth.Core.Vector.Vector3;

    /// <summary>
    /// Bug 859 / team request 71: a player joining an existing raid outside its first group got RaidMessage command 0
    /// after its own TeamMember row. The original client sets its raid group to 0 on that message, so its team window
    /// then dropped later joins and leaves of the player's real group.
    /// </summary>
    [TestClass]
    public sealed class RaidJoinGroupTests
    {
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void AJoinerPlacedOutsideTheFirstRaidGroupKeepsItsGroupAndSeesItsLaterMembers(bool deferred)
        {
            var pending = new Queue<Action>();
            var rig = new Rig((_, action) => { if (deferred) pending.Enqueue(action); else action(); });
            void Drain() { while (pending.Count > 0) pending.Dequeue()(); }

            Player leader = rig.Player(1);
            for (int id = 2; id <= 6; id++) rig.Join(leader, rig.Player(id));
            Drain();
            Assert.IsTrue(rig.Teams.ConvertToRaid(leader));
            Drain();
            Player joiner = rig.Player(7), later = rig.Player(8);

            rig.Join(leader, joiner);
            Drain();
            List<MessageBody> seen = rig.Sent(joiner);
            Assert.AreEqual(1, seen.OfType<TeamMemberMessage>().Single(m => m.Character == joiner.Identity).RaidGroupIndex,
                "Group 0 is full, so the joiner is placed in group 1.");
            Assert.AreEqual(1, ClientRaidGroup(seen, joiner), "The joiner's client must hold the group the server placed it in.");
            Assert.AreEqual(1, seen.OfType<RaidMessage>().Count(), "The joiner enters raid mode once.");
            CollectionAssert.AreEquivalent(new[] { 1, 2, 3, 4, 5, 6, 7 },
                seen.OfType<TeamMemberMessage>().Select(m => m.Character.Instance).ToArray());

            rig.Join(leader, later);
            Drain();
            TeamMemberMessage laterRow = seen.OfType<TeamMemberMessage>().Single(m => m.Character == later.Identity);
            Assert.AreEqual(1, laterRow.RaidGroupIndex);
            Assert.AreEqual(ClientRaidGroup(seen, joiner), laterRow.RaidGroupIndex,
                "The original team window takes a join only when its raid group is the client's raid group.");

            rig.Action(later, CharacterActionType.LeaveTeam);
            Drain();
            CharacterActionMessage left = seen.OfType<CharacterActionMessage>()
                .Single(m => m.Action == CharacterActionType.TeamMemberLeft && m.Target == later.Identity);
            Assert.AreEqual(ClientRaidGroup(seen, joiner), left.Parameter2,
                "The original client raises the team leave event only for its own raid group.");
            Assert.AreEqual(1, seen.OfType<RaidMessage>().Count());
        }

        [TestMethod]
        public void AJoinerPlacedInTheFirstRaidGroupStillEntersRaidModeOnce()
        {
            var rig = new Rig((_, action) => action());
            Player leader = rig.Player(1), member = rig.Player(2);
            rig.Join(leader, member);
            Assert.IsTrue(rig.Teams.ConvertToRaid(leader));
            Player joiner = rig.Player(3);

            rig.Join(leader, joiner);
            List<MessageBody> seen = rig.Sent(joiner);
            Assert.AreEqual(1, seen.OfType<RaidMessage>().Count());
            Assert.AreEqual(0, ClientRaidGroup(seen, joiner));
            CollectionAssert.AreEquivalent(new[] { 1, 2, 3 },
                seen.OfType<TeamMemberMessage>().Select(m => m.Character.Instance).ToArray());
            Assert.IsTrue(seen.OfType<TeamMemberMessage>().All(m => m.RaidGroupIndex == 0));
        }

        /// <summary>
        /// Bug 995: a member who changed zone, left and rejoined the same team got no rows for whoever was in the team at
        /// the zone change, itself included, because the rows its FullCharacter had listed still counted as shown.
        /// </summary>
        [TestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public void RejoiningTheSameTeamAfterAZoneChangeShowsEveryMember(bool raid, bool leaveBeforeThePublish)
        {
            var pending = new Queue<Action>();
            var rig = new Rig((_, action) => pending.Enqueue(action));
            void Drain() { while (pending.Count > 0) pending.Dequeue()(); }
            Player a = rig.Player(1), b = rig.Player(2), c = rig.Player(3);
            rig.Join(a, b);
            rig.Join(a, c);
            Drain();
            if (raid) Assert.IsTrue(rig.Teams.ConvertToRaid(a));
            Drain();
            int team = rig.Teams.GetTeam(a)!.TeamId;

            rig.ChangeSession(c);
            var full = new FullCharacterMessage();
            rig.Teams.FillFullCharacterTeam(c, full);
            Assert.IsTrue(full.InTeam);
            rig.Teams.RefreshPlayer(c, preserveRoster: true);
            if (!leaveBeforeThePublish) Drain();
            Assert.AreEqual(0, rig.Sent(c).OfType<TeamMemberMessage>().Count(), "FullCharacter already listed everyone");

            rig.Action(c, CharacterActionType.LeaveTeam);
            Drain();
            rig.Sent(c).Clear();
            rig.Join(a, c);
            Drain();

            Assert.AreEqual(team, rig.Teams.GetTeam(c)!.TeamId);
            CollectionAssert.AreEquivalent(new[] { 1, 2, 3 },
                rig.Sent(c).OfType<TeamMemberMessage>().Select(m => m.Character.Instance).ToArray(), "one row for each member");
        }

        /// <summary>A login's FullCharacter lists the team, so its first publish still repeats no row.</summary>
        [TestMethod]
        public void AFirstPublishAfterFullCharacterRepeatsNoRow()
        {
            var rig = new Rig((_, action) => action());
            Player a = rig.Player(1), b = rig.Player(2), c = rig.Player(3);
            rig.Join(a, b);
            rig.Join(a, c);
            rig.ChangeSession(c);
            rig.Teams.FillFullCharacterTeam(c, new FullCharacterMessage());
            rig.Teams.RefreshPlayer(c);
            rig.Teams.RefreshPlayer(c, preserveRoster: true);
            Assert.AreEqual(0, rig.Sent(c).OfType<TeamMemberMessage>().Count());
        }

        // Original client: RaidIIR command 0 sets the viewer's raid group to 0; its own TeamMember row sets the row's group.
        private static int ClientRaidGroup(IEnumerable<MessageBody> bodies, Player viewer)
        {
            int group = -1;
            foreach (MessageBody body in bodies)
            {
                if (body is RaidMessage { Command: 0 }) group = 0;
                else if (body is TeamMemberMessage row && row.Character == viewer.Identity) group = row.RaidGroupIndex;
            }
            return group;
        }

        private sealed class Rig
        {
            public readonly TeamService Teams;
            private readonly Dictionary<int, Session> _sessions = new();

            public Rig(Action<Player, Action> dispatch) => Teams = new TeamService(null, () => DateTime.UtcNow, dispatch);

            public Player Player(int id)
            {
                Player player = TestWorld.CreatePlayer(id);
                player.Name = "Member" + id;
                player.Stats.Set(CharacterStat.Level, 60);
                player.Stats.Set(CharacterStat.Profession, 3);
                player.Stats.Set(CharacterStat.MaxHealth, 450);
                player.Stats.Set(CharacterStat.MaxNanoEnergy, 200);
                var session = new Session();
                session.BindPlayer(player);
                player.Session = session;
                _sessions[id] = session;
                Teams.AttachPlayer(player);
                return player;
            }

            /// <summary>A zone change's new connection for the same player.</summary>
            public void ChangeSession(Player player)
            {
                var session = new Session();
                session.BindPlayer(player);
                player.Session = session;
                _sessions[player.Identity.Instance] = session;
            }

            public List<MessageBody> Sent(Player player) => _sessions[player.Identity.Instance].Bodies;

            public void Action(Player player, CharacterActionType action, Identity target = default, int p2 = 0)
                => Teams.TryHandle(player, new CharacterActionMessage
                {
                    Identity = player.Identity, Action = action, Target = target, Parameter2 = p2
                });

            public void Join(Player inviter, Player invitee)
            {
                Action(inviter, CharacterActionType.TeamRequestInvite, invitee.Identity);
                Action(invitee, CharacterActionType.TeamRequestReply, inviter.Identity, 1);
            }
        }

        private sealed class Session : IZoneSession
        {
            public readonly List<MessageBody> Bodies = new();
            public SessionState State { get; set; } = SessionState.InPlay;
            public Player? Player { get; private set; }
            public void BindPlayer(Player player) => Player = player;
            public void UnbindPlayer() => Player = null;
            public bool TransferToPlayfield(Playfield destination, Vector3 landing) => throw new NotSupportedException();
            public void Send(byte[] packet) => throw new NotSupportedException();
            public void Send(MessageBody body) => Bodies.Add(body);
            public void Send(MessageBody body, int sender, int receiver) => Bodies.Add(body);
            public void SendInitiateCompression() { }
            public void Close() => State = SessionState.Closed;
        }
    }
}
