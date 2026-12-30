namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Core.GameData;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Chat;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Organizations;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Playfield.Locality;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bug #626: a player who joined an organization, or whose organization was renamed, kept the old name on its own screen
/// until the next zone. Its own client is told now, once for each change.
/// </summary>
[TestClass]
public sealed class OrganizationNameRefreshTests
{
    const int OrganizationId = 77;
    const int PlayerId = 9300;

    [TestMethod]
    public void JoiningAndRenamingTellThePlayersOwnClientTheName()
    {
        using var rig = new Rig();

        rig.Reconcile("Lost Eden", 1, PlayerId);
        Assert.AreEqual("77 Lost Eden", rig.Told(), "joining");

        rig.Reconcile("Lost Eden", 2, PlayerId);
        Assert.AreEqual("", rig.Told(), "a change that leaves the name alone says nothing");

        rig.Reconcile("Found Eden", 3, PlayerId);
        Assert.AreEqual("77 Found Eden", rig.Told(), "a rename");
        Assert.AreEqual("Found Eden", rig.Player.Organization!.Name);
    }

    [TestMethod]
    public void LeavingStillClearsTheOrganizationAndNamesNone()
    {
        using var rig = new Rig();
        rig.Reconcile("Lost Eden", 1, PlayerId);
        rig.Told();

        rig.Reconcile("Lost Eden", 2, PlayerId + 1);

        Assert.IsNull(rig.Player.Organization);
        Assert.AreEqual("", rig.Told());
    }

    sealed class Rig : IDisposable
    {
        internal readonly Player Player;
        readonly OrganizationRules _rules;
        readonly OrganizationService _service;
        readonly ServiceProvider _services;
        readonly Session _session = new();

        internal Rig()
        {
            var log = new OrganizationBankPayoutTests.Logger();
            _rules = OrganizationRules.Load(GameDataPaths.ResolveRuntimeRoot(), log);
            if (!_rules.Enabled)
                Assert.Inconclusive("Organization rules not in this GameData: " + _rules.DisabledReason);

            _services = new ServiceCollection().AddSingleton(new PlayfieldLocality(1, null)).BuildServiceProvider();
            var world = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            Set(world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 1 });
            Set(world, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(world, "_serviceProvider", _services);
            Player = TestWorld.CreatePlayer(PlayerId);
            Player.EnterOnline(_session);
            _session.BindPlayer(Player);
            Player.Playfield = world;
            _service = new OrganizationService(Fake<IOrganizationStore>((m, _) => throw new NotSupportedException(m.Name)),
                Fake<IGameData>((m, _) => m.Name == "get_Organizations" ? _rules : throw new NotSupportedException(m.Name)),
                new Lazy<PlayfieldManager>(() => throw new NotSupportedException()), Fake<IChatEngineLink>((_, _) => null), log);
        }

        /// <summary>The organization reaches this zone at a new version, and the player's tick brings the player up to date.</summary>
        internal void Reconcile(string name, long version, int member)
        {
            _session.Sent.Clear();
            OrgState state = OrgState.From(new OrgRow(OrganizationId, name, _rules.DefaultForm, member, "", "", "", 0, version),
                [new OrgMemberRow(member, "Member", 0, DateTime.UtcNow)], _rules);
            ((ConcurrentDictionary<int, OrgState>)Field(typeof(OrganizationService), "_cache").GetValue(_service)!)[OrganizationId] = state;
            typeof(OrganizationService).GetMethod("ReconcileOnTick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(_service, [Player, OrganizationId]);
        }

        internal string Told()
        {
            OrgInfoPacketMessage[] told = _session.Sent.OfType<OrgInfoPacketMessage>().ToArray();
            Assert.IsTrue(told.All(message => message.Identity.Equals(Player.Identity)), "about the player itself");
            _session.Sent.Clear();
            return string.Join(",", told.Select(message => message.OrgId + " " + message.Name));
        }

        public void Dispose()
        {
            _service.Dispose();
            _services.Dispose();
        }
    }

    sealed class Session : IZoneSession
    {
        internal readonly List<MessageBody> Sent = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) => Sent.Add(body);
        public void Send(MessageBody body, int sender, int receiver) => Sent.Add(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    static T Fake<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        T proxy = DispatchProxy.Create<T, OrganizationBankPayoutTests.FakeProxy>();
        ((OrganizationBankPayoutTests.FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

    static FieldInfo Field(Type type, string name)
    {
        for (Type? at = type; at != null; at = at.BaseType)
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is FieldInfo field)
                return field;
        throw new MissingFieldException(type.Name, name);
    }
}
