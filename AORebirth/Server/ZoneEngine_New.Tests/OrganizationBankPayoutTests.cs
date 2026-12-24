namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Chat;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Organizations;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Credits moving between a character and its organization's bank exist exactly once, whatever fails on the way: a deposit
/// whose commit outcome nobody knows is never refunded (the bank may have it), and a withdrawal whose player left before
/// being paid goes back into the bank instead of vanishing. Runs /org bank through the service, the player's write-behind
/// lane and the playfield tick as the engine does; only the database transaction is a stand-in.
/// </summary>
[TestClass]
public sealed class OrganizationBankPayoutTests
{
    const int OrganizationId = 77;
    const int PlayerId = 9100;
    const int Cash = 1_000_000;

    [TestMethod]
    public void ADepositWhoseCommitOutcomeIsUnknownIsNotRefunded()
    {
        using var rig = new Rig();
        rig.OnDeposit = () => { rig.Bank += 400_000; throw new DatabaseCommitOutcomeUnknownException(new TimeoutException()); };

        rig.Deposit(400_000);
        rig.Settle();

        Assert.AreEqual(Cash - 400_000, rig.Cash, "the bank may hold the credits: paying them back would copy them");
        Assert.AreEqual(Cash - 400_000, rig.StoredCash);
        Assert.AreEqual(Cash, rig.Cash + rig.Bank, "credits in the world");
        StringAssert.Contains(rig.Log.Problems, "outcome unknown", "staff can settle it from the log");
    }

    [TestMethod]
    public void ADepositThatCertainlyFailedIsRefundedOnce()
    {
        using var rig = new Rig();
        rig.OnDeposit = () => throw new InvalidOperationException("deadlock, rolled back");

        rig.Deposit(400_000);
        rig.Settle();

        Assert.AreEqual(Cash, rig.Cash, "nothing reached the bank: the player has the credits back");
        Assert.AreEqual(Cash, rig.StoredCash);
    }

    /// <summary>A refund has no bank to go back to: a slow zone change must not use up its attempts.</summary>
    [TestMethod]
    public void ARefusedDepositIsRefundedOnceAfterALongZoneChange()
    {
        using var rig = new Rig();
        rig.OnDeposit = () =>
        {
            rig.Player.Session!.State = SessionState.Loading;
            throw new InvalidOperationException("deadlock, rolled back");
        };

        rig.Deposit(400_000);
        rig.Settle(); // Several times the ordinary attempts.
        Assert.AreEqual(Cash - 400_000, rig.Cash, "not paid while the player may be handed away");
        rig.Player.Session!.State = SessionState.InPlay;
        rig.Settle();

        Assert.AreEqual(Cash, rig.Cash, "refunded on arrival");
        Assert.AreEqual(Cash, rig.StoredCash);
    }

    [TestMethod]
    public void AWithdrawalIsPaidOnce()
    {
        using var rig = new Rig { Bank = 500_000 };

        rig.Withdraw(300_000);
        rig.Settle();

        Assert.AreEqual(Cash + 300_000, rig.Cash);
        Assert.AreEqual(Cash + 300_000, rig.StoredCash);
        Assert.AreEqual(200_000, rig.Bank);
    }

    [TestMethod]
    public void AWithdrawalWhosePlayerLeftGoesBackToTheBankOnce()
    {
        using var rig = new Rig { Bank = 500_000 };
        rig.BeforeDelivery = rig.Leave;

        rig.Withdraw(300_000);
        rig.Settle();

        Assert.AreEqual(500_000, rig.Bank, "the bank has it back");
        Assert.AreEqual(Cash, rig.Cash, "and the player who left was not paid as well");
    }

    [TestMethod]
    public void AWithdrawalWaitsForAPlayerBetweenPlayfields()
    {
        using var rig = new Rig { Bank = 500_000 };
        rig.BeforeDelivery = () => rig.Player.Playfield = null;

        rig.Withdraw(300_000);
        Thread.Sleep(60);
        rig.Player.Playfield = rig.World;
        rig.Settle();

        Assert.AreEqual(Cash + 300_000, rig.Cash, "paid on arrival");
        Assert.AreEqual(200_000, rig.Bank);
    }

    /// <summary>
    /// A player being handed to another zone server is still registered here with its character already saved: credits paid
    /// into that copy were gone from the bank and from the player.
    /// </summary>
    [TestMethod]
    public void AWithdrawalForAPlayerOnTheWayToAnotherZoneServerGoesBackToTheBank()
    {
        using var rig = new Rig { Bank = 500_000 };
        rig.BeforeDelivery = () => rig.Player.Session!.State = SessionState.Loading;

        rig.Withdraw(300_000);
        rig.Settle();

        Assert.AreEqual(Cash, rig.Cash, "nothing is paid into the copy left behind");
        Assert.AreEqual(500_000, rig.Bank, "the bank has it back");
    }

