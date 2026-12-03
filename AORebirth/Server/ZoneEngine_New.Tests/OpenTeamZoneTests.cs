namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;

using ZoneEngine_New.Core.Characters;
using AORebirth.World.Contracts.V1;

using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Teams;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Open Teams on the zone: the level range World cannot check is held here before any join is confirmed, whatever
/// the client sent; only an updated client is answered.
/// </summary>
[TestClass]
public sealed class OpenTeamZoneTests
{
    static RangeCheck Range(int joinerLevel, ulong version, params int[] memberLevels)
    {
        var range = new RangeCheck { Target = new PlayerCard { CharacterId = 2, Name = "Joiner", Level = joinerLevel }, Version = version };
        foreach (int level in memberLevels) range.Members.Add(new PlayerCard { Level = level });
        return range;
    }

    static TeamCommand Join() => new() { Op = TeamOp.TeamBoardJoin, Actor = 2, Listing = 7, Version = 5 };

    [TestMethod]
    public void ALevel15JoinerIsKeptOutOfALevel70Team()
    {
        var teams = new TeamService();

        TeamCommand? confirmed = teams.ConfirmRange(Join(), Range(15, 99, 70, 72), out OpenTeamResult refusal);

        Assert.IsNull(confirmed, "no join is confirmed");
        Assert.AreEqual(OpenTeamResult.OutOfRange, refusal);
        Assert.IsFalse(teams.InRange([70], 15));
        Assert.IsFalse(teams.InRange([15], 70), "too high for a low member as well");
    }

    [TestMethod]
    public void AJoinerInEveryMembersRangeIsConfirmedAtWorldsVersion()
    {
        var teams = new TeamService();

        TeamCommand? confirmed = teams.ConfirmRange(Join(), Range(60, 99, 60, 62), out _);

        Assert.IsNotNull(confirmed);
        Assert.IsTrue(confirmed.ConfirmedRange);
        Assert.AreEqual(99UL, confirmed.Version, "World's version, not the one the client sent");
        Assert.AreEqual((7, 2), (confirmed.Listing, confirmed.Actor));
    }

    [TestMethod]
    public void AnUnknownJoinerLevelOrARepeatedRangeConfirmsNothing()
    {
        var teams = new TeamService();

        Assert.IsNull(teams.ConfirmRange(Join(), Range(0, 1, 60), out OpenTeamResult unknown));
        Assert.AreEqual(OpenTeamResult.OutOfRange, unknown);
        TeamCommand already = Join();
        already.ConfirmedRange = true;
        Assert.IsNull(teams.ConfirmRange(already, Range(60, 1, 60), out OpenTeamResult repeated));
        Assert.AreEqual(OpenTeamResult.Unavailable, repeated);
        Assert.IsTrue(teams.InRange([0, 60], 60), "a member whose level is not known keeps no one out");
    }

    [TestMethod]
    public void AnUpdatedClientIsToldItsListingAndThatTeamsAreUnavailableWithoutWorld()
    {
        var teams = new TeamService(dispatchOnOwner: (_, action) => action());
        (Player player, Session session) = Player(teams, 2);
        new ClientHelloMessageHandler(teams).Handle(new ClientHelloMessage { Identity = player.Identity }, session);

        OpenTeamStateMessage state = session.Bodies.OfType<OpenTeamStateMessage>().Single();
        Assert.IsFalse(state.Open);

        teams.HandleOpenTeam(player, new OpenTeamActionMessage { Identity = player.Identity, Action = OpenTeamAction.Query });
        OpenTeamResultMessage result = session.Bodies.OfType<OpenTeamResultMessage>().Single();
        Assert.AreEqual((OpenTeamAction.Query, OpenTeamResult.Unavailable), (result.Action, result.Result));
    }

    [TestMethod]
    public void AStockClientIsSentNothing()
    {
        var teams = new TeamService(dispatchOnOwner: (_, action) => action());
        (Player player, Session session) = Player(teams, 2);

        new OpenTeamActionMessageHandler(teams).Handle(
            new OpenTeamActionMessage { Identity = player.Identity, Action = OpenTeamAction.Join, Listing = 1 }, session);

        Assert.AreEqual(0, session.Bodies.OfType<OpenTeamResultMessage>().Count());
    }

    static (Player, Session) Player(TeamService teams, int id)
    {
        Player player = TestWorld.CreatePlayer(id);
        player.Name = "Member" + id;
        player.Stats.Set(CharacterStat.Level, 60);
        player.Stats.Set(CharacterStat.Profession, 3);
        var session = new Session();
        session.BindPlayer(player);
        player.Session = session;
        teams.AttachPlayer(player);
        return (player, session);
    }

    sealed class Session : IZoneSession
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
