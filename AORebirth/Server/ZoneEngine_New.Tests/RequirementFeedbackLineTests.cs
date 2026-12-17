namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Core.GameData;
using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Inventory.Dat;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Bugs #890 and #671: a refused item use named its failing checks in raw stat terms ("Requirements not met:
/// SelectedTargetType 16 (needs no flag 0x10)", "WaitState 0 (needs = 2), target must be your pet"). Each check now
/// goes out as the client's own line where it has one. The templates are items.dat's own (AO_REBIRTH_GAMEDATA_PATH): the
/// Health and Nano Stim 291043 and the Health and Nano Recharger 291082. The refusal is driven as ItemUseService drives
/// it: the template refuses the use, then RequirementFeedback is called with the same readers.
/// </summary>
[TestClass]
public sealed class RequirementFeedbackLineTests
{
    const int HealthAndNanoStim = 291043;
    const int HealthAndNanoRecharger = 291082;
    const int ImprovedAnticipationOfRetaliationCrystal = 302189;
    const int MetaPhysicistNanodeck = 270763;
    const int ProfessionNanodeckFlag = 0x40;
    const int MetaPhysicistProfession = 12;

    // Category 110 lines (text.mdb).
    const int TargetMustBePlayerCharacter = 37657666;   // "Target must be player character."
    const int TargetMustBeSitting = 248158311;          // "Target must be sitting on ground in order to perform this action."
    const int TargetIsNotYourPet = 90448100;            // "Target is not your pet."
    const int ProfessionNanodeckRequired = 227798683;   // "This action requires that you are wielding your profession's Nanodeck!"
    const int StatAtLeast = 147700404;                  // "%s %s is required to be at least %d!"

    /// <summary>#890: a stim used on a monster gets the client's "Target must be player character." and no raw stat line.</summary>
    [TestMethod]
    public void AStimUsedOnAMonsterSaysTheTargetMustBeAPlayerCharacter()
    {
        ItemTemplate stim = RealTemplate(HealthAndNanoStim);
        using var world = new World();
        Player user = world.Player(1, firstAid: 100);
        NpcCharacter monster = world.Monster(2);
        user.SetTarget(monster.Identity);

        Assert.IsFalse(UseIsAllowed(stim, user, monster), "a stim is refused on a monster");
        Use(stim, user, monster);

        CollectionAssert.AreEqual(new[] { TargetMustBePlayerCharacter }, world.FeedbackIds(user));
        Assert.AreEqual(0, world.PlainLines(user).Length, "no raw stat line: " + string.Join(" | ", world.PlainLines(user)));
    }

    /// <summary>The same stim on a player passes and says nothing.</summary>
    [TestMethod]
    public void AStimUsedOnAPlayerPasses()
    {
        ItemTemplate stim = RealTemplate(HealthAndNanoStim);
        using var world = new World();
        Player user = world.Player(1, firstAid: 100);
        Player friend = world.Player(2, firstAid: 0);
        user.SetTarget(friend.Identity);

        Assert.IsTrue(UseIsAllowed(stim, user, friend));
        Use(stim, user, friend);

        Assert.AreEqual(0, world.Session(user).Sent.Count);
    }

    /// <summary>
    /// #671: a standing user and a sitting teammate. The user must sit: that is said in plain words (the client has no
    /// line for the user's own sitting), without the raw "WaitState 0 (needs = 2)" and without the pet alternative.
    /// </summary>
    [TestMethod]
    public void ARechargerUsedStandingSaysYouMustBeSittingAndNotThePetAlternative()
    {
        ItemTemplate recharger = RealTemplate(HealthAndNanoRecharger);
        using var world = new World();
        Player user = world.Player(1, firstAid: 100, treatment: 100);
        Player teammate = world.Player(2, firstAid: 0);
        teammate.Stats.Set(CharacterStat.WaitState, 2, StatDetail.Base);
        user.SetTarget(teammate.Identity);

        Assert.IsFalse(UseIsAllowed(recharger, user, teammate), "a standing user cannot use the recharger");
        Use(recharger, user, teammate);

        string[] plain = world.PlainLines(user);
        Assert.AreEqual(1, plain.Length, string.Join(" | ", plain));
        Assert.AreEqual("Requirements not met: you must be sitting", plain[0]);
        CollectionAssert.DoesNotContain(world.FeedbackIds(user), TargetIsNotYourPet, "the pet is the other way of passing");
        Assert.IsFalse(plain[0].Contains("WaitState", StringComparison.Ordinal));
    }