    [TestMethod]
    public void AWithdrawalIsPaidOnceWhenTheMoveToAnotherZoneServerIsCalledOff()
    {
        using var rig = new Rig { Bank = 500_000 };
        rig.BeforeDelivery = () => rig.Player.Session!.State = SessionState.Loading;

        rig.Withdraw(300_000);
        Thread.Sleep(60);
        rig.Player.Session!.State = SessionState.InPlay;
        rig.Settle();

        Assert.AreEqual(Cash + 300_000, rig.Cash);
        Assert.AreEqual(Cash + 300_000, rig.StoredCash);
        Assert.AreEqual(200_000, rig.Bank);
    }

    /// <summary>A zone swap ends the process long before the last payout attempt.</summary>
    [TestMethod]
    public void AWithdrawalStillOwedWhenTheZoneServerStopsGoesBackToTheBankAtOnce()
    {
        using var rig = new Rig(payoutRetry: TimeSpan.FromMinutes(1)) { Bank = 500_000 };
        using var withdrawn = new ManualResetEventSlim();
        rig.BeforeDelivery = () => { rig.Player.Session!.State = SessionState.Loading; withdrawn.Set(); };

        rig.Withdraw(300_000);
        Assert.IsTrue(withdrawn.Wait(TimeSpan.FromSeconds(5)));
        rig.Stop();

        Assert.IsTrue(SpinWait.SpinUntil(() => rig.Bank == 500_000, TimeSpan.FromSeconds(2)), "the bank has it back: " + rig.Bank);
        rig.Settle();
        Assert.AreEqual(500_000, rig.Bank, "once");
        Assert.AreEqual(Cash, rig.Cash);
    }

    [TestMethod]
    public void AWithdrawalForAQuarantinedCharacterGoesBackToTheBank()
    {
        using var rig = new Rig { Bank = 500_000 };
        rig.BeforeDelivery = () => rig.Player.QuarantinePersistence();

        rig.Withdraw(300_000);
        rig.Settle();

        Assert.AreEqual(500_000, rig.Bank, "its memory is thrown away: credits paid into it would be lost");
    }

    sealed class Rig : IDisposable
    {
        internal readonly Logger Log = new();
        internal readonly Playfield World = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
        internal readonly Player Player;
        internal Action OnDeposit = () => { };
        internal Action BeforeDelivery = () => { };
        long _bank;
        internal long Bank { get => Interlocked.Read(ref _bank); set => Interlocked.Exchange(ref _bank, value); }
        internal int Cash => Player.Stats.GetOrZero(CharacterStat.Cash, StatDetail.Base);
        internal long StoredCash => _characters.Cash;

        readonly PlayfieldManager _manager = (PlayfieldManager)RuntimeHelpers.GetUninitializedObject(typeof(PlayfieldManager));
        readonly Dictionary<int, Player> _online = new();
        readonly Characters _characters = new();
        readonly InventoryFlushService _flush;
        readonly OrganizationService _service;
        readonly ServiceProvider _services;

        internal Rig(TimeSpan? payoutRetry = null)
        {
            string root = AORebirth.Core.GameData.GameDataPaths.ResolveRuntimeRoot();
            OrganizationRules rules = OrganizationRules.Load(root, Log);
            if (!rules.Enabled)
                Assert.Inconclusive("Organizations are disabled in the runtime GameData at " + root);

            var items = new StubItemBuilder();
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = PlayerId }, Log, items) { FirstName = "Banker" };
            Player.Inventory.Apply(new CharacterHydrationResult(), PlayerId, items);
            Player.Stats.Set(CharacterStat.Cash, OrganizationBankPayoutTests.Cash, StatDetail.Base);
            var session = new Session();
            Player.EnterOnline(session);
            session.BindPlayer(Player);
            Player.Organization = new PlayerOrganization(OrganizationId, "Lost Eden", "President");
            Player.Playfield = World;
            _online[PlayerId] = Player;
            _characters.Cash = OrganizationBankPayoutTests.Cash;

