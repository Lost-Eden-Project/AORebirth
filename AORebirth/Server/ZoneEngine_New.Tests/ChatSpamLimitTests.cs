namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using LostEden.Protocol.Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Chat;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Helpers;
using ZoneEngine_New.Core.Playfield;

/// <summary>Vicinity chat had no limit, unlike every other channel, and its links and length were passed on as sent.</summary>
[TestClass]
public sealed class ChatSpamLimitTests
{
    [TestMethod]
    public void TwentyLinesAtOnceThenFourASecond()
    {
        var limit = new RateLimit(20, 4);
        Assert.AreEqual(20, Enumerable.Range(0, 100).Count(_ => limit.TryTake(0)));
        Assert.AreEqual(4, Enumerable.Range(0, 100).Count(_ => limit.TryTake(1_000)));
        Assert.AreEqual(20, Enumerable.Range(0, 100).Count(_ => limit.TryTake(3_600_000)), "a quiet hour saves up no more than one burst");
        Assert.AreEqual(0, Enumerable.Range(0, 100).Count(_ => limit.TryTake(0)), "a clock that steps back gives nothing");
    }

    [TestMethod]
    public void AVicinityLineIsLimitedShortenedToNothingAndCleaned()
    {
        var link = new Link();
        var relay = new VicinityChatRelay(link, new StubLogger());
        Player speaker = TestWorld.CreatePlayer(1);
        var playfield = (Playfield)RuntimeHelpers.GetUninitializedObject(typeof(Playfield));
        using ServiceProvider services = new ServiceCollection().AddSingleton(new DynelRegistry()).BuildServiceProvider();
        typeof(Playfield).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playfield, services);
        speaker.Playfield = playfield;

        relay.Relay(speaker, new TextMessage { Text = new string('x', VicinityChatRelay.MaxLineLength + 1) });
        Assert.AreEqual(0, link.Lines.Count);
        relay.Relay(speaker, new TextMessage { Text = "<a href='chatcmd:///camp'>x</a>" });
        Assert.AreEqual("(a href='chatcmd:///camp'>x</a>", link.Lines.Single());

        // The chat server decides per listener whether a panel may be shown, so it must get there.
        const string Shared = "<a href=\"lepanel://v1z/Ab\">p</a> <a href=\"lepins://v1z/Ab\">m</a>";
        relay.Relay(speaker, new TextMessage { Text = Shared });
        Assert.AreEqual(Shared, link.Lines.Last());

        for (int i = 0; i < 100; i++)
            relay.Relay(speaker, new TextMessage { Text = "spam" });
        Assert.IsTrue(link.Lines.Count is >= 20 and <= 22, link.Lines.Count.ToString());
    }

    sealed class Link : IChatEngineLink
    {
        internal readonly List<string> Lines = new();
        public void Start() { }
        public bool SendChatCommand(int characterId, string command) => true;
        public bool SendVicinity(int senderId, string? senderName, byte messageType, string text, IReadOnlyList<int> recipients)
        {
            Lines.Add(text);
            return true;
        }
        public bool SendAnonymousVicinity(string text, IReadOnlyList<int> recipients, byte[]? blob = null) => true;
        public bool SendOrganizationMessage(int organizationId, string text) => true;
        public void Dispose() { }
    }
}