    /// <summary>Sitting down, the same use passes and says nothing.</summary>
    [TestMethod]
    public void ARechargerUsedSittingOnASittingTeammatePasses()
    {
        ItemTemplate recharger = RealTemplate(HealthAndNanoRecharger);
        using var world = new World();
        Player user = world.Player(1, firstAid: 100, treatment: 100);
        Player teammate = world.Player(2, firstAid: 0);
        user.Stats.Set(CharacterStat.WaitState, 2, StatDetail.Base);
        teammate.Stats.Set(CharacterStat.WaitState, 2, StatDetail.Base);
        user.SetTarget(teammate.Identity);

        Assert.IsTrue(UseIsAllowed(recharger, user, teammate));
        Use(recharger, user, teammate);

        Assert.AreEqual(0, world.Session(user).Sent.Count);
    }

    /// <summary>
    /// #1107: the recharger needs Treatment or First Aid. A sitting user with the Treatment and no First Aid, the kit
    /// aimed at a selected teammate who stands, is told only that the target must sit: not "Your First Aid is required to
    /// be at least ...!", a check whose Or passed.
    /// </summary>
    [TestMethod]
    public void ARechargerOnAStandingTeammateNamesOnlyTheSittingNotTheFirstAidTheTreatmentCovers()
    {
        ItemTemplate recharger = RealTemplate(HealthAndNanoRecharger);
        using var world = new World();
        Player user = world.Player(1, firstAid: 0, treatment: 100);
        Player teammate = world.Player(2, firstAid: 0);
        user.Stats.Set(CharacterStat.WaitState, 2, StatDetail.Base);
        user.SetTarget(teammate.Identity);

        Assert.IsFalse(UseIsAllowed(recharger, user, teammate), "the selected teammate stands");
        Use(recharger, user, teammate);

        CollectionAssert.AreEqual(new[] { TargetMustBeSitting }, world.FeedbackIds(user));
        Assert.AreEqual(0, world.PlainLines(user).Length, string.Join(" | ", world.PlainLines(user)));
    }

    /// <summary>With neither skill, both sides of the Or are named, and a sitting teammate adds nothing.</summary>
    [TestMethod]
    public void ARechargerWithNeitherTreatmentNorFirstAidNamesBoth()
    {
        ItemTemplate recharger = RealTemplate(HealthAndNanoRecharger);
        using var world = new World();
        Player user = world.Player(1, firstAid: 0, treatment: 0);
        Player teammate = world.Player(2, firstAid: 0);
        user.Stats.Set(CharacterStat.WaitState, 2, StatDetail.Base);
        teammate.Stats.Set(CharacterStat.WaitState, 2, StatDetail.Base);
        user.SetTarget(teammate.Identity);

        Assert.IsFalse(UseIsAllowed(recharger, user, teammate));
        Use(recharger, user, teammate);

        CollectionAssert.AreEqual(new[] { StatAtLeast, StatAtLeast }, world.FeedbackIds(user), "Treatment and First Aid");
        Assert.AreEqual(0, world.PlainLines(user).Length, string.Join(" | ", world.PlainLines(user)));
    }

    /// <summary>Lines the client has for the remaining checks: a target that must sit, a target that must be your pet.</summary>
    [TestMethod]
    public void TargetSittingAndPetChecksUseTheClientsLines()
    {
        using var world = new World();
        Player user = world.Player(1, firstAid: 0);

        RequirementFeedback.SendUnmet(user,
        [
            new UnmetRequirement(new ItemRequirement { StatNumber = (int)CharacterStat.WaitState, Operator = (int)Operator.EqualTo, Value = 2 }, 0, OnTarget: true)
        ]);
        CollectionAssert.AreEqual(new[] { TargetMustBeSitting }, world.FeedbackIds(user));
        world.Session(user).Sent.Clear();

        RequirementFeedback.SendUnmet(user,
        [
            new UnmetRequirement(new ItemRequirement { Operator = (int)Operator.MustBeCastersPet }, 0, OnTarget: false)
        ]);
        CollectionAssert.AreEqual(new[] { TargetIsNotYourPet }, world.FeedbackIds(user), "alone, the pet check is what stopped the use");
        Assert.AreEqual(0, world.PlainLines(user).Length);
    }

