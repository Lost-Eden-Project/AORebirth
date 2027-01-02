namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AODB.Common.RDBObjects;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Teams;
using ZoneEngine_New.Core.WorldSimulation;

using Quaternion = AORebirth.Core.Vector.Quaternion;
using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// The Crashed Destroyer (8080, entrance Terminal C0020317 in 791) and the Excavated Tunnel (8070, entrance Terminal
/// C00A0299 in 665) are solo playfields (PlayfieldRules.json Copies.Per "Character"): every character who goes in gets a copy of their
/// own, in a team or not, teammates included, and the guard puts anyone else found in a copy (or in the shared
/// playfield) out beside the entrance. A team playfield still takes a team to one copy and refuses a player alone.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class SoloPlayfieldCopyTests
{
    const int Destroyer = 8080;
    const int Tunnel = 8070;
    const int DestroyerSide = 791;
    const int TunnelSide = 665;
    static readonly int DestroyerEntrance = unchecked((int)0xC0020317);
    static readonly int TunnelEntrance = unchecked((int)0xC00A0299);

    /// <summary>Both are solo, every slot, and put out beside their entrance, outside the entrance pad's reach.</summary>
    [TestMethod]
    public void PlayfieldRulesJsonListsBothAsSoloAndPutsYouOutBesideTheEntrance()
    {
        var shipped = new PlayfieldRuleCatalog(Path.Combine(RepositoryRoot(), "AORebirth", "GameData"));
        var data = new GameDataStore(new StubLogger());
        foreach ((int playfield, int side, int entrance) in new[] { (Destroyer, DestroyerSide, DestroyerEntrance), (Tunnel, TunnelSide, TunnelEntrance) })
        {
            Assert.IsTrue(shipped.TryGet(playfield, out PlayfieldRule listed) && listed.Copies != null, $"{playfield} is listed.");
            PlayfieldCopyRule rule = listed.Copies!;
            Assert.AreEqual(PlayfieldCopyHolder.Character, rule.Per, $"{playfield} is one copy per character.");
            Assert.AreEqual(PlayfieldCopyRule.MaxLimit, rule.Max);
            Assert.AreEqual(side, rule.Exit?.Playfield, $"{playfield} puts you out where its entrance stands.");

            PlayfieldDynel terminal = data.GetPlayfieldGeometry(side).Dynels!.Dynels
                .Single(d => d.IdentityInstance == entrance && d.IdentityType == (int)IdentityType.Terminal);
            float away = MathF.Sqrt(MathF.Pow(rule.Exit!.X - terminal.Position.X, 2) + MathF.Pow(rule.Exit.Z - terminal.Position.Z, 2));
            Assert.IsTrue(away is > TriggerVolumeCatalog.TargetVicinityRadius + 2f and < 15f,
                $"{playfield}: put out beside the entrance, not back onto its pad ({away:0.0} m).");
        }
    }

    /// <summary>
    /// Each character reaches a copy of their own: alone, and in a team (teammates each get their own); going in again
    /// reaches the copy already held, and no two characters ever share one.
    /// </summary>
    [TestMethod]
    public void EveryCharacterGoesIntoACopyOfTheirOwnTeamOrNot()
    {
        using var world = new SoloWorld(DestroyerSide);
        Player alone = world.Player(1);
        Player leader = world.Player(2);
        Player friend = world.Player(3);
        world.Join(leader, friend);

        var copies = new Dictionary<Player, int>();
        foreach (Player player in new[] { alone, leader, friend })
        {
            Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(player, world.Side, Destroyer, out int copy, out bool listed),
                $"{player.Name} is let in, team or no team.");
            Assert.IsTrue(listed);
            Assert.IsTrue(TeamPlayfieldCopies.TryDecode(copy, out int resource, out _));
            Assert.AreEqual(Destroyer, resource, "A copy is built from the Crashed Destroyer's own data.");
            Assert.AreEqual(TeamPlayfieldCopies.SoloHolder(player.Identity.Instance), TeamPlayfieldCopies.HolderOf(copy),
                "The copy is the character's.");
            copies[player] = copy;
        }

        Assert.AreEqual(3, copies.Values.Distinct().Count(), "Nobody shares a copy, teammates included.");

        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(friend, world.Side, Destroyer, out int again, out _));
        Assert.AreEqual(copies[friend], again, "Going in again reaches the copy already held.");

        using var tunnelWorld = new SoloWorld(TunnelSide);
        Player digger = tunnelWorld.Player(1);
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(digger, tunnelWorld.Side, Tunnel, out int tunnelCopy, out _));
        Assert.IsTrue(TeamPlayfieldCopies.TryDecode(tunnelCopy, out int tunnel, out _));
        Assert.AreEqual(Tunnel, tunnel, "The Excavated Tunnel is entered as a copy too.");
    }

    /// <summary>
    /// Only the character holding a copy stays in it: a teammate or anyone else found there is put out beside the
    /// entrance, and so is anyone in the shared Crashed Destroyer. A copy built again by a login after a restart goes to
    /// the first character in it who holds no other; the second is put out.
    /// </summary>
    [TestMethod]
    public void OnlyTheCopysCharacterStaysAndAnyoneElseIsPutOut()
    {
        using var world = new SoloWorld(DestroyerSide);
        Player owner = world.Player(1);
        Player friend = world.Player(2);
        Player stranger = world.Player(3);
        world.Join(owner, friend);
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(owner, world.Side, Destroyer, out int copyId, out _));
        Playfield copy = world.Load(copyId);
        owner.Playfield = copy;
        friend.Playfield = copy;
        stranger.Playfield = copy;
        var ejected = new List<(Player Player, int Playfield)>();
        DateTime now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

        world.Guard(copy, now, ejected);
        CollectionAssert.AreEquivalent(new[] { (friend, DestroyerSide), (stranger, DestroyerSide) }, ejected,
            "Only the owner stays; a teammate is put out like anyone else.");
        Assert.AreSame(copy, owner.Playfield);

        Playfield shared = world.Load(Destroyer, Destroyer);
        Player leftover = world.Player(4);
        leftover.Playfield = shared;
        ejected.Clear();
        world.Guard(shared, now.AddMinutes(1), ejected);
        CollectionAssert.AreEqual(new[] { (leftover, DestroyerSide) }, ejected, "The Crashed Destroyer is only entered as a copy.");

        // A restart forgets every claim; the copy is built again by the logins inside it.
        TeamPlayfieldCopies.Reset();
        TeamPlayfieldGuard.Reset();
        Assert.IsTrue(TeamPlayfieldCopies.TryCreate(Destroyer, 7, out int rebuiltId));
        Playfield rebuilt = world.Load(rebuiltId);
        Player first = world.Player(5);
        Player second = world.Player(6);
        first.Playfield = rebuilt;
        ejected.Clear();
        world.Guard(rebuilt, now.AddMinutes(2), ejected);
        Assert.AreEqual(0, ejected.Count, "The first character in a copy nobody holds adopts it.");
        Assert.AreEqual(TeamPlayfieldCopies.SoloHolder(first.Identity.Instance), TeamPlayfieldCopies.HolderOf(rebuiltId));
        second.Playfield = rebuilt;
        world.Guard(rebuilt, now.AddMinutes(3), ejected);
        CollectionAssert.AreEqual(new[] { (second, DestroyerSide) }, ejected, "A second character cannot share an adopted copy.");
    }

    /// <summary>A team playfield is unchanged: a team shares its copy and a player alone is refused.</summary>
    [TestMethod]
    public void ATeamPlayfieldStillTakesTheTeamToOneCopyAndRefusesAPlayerAlone()
    {
        const int Albtraum = 4337;
        using var world = new SoloWorld(4005);
        Player alone = world.Player(1);
        Player leader = world.Player(2);
        Player friend = world.Player(3);
        world.Join(leader, friend);

        Assert.IsFalse(ItemUseFunctions.TryResolveTeamCopy(alone, world.Side, Albtraum, out _, out _), "Albtraum asks a team.");
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(leader, world.Side, Albtraum, out int ours, out _));
        Assert.IsTrue(ItemUseFunctions.TryResolveTeamCopy(friend, world.Side, Albtraum, out int theirs, out _));
        Assert.AreEqual(ours, theirs, "Teammates share the team's copy.");
    }

    static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "AORebirth", "GameData", "PlayfieldRules.json")))
                return directory.FullName;
        const string fixedRoot = @"C:\Dev\AORebirth";
        if (File.Exists(Path.Combine(fixedRoot, "AORebirth", "GameData", "PlayfieldRules.json")))
            return fixedRoot;
        Assert.Inconclusive("The repository's AORebirth/GameData/PlayfieldRules.json was not found.");
        return string.Empty;
    }

    /// <summary>An entrance's playfield with the shipped PlayfieldRules.json rules, a team service and a playfield manager.</summary>
    sealed class SoloWorld : IDisposable
    {
        readonly ServiceProvider _services;
        readonly TeamService _teams = new(utcNow: () => DateTime.UtcNow, dispatchOnOwner: (_, action) => action());
        readonly Dictionary<int, Playfield> _loaded = new();
        readonly Dictionary<int, Player> _players = new();
        internal readonly Playfield Side;

        internal SoloWorld(int side)
        {
            TeamPlayfieldCopies.Reset();
            TeamPlayfieldGuard.Reset();
            var manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
            Set(manager, "_sync", new Lock());
            Set(manager, "_playfields", _loaded);
            _services = new ServiceCollection()
                .AddSingleton(_teams)
                .AddSingleton(manager)
                .AddSingleton(new PlayfieldRuleCatalog(Path.Combine(RepositoryRoot(), "AORebirth", "GameData")))
                .AddSingleton(new DynelRegistry())
                .AddSingleton<IInventoryRepository>(new StubInventoryRepository())
                .AddSingleton<IItemBuilder>(new StubItemBuilder())
                .BuildServiceProvider();
            Side = Load(side, side);
        }

        /// <summary>A loaded playfield (a copy, or a listed playfield itself) with this world's services.</summary>
        internal Playfield Load(int id, int resource = 0)
        {
            var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set(playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield, Instance = id });
            Set(playfield, "<ResourceId>k__BackingField", TeamPlayfieldCopies.TryDecode(id, out int copied, out _) ? copied : resource);
            Set(playfield, "_serviceProvider", _services);
            Set(playfield, "_lifecycleSync", new Lock());
            return _loaded[id] = playfield;
        }

        internal Player Player(int id)
        {
            Player player = TestWorld.CreatePlayer(id);
            player.Name = "Delver" + id;
            player.Stats.Set(CharacterStat.Level, 200);
            player.Stats.Set(CharacterStat.MaxHealth, 450);
            var session = new QuietSession();
            session.BindPlayer(player);
            player.Session = session;
            player.Playfield = Side;
            _teams.AttachPlayer(player);
            return _players[id] = player;
        }

        internal void Join(Player inviter, Player invitee)
        {
            Team(inviter, CharacterActionType.TeamRequestInvite, invitee);
            Team(invitee, CharacterActionType.TeamRequestReply, inviter, 1);
            Assert.IsTrue(_teams.TryGetTeamId(invitee, out _, out _));
        }

        void Team(Player player, CharacterActionType action, Player target, int parameter2 = 0)
            => _teams.TryHandle(player, new CharacterActionMessage
            {
                Identity = player.Identity, Action = action, Target = target.Identity, Parameter2 = parameter2
            });

        /// <summary>The playfield's guard ticks past its grace; whoever is put out is collected with the exit's playfield.</summary>
        internal void Guard(Playfield playfield, DateTime from, List<(Player Player, int Playfield)> ejected)
        {
            DateTime until = from + TeamPlayfieldGuard.Grace + TimeSpan.FromSeconds(3);
            for (DateTime now = from; now <= until; now = now.AddMilliseconds(100))
            {
                List<Player> here = _players.Values.Where(p => ReferenceEquals(p.Playfield, playfield)).ToList();
                TeamPlayfieldGuard.Tick(playfield, here, now, (player, rule) =>
                {
                    ejected.Add((player, rule.Exit!.Playfield));
                    player.Playfield = Side;
                });
            }
        }

        public void Dispose()
        {
            _services.Dispose();
            TeamPlayfieldCopies.Reset();
            TeamPlayfieldGuard.Reset();
        }

        static void Set(object target, string name, object value)
            => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    }

    sealed class QuietSession : IZoneSession
    {
        public SessionState State { get; set; } = SessionState.InPlay;

        public Player? Player { get; private set; }

        public void BindPlayer(Player player) => Player = player;

        public void UnbindPlayer() => Player = null;

        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => true;

        public bool TransferToPlayfield(Playfield destination, Vector3 landing, Quaternion heading) => true;

        public void SendSamePlayfieldRespawnTeleport(Vector3 landing)
        {
        }

        public void SendIntrazoneTeleport(Vector3 landing, Quaternion heading, int destinationKey)
        {
        }

        public void Send(byte[] packet)
        {
        }

        public void Send(MessageBody body)
        {
        }

        public void Send(MessageBody body, int sender, int receiver)
        {
        }

        public void SendInitiateCompression()
        {
        }

        public void Close() => State = SessionState.Closed;
    }
}