            _flush = new InventoryFlushService(id => id == PlayerId ? Player : null, () => [Player], new Storage(), Log);
            _services = new ServiceCollection().AddSingleton(_flush).AddSingleton(new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(1, null))
                .AddSingleton(new CharacterSnapshotService(_characters, Fake<IStatRepository>((m, _) => throw new NotSupportedException(m.Name)), Log))
                .BuildServiceProvider();
            Set(_manager, "_sync", new Lock());
            Set(_manager, "_playersByCharacterId", _online);
            Set(_manager, "_playfields", new Dictionary<int, Playfield> { [1] = World });
            Set(World, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 1 });
            Set(World, "_tickSync", new Lock());
            Set(World, "_lifecycleSync", new Lock());
            Set(World, "_inbound", new PlayfieldInboundQueue());
            Set(World, "_pendingStatRebases", new ConcurrentDictionary<Character, byte>());
            Set(World, "_logger", Log);
            Set(World, "_playfieldManager", _manager);
            Set(World, "_serviceProvider", _services);

            IOrganizationStore store = Fake<IOrganizationStore>(Store);
            IGameData data = Fake<IGameData>((m, _) => m.Name == "get_Organizations" ? rules : throw new NotSupportedException(m.Name));
            _service = new OrganizationService(store, data, new Lazy<PlayfieldManager>(() => _manager),
                Fake<IChatEngineLink>((_, _) => null), Log) { PayoutRetryDelay = payoutRetry ?? TimeSpan.FromMilliseconds(10) };
        }

        // The transaction on the organization's row. Its result type says who asks: the bank taking credits back is a bool,
        // a member's own command an Outcome.
        object? Store(MethodInfo method, object?[]? args)
        {
            if (method.Name != nameof(IOrganizationStore.Transact))
                return method.Name == nameof(IOrganizationStore.Load) ? null : throw new NotSupportedException(method.Name);
            if (method.ReturnType == typeof(bool))
            {
                Interlocked.Add(ref _bank, _asked);
                return true;
            }

            if (!_withdrawing)
            {
                OnDeposit();
                throw new AssertFailedException("a deposit in these tests fails");
            }

            Interlocked.Add(ref _bank, -_asked);
            object outcome = Call("Withdrawn", Player, OrganizationId, _asked)!;
            BeforeDelivery();
            return outcome;
        }

        int _asked;
        bool _withdrawing;

        internal void Deposit(int amount)
        {
            (_asked, _withdrawing) = (amount, false);
            OnTick(() => Call("BankAdd", Player, amount.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        internal void Withdraw(int amount)
        {
            (_asked, _withdrawing) = (amount, true);
            OnTick(() => Call("BankRemove", Player, amount.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        object? Call(string method, params object[] args)
            => typeof(OrganizationService).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_service, args);

        /// <summary>The player logs out: this instance no longer has it.</summary>
        internal void Leave()
        {
            lock ((Lock)Get(_manager, "_sync"))
                _online.Remove(PlayerId);
        }

        /// <summary>The zone server stops.</summary>
        internal void Stop() => _service.Dispose();

        void OnTick(Action work)
        {
            lock ((Lock)Get(World, "_tickSync"))
                work();
        }

        /// <summary>Ticks and lanes, well past the last payout retry.</summary>
        internal void Settle()
        {
            DateTime until = DateTime.UtcNow.AddMilliseconds(900);
            while (DateTime.UtcNow < until)
            {
                OnTick(() => ((PlayfieldInboundQueue)Get(World, "_inbound")).Drain(null!, null!, World));
                if (!Player.IsPersistenceQuarantined)
                    _flush.HardFlush(Player);
                Thread.Sleep(5);
            }
        }

        public void Dispose()
        {
            _service.Dispose();
            _flush.Dispose();
            _services.Dispose();
        }
    }

    sealed class Characters : ICharacterRepository
    {
        long _cash;
        internal long Cash { get => Interlocked.Read(ref _cash); set => Interlocked.Exchange(ref _cash, value); }

        public bool SaveOnlineCheckpoint(int characterId, CharacterRecord? location, IReadOnlyList<StatRecord> stats)
        {
            foreach (StatRecord stat in stats.Where(s => s.StatId == (int)CharacterStat.Cash))
                Cash = stat.StatValue;
            return true;
        }

        public CharacterRecord? GetById(int characterId) => throw new NotSupportedException();
        public void SetOnline(int characterId) => throw new NotSupportedException();
        public void SetOffline(int characterId) => throw new NotSupportedException();
        public void SaveLocation(CharacterRecord character, int online) => throw new NotSupportedException();
        public void SaveSnapshot(CharacterRecord character, int online, IReadOnlyList<StatRecord> stats) => throw new NotSupportedException();
    }

    sealed class Storage : ICharacterCoalesceCommit
    {
        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }
    }

    internal sealed class Logger : IZoneLogger
    {
        readonly ConcurrentQueue<string> _problems = new();
        internal string Problems => string.Join(Environment.NewLine, _problems);
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) => _problems.Enqueue(message);
        public void Error(string message) => _problems.Enqueue(message);
        public void Error(Exception exception, string message) => _problems.Enqueue(message + " " + exception.GetType().Name);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { }
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?> Handler = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);
    }

    static T Fake<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    static object Get(object target, string name) => Field(target.GetType(), name).GetValue(target)!;

    static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

    static FieldInfo Field(Type type, string name)
    {
        for (Type? at = type; at != null; at = at.BaseType)
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is FieldInfo field)
                return field;
        throw new MissingFieldException(type.Name, name);
    }
}