    /// <summary>
    /// #990: a Meta-Physicist with the skills but no profession nanodeck uploads Improved Anticipation of Retaliation
    /// 302189 ([NanoFocusLevel BitAnd 0x40]). The client's own nanodeck line goes out, not "NanoFocusLevel 0 (needs flag 0x40)".
    /// </summary>
    [TestMethod]
    public void ACrystalUploadWithoutTheProfessionNanodeckSaysToWieldIt()
    {
        ItemTemplate crystal = RealTemplate(ImprovedAnticipationOfRetaliationCrystal);
        using var world = new World();
        Player user = MetaPhysicist(world);

        Assert.IsFalse(UseIsAllowed(crystal, user, user), "the crystal needs the worn profession nanodeck");
        Use(crystal, user, user);

        CollectionAssert.AreEqual(new[] { ProfessionNanodeckRequired }, world.FeedbackIds(user));
        Assert.AreEqual(0, world.PlainLines(user).Length, "no raw stat line: " + string.Join(" | ", world.PlainLines(user)));
    }

    /// <summary>Wearing the Meta-Physicist Nanodeck 270763 (OnWear SetFlag NanoFocusLevel bit 6), the same upload passes.</summary>
    [TestMethod]
    public void ACrystalUploadWithTheProfessionNanodeckWornPasses()
    {
        ItemTemplate crystal = RealTemplate(ImprovedAnticipationOfRetaliationCrystal);
        ItemTemplate deck = RealTemplate(MetaPhysicistNanodeck);
        using var world = new World();
        Player user = MetaPhysicist(world);

        WearBonusApplier.ApplyItem(new Item { LowId = deck.Id, HighId = deck.Id, Quality = 1, Definition = deck }, includeWield: true,
            user.Stats);

        Assert.AreEqual(ProfessionNanodeckFlag, user.Stats.Get(CharacterStat.NanoFocusLevel) & ProfessionNanodeckFlag);
        Assert.IsTrue(UseIsAllowed(crystal, user, user));
        Use(crystal, user, user);

        Assert.AreEqual(0, world.Session(user).Sent.Count);
    }

    /// <summary>A Meta-Physicist with the crystal's skills (Psychological Modification and Sensory Improvement 1150).</summary>
    static Player MetaPhysicist(World world)
    {
        Player user = world.Player(1, firstAid: 0);
        user.Stats.Set(CharacterStat.Profession, MetaPhysicistProfession, StatDetail.Base);
        user.Stats.Set(CharacterStat.PsychologicalModification, 1150, StatDetail.Base);
        user.Stats.Set(CharacterStat.SensoryImprovement, 1150, StatDetail.Base);
        return user;
    }

    /// <summary>What ItemUseService checks before it sends feedback (Item.CanBeginUse's requirement test).</summary>
    static bool UseIsAllowed(ItemTemplate template, Player user, Character target)
        => template.MeetsActionRequirements(stat => user.Stats.Get(stat), ActionType.ToUse,
            ItemTemplate.WithActionTarget(user.ResolvePerkRequirement, user, target),
            stat => target.Stats.Get(stat),
            ItemTemplate.WithActionTarget(target.ResolveRequirement, user, target));

    /// <summary>ItemUseService's refusal feedback, with its readers.</summary>
    static void Use(ItemTemplate template, Player user, Character target)
        => RequirementFeedback.SendIfUnmet(user, template, ActionType.ToUse,
            resolve: ItemTemplate.WithActionTarget(user.ResolvePerkRequirement, user, target),
            getTargetStat: stat => target.Stats.Get(stat),
            resolveTarget: ItemTemplate.WithActionTarget(target.ResolveRequirement, user, target));

