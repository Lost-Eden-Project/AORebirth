using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using AORebirth.Core.Security;
using ChatEngine.CoreServer;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ChatClient = ChatEngine.CoreClient.Client;

namespace ZoneEngine_New.Tests;

/// <summary>The GM PIN on a chat connection, which needs only the account's password.</summary>
public sealed partial class ChatNetworkTests
{
    const string StaffPinRoles = "{\"schemaVersion\":1,\"roles\":{\"gm\":{\"gmLevel\":2,\"permissions\":[\"*\"]}}}";

    /// <summary>
    /// EXPLOIT guard: a PIN typed in a tell or a private group went to whoever it was addressed to, and into the chat log.
    /// The connection's roles give nothing until the PIN is right.
    /// </summary>
    [TestMethod]
    public void AStaffPinTypedInChatUnlocksThisConnectionAndReachesNobody()
    {
        using var pin = new PinnedChat(held: ["gm"]);
        ChatWorld world = pin.World;
        Assert.IsTrue(world.Sender.Character.Access.Locked);
        Assert.AreEqual(0, world.Sender.Character.CharacterGMLevel);

        world.Sender.Feed(TellFrame(RecipientId, ".pin 111222"));
        pin.WaitForChecks(1);
        Assert.IsTrue(world.Sender.Character.Access.Locked);

        SetGroup(world.Sender, SenderId);
        SetGroup(world.Recipient, SenderId);
        foreach (string slip in new[] { ".pni 482913", "pin 482913", "482913", "pin482913", ".pin482913", "/pim 482913", "pin change 482913 555666" })
        {
            world.Sender.Feed(TellFrame(RecipientId, slip));
            world.Sender.Feed(PrivateGroupFrame(SenderId, slip));
        }

        world.Sender.Feed(PrivateGroupFrame(SenderId, ".pin 482913"));
        pin.WaitForChecks(2);
        Assert.IsTrue(SpinWait.SpinUntil(() => !world.Sender.Character.Access.Locked, 5000));
        Assert.AreEqual(2, world.Sender.Character.CharacterGMLevel);
        Assert.AreEqual(0, world.Recipient.Sent.Count, "Nobody else sees any of it.");
        Assert.IsFalse(world.Sender.Sent.Any(packet => Encoding.UTF8.GetString(packet).Contains("482913", StringComparison.Ordinal)));

        // The unlock is this connection's: the next one starts locked.
        ChatClient next = world.Client(SenderId, "HelpbotFixture");
        System.Reflection.PropertyInfo locked = typeof(ChatClient).GetProperty("StaffRolesLocked",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Assert.IsFalse((bool)locked.GetValue(world.Sender)!);
        Assert.IsTrue((bool)locked.GetValue(next)!);
    }

    [TestMethod]
    public void AnAccountWithoutAPinChoosesItInChat()
    {
        using var pin = new PinnedChat(held: ["gm"]) { HasPin = false };
        CapturingClient sender = pin.World.Sender;
        bool Told(string text) => SpinWait.SpinUntil(
            () => sender.Sent.ToArray().Any(packet => Encoding.UTF8.GetString(packet).Contains(text, StringComparison.Ordinal)), 5000);

        sender.Feed(TellFrame(RecipientId, ".pin"));
        Assert.IsTrue(Told("You have no GM PIN yet"));
        Assert.AreEqual(0, pin.Checks);
        Assert.IsTrue(sender.Character.Access.Locked);

        sender.Feed(TellFrame(RecipientId, ".pin 482913"));
        Assert.IsTrue(Told("New GM PIN set"));
        Assert.IsFalse(sender.Character.Access.Locked);
        StringAssert.StartsWith(pin.SetBy, "gm:");
        Assert.AreEqual(0, pin.World.Recipient.Sent.Count);
        Assert.IsFalse(Encoding.UTF8.GetString(sender.Sent.SelectMany(packet => packet).ToArray()).Contains("482913", StringComparison.Ordinal));
    }

    /// <summary>EXPLOIT guard: a PIN replaced because someone knew it ends that someone's chat unlock too.</summary>
    [TestMethod]
    public void AReplacedPinLocksTheChatConnectionThatUsedTheOldOne()
    {
        using var pin = new PinnedChat(held: ["gm"]);
        CapturingClient sender = pin.World.Sender;
        sender.Feed(TellFrame(RecipientId, ".pin 482913"));
        Assert.IsTrue(SpinWait.SpinUntil(() => !sender.Character.Access.Locked, 5000));
        pin.Sweep();
        Assert.IsFalse(sender.Character.Access.Locked);
        pin.CurrentHash = "another";
        pin.Sweep();
        Assert.IsTrue(sender.Character.Access.Locked);
    }

    [TestMethod]
    public void AnAccountWithoutRolesSaysPinLinesLikeAnyOther()
    {
        using var pin = new PinnedChat(held: []);
        pin.World.Sender.Feed(TellFrame(RecipientId, "482913"));
        AssertTells(pin.World, "482913");
        Assert.AreEqual(0, pin.Checks);
    }

    /// <summary>EXPLOIT guard: the sweep that applies role changes does not unlock a connection.</summary>
    [TestMethod]
    public void ARoleSweepKeepsALockedConnectionLocked()
    {
        using var pin = new PinnedChat(held: ["gm"]);
        ChatEngine.CoreClient.Character.RoleCatalog = StaffRoleCatalog.Parse(StaffPinRoles.Replace("2", "3"), "edited");
        typeof(ChatServer).GetMethod("RefreshAccess", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(pin.World.Server, [pin.World.Sender, ChatEngine.CoreClient.Character.RoleCatalog, new[] { "gm" }]);
        Assert.IsTrue(pin.World.Sender.Character.Access.Locked);
        Assert.AreEqual(0, pin.World.Sender.Character.CharacterGMLevel);
    }

    /// <summary>A sender holding <c>held</c>, with the PIN 482913 needed.</summary>
    sealed class PinnedChat : IDisposable
    {
        readonly bool _required = StaffPin.Required;
        readonly StaffRoleCatalog _catalog = ChatEngine.CoreClient.Character.RoleCatalog;
        readonly Type _entry = typeof(ChatServer).Assembly.GetType("ChatEngine.CoreServer.StaffPinEntry")!;
        readonly object _check;
        readonly object _roles;
        readonly object _isCurrent;
        readonly object _hasPin;

        public bool HasPin { get; set; } = true;

        public string? SetBy { get; private set; }

        public string CurrentHash { get; set; } = "hash";

        int _checks;

        public PinnedChat(string[] held)
        {
            StaffPin.Required = true;
            _check = Field("Check").GetValue(null)!;
            _roles = Field("RolesOf").GetValue(null)!;
            Field("Check").SetValue(null, (Func<string, string, string, StaffPinResult>)((account, typed, by) =>
            {
                Interlocked.Increment(ref _checks);
                if (!HasPin)
                {
                    HasPin = true;
                    SetBy = by;
                    return new StaffPinResult(StaffPinOutcome.Correct, 0, 0, "hash", isFirst: true);
                }

                return typed == "482913" ? new StaffPinResult(StaffPinOutcome.Correct, 0, 0, "hash") : new StaffPinResult(StaffPinOutcome.Wrong, 1, 0);
            }));
            _hasPin = Field("HasPin").GetValue(null)!;
            Field("HasPin").SetValue(null, (Func<string, bool>)(_ => HasPin));
            _isCurrent = Field("IsCurrent").GetValue(null)!;
            Field("IsCurrent").SetValue(null, (Func<string, string, bool>)((_, hash) => hash == CurrentHash));
            Field("RolesOf").SetValue(null, (Func<int, IReadOnlyList<string>>)(_ => held));
            World = new ChatWorld();
            // After the server, which loads the shipped roles.
            ChatEngine.CoreClient.Character.RoleCatalog = StaffRoleCatalog.Parse(StaffPinRoles, "test");
            World.Sender.Character.Access = ChatEngine.CoreClient.Character.RoleCatalog.Resolve(held, locked: true);
        }

        System.Reflection.FieldInfo Field(string name)
            => _entry.GetField(name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

        public ChatWorld World { get; }

        public void Sweep() => typeof(ChatServer).GetMethod("SweepRolesAndPins",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, [typeof(bool)])!.Invoke(World.Server, [true]);

        public int Checks => Volatile.Read(ref _checks);

        public void WaitForChecks(int count) => Assert.IsTrue(SpinWait.SpinUntil(() => Checks == count, 5000), "checks: " + Checks);

        public void Dispose()
        {
            World.Dispose();
            Field("Check").SetValue(null, _check);
            Field("RolesOf").SetValue(null, _roles);
            Field("IsCurrent").SetValue(null, _isCurrent);
            Field("HasPin").SetValue(null, _hasPin);
            StaffPin.Required = _required;
            ChatEngine.CoreClient.Character.RoleCatalog = _catalog;
        }
    }
}