    /// <summary>One items.dat template; Inconclusive without the private GameData.</summary>
    static ItemTemplate RealTemplate(int id)
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        string path = string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, "items.dat");
        if (!File.Exists(path))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData (items.dat).");

        DatItemTemplate? entry = ItemsDatReader.Read(path).FirstOrDefault(entry => entry.ID == id);
        if (entry == null)
            Assert.Inconclusive("items.dat has no template " + id + ".");
        return DatItemMapper.ToTemplate(entry, entry.Name ?? string.Empty);
    }

    /// <summary>A playfield with a dynel registry, so a selection resolves (Player.SetTarget) as in the engine.</summary>
    sealed class World : IDisposable
    {
        readonly ServiceProvider _services = new ServiceCollection().AddSingleton(new DynelRegistry()).BuildServiceProvider();
        readonly Playfield _playfield;
        readonly Dictionary<Player, Session> _sessions = new(ReferenceEqualityComparer.Instance);
        readonly Items _items = new();

        internal World()
        {
            _playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
            typeof(Playfield).GetField("<Identity>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(_playfield, new Identity { Type = IdentityType.Playfield2, Instance = 800 });
            typeof(Playfield).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(_playfield, _services);
        }

        internal Player Player(int instance, int firstAid, int treatment = 0)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, new Logger(), _items)
            {
                FirstName = "Medic" + instance
            };
            player.Inventory.Apply(new CharacterHydrationResult(), instance, _items);
            player.Stats.Set(CharacterStat.FirstAid, firstAid, StatDetail.Base);
            player.Stats.Set(CharacterStat.Treatment, treatment, StatDetail.Base);
            player.Stats.Set(CharacterStat.WaitState, 0, StatDetail.Base);
            player.EnterOnline(session);
            Place(player);
            _sessions[player] = session;
            session.Sent.Clear();
            return player;
        }

        internal NpcCharacter Monster(int instance)
        {
            var npc = new NpcCharacter(new Identity { Type = IdentityType.SimpleChar, Instance = instance }, _items) { Name = "Leet" };
            npc.Stats.Set(CharacterStat.WaitState, 0);
            Place(npc);
            return npc;
        }

        internal Session Session(Player player) => _sessions[player];

        /// <summary>The category 110 client lines sent to <paramref name="player"/>, plain and formatted alike, in order.</summary>
        internal int[] FeedbackIds(Player player)
        {
            var ids = new List<int>();
            foreach (MessageBody body in Session(player).Sent)
            {
                if (body is FeedbackMessage feedback)
                    ids.Add(feedback.MessageId);
                else if (body is FormatFeedbackMessage formatted && TryFormattedId(formatted.Message, out int id)
                    && id != ClientFeedback.PlainText)
                    ids.Add(id);
            }
            return ids.ToArray();
        }

        /// <summary>The plain server text sent to <paramref name="player"/> (110/PlainText): each line's text.</summary>
        internal string[] PlainLines(Player player)
        {
            // "~&" category id, then 's' + (length + 1) + text, then the closing '~'.
            string head = Head(ClientFeedback.PlainText) + "s";
            return Session(player).Sent.OfType<FormatFeedbackMessage>()
                .Where(message => message.Message.StartsWith(head, StringComparison.Ordinal))
                .Select(message => message.Message[(head.Length + 1)..^1])
                .ToArray();
        }

        /// <summary>The message id of a "~&amp;" formatted text, among the lines these tests expect.</summary>
        static bool TryFormattedId(string message, out int id)
        {
            foreach (int candidate in new[] { TargetMustBePlayerCharacter, TargetMustBeSitting, TargetIsNotYourPet, ProfessionNanodeckRequired, StatAtLeast,
                         ClientFeedback.PlainText, ClientFeedback.CheckItemRequirements })
            {
                if (message.StartsWith(Head(candidate), StringComparison.Ordinal))
                {
                    id = candidate;
                    return true;
                }
            }

            Assert.Fail("an unexpected formatted line: " + message);
            id = -1;
            return false;
        }

        /// <summary>"~&amp;" + category + id: FormatText of the id with no arguments, without its closing '~'.</summary>
        static string Head(int messageId) => ClientFeedback.FormatText(messageId)[..^1];

        void Place(Character character)
        {
            character.Playfield = _playfield;
            _services.GetRequiredService<DynelRegistry>().Register(character);
        }

        public void Dispose() => _services.Dispose();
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
        public void Send(MessageBody body, int sender, int receiver) { }
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
    }

    sealed class Logger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) => throw new AssertFailedException(message);
        public void Error(Exception exception, string message) => throw new AssertFailedException(message + ": " + exception, exception);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Items : IItemBuilder
    {
        public Item Create(int lowId, int highId, int quality, AORebirth.Enums.ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null)
            => new()
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount, InstanceId = instanceId,
                Identity = identity ?? Identity.None, Definition = CreateTemplate(lowId, highId, quality)
            };

        public Item CreateWithNewInstance(int lowId, int highId, int quality, AORebirth.Enums.ItemSource source, int stackCount = 1)
            => Create(lowId, highId, quality, source, stackCount);

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item) => throw new NotSupportedException();
    }
}
