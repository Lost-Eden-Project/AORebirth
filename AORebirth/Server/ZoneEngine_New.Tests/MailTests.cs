namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using AORebirth.Enums;
using AORebirth.Interfaces.Persistence.Characters;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Configuration;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Mail;
using ZoneEngine_New.Core.MessageHandlers;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Trade;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Mail on the players' path: a Mail Terminal is used, the mailbox opened, letters sent with credits, items and cash on
/// delivery, read, emptied, deleted and returned, through <see cref="MailMessageHandler"/> exactly as the engine runs it
/// (the message on the tick, the commit in the acting character's write-behind lane), against a memory database that
/// refuses what the MySQL DAO refuses (<c>WriteMail</c>). Every test ends with storage equal to memory, and fails if an
/// item could be duplicated, lost or reminted, credits made or lost, or a letter emptied twice.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class MailTests
{
    const int AliceId = 201;
    const int BobId = 202;
    const int CarolId = 203;
    const int GhostId = 204;
    const int PlayfieldId = 1;
    const int StartCash = 10_000_000;
    const int Postage = 200_000;
    static readonly int TerminalId = unchecked((int)0xC0010C0C);

    [TestMethod]
    public void UsingTheTerminalOpensTheMailboxAndNothingWorksAwayFromIt()
    {
        using var rig = new Rig();
        Player bob = rig.Bob;
        bob.Position = new Vector3(200, 10, 200);
        rig.Handle(bob, new MailMessage { Identity = bob.Identity, Action = MailAction.OpenOrRequest });
        Assert.AreEqual(0, rig.Sent<MailMessage>(bob).Count(), "no mailbox away from a terminal");

        Assert.IsFalse(rig.Terminal.TryUse(bob), "out of reach");
        bob.Position = new Vector3(101, 10, 100);
        Assert.IsTrue(rig.Terminal.TryUse(bob), "the use is acknowledged, which opens the client's mail window");
        Assert.AreEqual(0, rig.Open(bob).Count);

        bob.Position = new Vector3(200, 10, 200);
        Item sword = rig.Give(bob, 0x41, 1000);
        rig.Send(bob, "Alice", item: sword);
        Assert.AreEqual(StartCash, rig.Cash(bob), "nothing is sent from out of reach");
        Assert.IsTrue(bob.Inventory.Inventory.Content.ContainsKey(0x41));
        rig.Store();
        Assert.AreEqual(0, rig.Db.Mail.Count);
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void ALetterWithAnItemAndCreditsKeepsTheItemsInstanceAndTheRecipientTakesItOnce()
    {
        using var rig = new Rig();
        Item sword = rig.Give(rig.Alice, 0x41, 1000);
        int instance = sword.InstanceId;

        rig.Send(rig.Alice, "bob", subject: "For you", body: "Line one\r\nline two", item: sword, credits: 5_000);
        Assert.AreEqual(StartCash - Postage - 5_000, rig.Cash(rig.Alice), "postage and the credits once");
        Assert.IsFalse(rig.Alice.Inventory.Inventory.Content.ContainsKey(0x41));
        Assert.IsTrue(rig.Sent<CharacterActionMessage>(rig.Alice).Any(m => m.Action == CharacterActionType.DeleteItem && m.Target.Instance == 0x41));
        MailMessage accepted = rig.Sent<MailMessage>(rig.Alice).Last(m => m.Action == MailAction.SendAccepted);
        Assert.AreEqual((short)MailAction.SendMail, accepted.EchoAction);
        Assert.AreEqual(0, rig.Db.Mail.Count, "nothing is stored before the sender's lane runs");

        rig.Store();
        MailDb.Letter stored = rig.Db.Mail[accepted.AcceptedMailId];
        Assert.AreEqual((BobId, AliceId, 5_000L, 0L, instance), (stored.Recipient, stored.Sender, stored.Credits, stored.Cod, stored.Item));
        Assert.AreEqual("Line one\nline two", stored.Body);
        Assert.AreEqual(((int)IdentityType.MailTerminal, accepted.AcceptedMailId, 0), (rig.Db.Items[instance].Type, rig.Db.Items[instance].Instance, rig.Db.Items[instance].Slot));
        Assert.AreEqual(StartCash - Postage - 5_000, rig.Db.Cash[AliceId]);
        rig.AssertStorageMatchesMemory();

        List<MailEntry> list = rig.Open(rig.Bob);
        MailEntry row = list.Single();
        Assert.AreEqual("Alice", row.From);
        Assert.AreEqual(0x7C, row.Flags, "unread and holding something");
        Assert.AreEqual(int.MaxValue, row.ExpiresUnix, "a letter that holds something does not expire");

        MailEntry detail = rig.Read(rig.Bob, row.MailId);
        Assert.AreEqual(5_000, detail.Credits);
        Assert.AreEqual(1000, detail.ItemLowId);
        Assert.AreEqual(0, rig.Bob.Stats.GetOrZero(CharacterStat.UnreadMailCount, StatDetail.Base), "reading leaves no unread mail");

        rig.Take(rig.Bob, row.MailId);
        Item taken = rig.Bob.Inventory.Inventory.Content.Values.Single();
        Assert.AreEqual(instance, taken.InstanceId, "the same instance, never reminted");
        Assert.AreEqual(StartCash + 5_000, rig.Cash(rig.Bob));
        Assert.AreEqual(0x7F, rig.Sent<MailMessage>(rig.Bob).Last(m => m.Action == MailAction.UpdateMailFlags).Flags);

        // A second Take All before or after the first is stored gives nothing.
        rig.Take(rig.Bob, row.MailId);
        rig.Store();
        rig.Take(rig.Bob, row.MailId);
        Assert.AreEqual(1, rig.Bob.Inventory.Inventory.Content.Count);
        Assert.AreEqual(StartCash + 5_000, rig.Cash(rig.Bob));
        MailDb.Letter emptied = rig.Db.Mail[row.MailId.AsId()];
        Assert.AreEqual((0L, 0L, 0, true), (emptied.Credits, emptied.Cod, emptied.Item, emptied.Read));
        rig.AssertStorageMatchesMemory();
        rig.AssertNothingLostOrMade(items: 1);
    }

    [TestMethod]
    public void AStaleMailboxReadNeverPutsBackWhatWasTaken()
    {
        using var rig = new Rig();
        Item sword = rig.Give(rig.Alice, 0x41, 1000);
        rig.Send(rig.Alice, "Bob", item: sword, credits: 7_000);
        rig.Store();
        ulong mail = rig.Open(rig.Bob).Single().MailId;

        // Something arrives, so the next open reads storage again; that read is held off the tick...
        rig.Send(rig.Carol, "Bob", subject: "Hi");
        rig.Store();
        rig.DeferBackground = true;
        rig.Handle(rig.Bob, new MailMessage { Identity = rig.Bob.Identity, Action = MailAction.OpenOrRequest });
        // ...while the letter is emptied, before its write stores.
        rig.DeferBackground = false;
        rig.Take(rig.Bob, mail);
        rig.RunDeferred();
        rig.Take(rig.Bob, mail);
        Assert.AreEqual(StartCash + 7_000, rig.Cash(rig.Bob), "the credits once");
        Assert.AreEqual(1, rig.Bob.Inventory.Inventory.Content.Count, "the item once");

        // Opening again while the take is outstanding never reads storage over it.
        rig.Open(rig.Bob);
        rig.Take(rig.Bob, mail);
        Assert.AreEqual(1, rig.Bob.Inventory.Inventory.Content.Count);

        rig.Store();
        List<MailEntry> list = rig.Open(rig.Bob);
        Assert.AreEqual(2, list.Count, "Carol's letter arrives with the next read");
        rig.Take(rig.Bob, mail);
        rig.Store();
        Assert.AreEqual(StartCash + 7_000, rig.Cash(rig.Bob));
        rig.AssertStorageMatchesMemory();
        rig.AssertNothingLostOrMade(items: 1);
    }

    [TestMethod]
    public void CashOnDeliveryChargesTheReaderAndPaysTheSenderInALetterThatCannotBeReturned()
    {
        using var rig = new Rig();
        Item gem = rig.Give(rig.Alice, 0x41, 2000);
        rig.Send(rig.Alice, "Bob", item: gem, credits: -250_000);
        Assert.AreEqual(StartCash - Postage, rig.Cash(rig.Alice), "a charge costs the sender only the postage");
        rig.Store();

        ulong mail = rig.Open(rig.Bob).Single().MailId;
        Assert.AreEqual(-250_000, rig.Read(rig.Bob, mail).Credits, "the charge shows as negative credits");
        rig.Take(rig.Bob, mail);
        Assert.AreEqual(StartCash - 250_000, rig.Cash(rig.Bob));
        Assert.AreEqual(gem.InstanceId, rig.Bob.Inventory.Inventory.Content.Values.Single().InstanceId);
        rig.Store();
        Assert.IsTrue(rig.Text(rig.Alice).Contains("You have new mail", StringComparison.Ordinal), "the sender hears of the payment");

        MailEntry payment = rig.Open(rig.Alice).Single();
        Assert.AreEqual("Bob", payment.From);
        Assert.AreEqual(250_000, rig.Read(rig.Alice, payment.MailId).Credits);
        rig.Return(rig.Alice, payment.MailId);
        Assert.AreEqual(1, rig.Open(rig.Alice).Count, "a payment is never returned");
        rig.Take(rig.Alice, payment.MailId);
        rig.Store();
        Assert.AreEqual(StartCash - Postage + 250_000, rig.Cash(rig.Alice));
        rig.AssertStorageMatchesMemory();
        rig.AssertNothingLostOrMade(items: 1);
    }

    [TestMethod]
    public void ACashOnDeliveryLetterTheReaderCannotPayStaysWhole()
    {
        using var rig = new Rig();
        Item gem = rig.Give(rig.Alice, 0x41, 2000);
        rig.Send(rig.Alice, "Bob", item: gem, credits: -(StartCash + 1));
        rig.Store();
        ulong mail = rig.Open(rig.Bob).Single().MailId;
        rig.Take(rig.Bob, mail);
        Assert.AreEqual(StartCash, rig.Cash(rig.Bob));
        Assert.AreEqual(0, rig.Bob.Inventory.Inventory.Content.Count);
        rig.Store();
        Assert.AreEqual(gem.InstanceId, rig.Db.Mail[mail.AsId()].Item);
        rig.AssertStorageMatchesMemory();
        rig.AssertNothingLostOrMade(items: 1);
    }

    [TestMethod]
    public void RefusedLettersChargeNothingAndMoveNothing()
    {
        using var rig = new Rig();
        Item nodrop = rig.Give(rig.Alice, 0x41, 1000, flags: (int)ItemFlags.NoDrop);
        Item bag = rig.Give(rig.Alice, 0x42, 1001, bag: true);
        Item temporary = rig.Give(rig.Alice, 0x43, 1002);
        temporary.ExpiresAtUtc = DateTime.UtcNow.AddHours(1);
        Item plain = rig.Give(rig.Alice, 0x44, 1003);

        rig.Send(rig.Alice, "Bob", item: nodrop);
        rig.Send(rig.Alice, "Bob", item: bag);
        rig.Send(rig.Alice, "Bob", item: temporary);
        rig.Send(rig.Alice, "Bob", credits: -100);                          // a charge needs an item
        rig.Send(rig.Alice, "Alice", item: plain);                           // to yourself
        rig.Send(rig.Alice, "Nobody", item: plain);                          // no such character
        rig.Send(rig.Alice, "Bob", subject: "<font color=red>x</font>");    // markup
        rig.Send(rig.Alice, "Bob", subject: "");                             // no subject
        rig.Send(rig.Alice, "Bob", body: new string('a', rig.Rules.MaxBodyLength + 1));
        rig.Send(rig.Alice, "Bob", credits: StartCash);                      // the postage on top cannot be paid
        rig.Send(rig.Alice, "Bob", item: new Item { LowId = 1, HighId = 1, Quality = 1, InstanceId = 5, Definition = new ItemTemplate { Id = 1 } }, slot: 0x50);

        Assert.AreEqual(StartCash, rig.Cash(rig.Alice));
        Assert.AreEqual(4, rig.Alice.Inventory.Inventory.Content.Count);
        rig.Store();
        Assert.AreEqual(0, rig.Db.Mail.Count);
        string text = rig.Text(rig.Alice);
        StringAssert.Contains(text, "nodrop");
        StringAssert.Contains(text, "containers");
        StringAssert.Contains(text, "temporary");
        StringAssert.Contains(text, "Cash on delivery mail must contain an item");
        StringAssert.Contains(text, "yourself");
        rig.AssertStorageMatchesMemory();
    }

    const int MissionKey = ZoneEngine_New.Core.Quests.Dungeons.QuestDungeonService.KeyLowId;

    [TestMethod]
    public void AMissionKeyIsNotSentByMail()
    {
        using var rig = new Rig();
        Item key = rig.Give(rig.Alice, 0x41, MissionKey);

        rig.Send(rig.Alice, "Bob", item: key);

        StringAssert.Contains(rig.Text(rig.Alice), "You can not send mission keys by mail.");
        Assert.AreSame(key, rig.Alice.Inventory.Inventory.Content[0x41]);
        Assert.AreEqual(0, rig.Db.Mail.Count);
        rig.Store();
        rig.AssertStorageMatchesMemory();
        rig.AssertNothingLostOrMade(1);
    }

    /// <summary>
    /// EXPLOIT: a key already in a letter goes with its mission. Whatever the reader then does with the letter they have
    /// open must not name the retired key, or storage refuses the change and the reader is disconnected.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ALetterWithAMissionKeyNeverDisconnectsItsReader(bool missionEnds)
    {
        using var rig = new Rig();
        // Sent before keys were refused: an ordinary item's letter, its item then read back as a key.
        Item key = rig.Give(rig.Alice, 0x41, 1000);
        rig.Send(rig.Alice, "Bob", item: key);
        rig.Store();
        rig.Db.TurnInto(key.InstanceId, MissionKey);
        MailEntry mail = rig.Open(rig.Bob).Single();

        if (missionEnds)
            rig.Db.RetireKey(key.InstanceId);
        rig.Take(rig.Bob, mail.MailId);
        rig.Store();
        rig.Return(rig.Bob, mail.MailId);
        rig.Store();
        rig.Delete(rig.Bob, mail.MailId);
        rig.Store();

        Assert.IsFalse(rig.Bob.IsPersistenceQuarantined, rig.Log.Problems);
        Assert.AreNotEqual(SessionState.Closed, rig.Bob.Session!.State, "the reader stays connected");
        Assert.AreEqual(0, rig.Bob.Inventory.Inventory.Content.Count);
        if (missionEnds)
        {
            // Read again, the letter is empty and can be thrown away.
            MailEntry empty = rig.Open(rig.Bob).SingleOrDefault()!;
            if (empty != null)
                rig.Delete(rig.Bob, empty.MailId);
            rig.Store();
            Assert.AreEqual(0, rig.Db.Mail.Count, "the emptied letter is deleted");
        }
        else
            Assert.AreEqual(1, rig.Db.Mail.Count, "the letter waits for the mission to end");
        rig.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void AFullMailboxTakesNoMoreLettersAndSendsWaitForTheCooldown()
    {
        using var rig = new Rig(new GameplaySettings { Mail = new GameplayMail { MaxLetters = 2, SendCooldownSeconds = 0 } });
        rig.Send(rig.Alice, "Bob", subject: "1");
        rig.Send(rig.Alice, "Bob", subject: "2");
        rig.Store();
        rig.Send(rig.Alice, "Bob", subject: "3");
        rig.Store();
        Assert.AreEqual(2, rig.Db.Mail.Count);
        Assert.AreEqual(StartCash - 2 * Postage, rig.Cash(rig.Alice), "a refused letter costs nothing");
        StringAssert.Contains(rig.Text(rig.Alice), "mailbox is full");

        using var slow = new Rig();
        slow.Send(slow.Alice, "Bob", subject: "1");
        // The cooldown is a Computer Literacy skill lock: the client is shown its timer (SpecialUsed) and it outlives a relog.
        Assert.IsTrue(slow.Alice.SkillLocks.IsLocked((int)CharacterStat.ComputerLiteracy, DateTime.UtcNow), "Computer Literacy locked");
        TimeSpan remaining = slow.Alice.SkillLocks.Remaining((int)CharacterStat.ComputerLiteracy, DateTime.UtcNow);
        Assert.IsTrue(remaining > TimeSpan.FromSeconds(28) && remaining <= TimeSpan.FromSeconds(30), "30 s lock, got " + remaining);
        Assert.IsTrue(slow.Sent<CharacterActionMessage>(slow.Alice).Any(m => m.Action == CharacterActionType.SpecialUsed
            && m.Parameter1 == (int)CharacterStat.ComputerLiteracy && m.Parameter2 == 30), "client shown the 30 s lock");
        slow.Send(slow.Alice, "Bob", subject: "2");
        Assert.AreEqual(StartCash - Postage, slow.Cash(slow.Alice), "one letter per cooldown");
        StringAssert.Matches(slow.Text(slow.Alice), new System.Text.RegularExpressions.Regex(@"You must wait (29|30) seconds before sending another letter\."));
        Assert.AreEqual(1, slow.Sent<MailMessage>(slow.Alice).Count(m => m.Action == MailAction.SendAccepted), "second letter not accepted");
        slow.Store();
        slow.AssertStorageMatchesMemory();
        // Once the lock runs out the next letter goes.
        slow.WaitCooldown();
        slow.Send(slow.Alice, "Bob", subject: "2");
        Assert.AreEqual(StartCash - 2 * Postage, slow.Cash(slow.Alice), "a letter after the cooldown");
        slow.Store();
        slow.AssertStorageMatchesMemory();
    }

    [TestMethod]
    public void OnlyCashOnDeliveryAndHeldUniquesGoBackAndNeverTwice()
    {
        using var rig = new Rig();
        Item gem = rig.Give(rig.Alice, 0x41, 2000);
        Item unique = rig.Give(rig.Alice, 0x42, 3000, flags: (int)ItemFlags.Unique);
        Item mine = rig.Give(rig.Bob, 0x41, 3000, flags: (int)ItemFlags.Unique);
        rig.Send(rig.Alice, "Bob", subject: "gift", credits: 1_000);
        rig.Store();
        rig.WaitCooldown();
        rig.Send(rig.Alice, "Bob", subject: "cod", item: gem, credits: -10_000);
        rig.Store();
        rig.WaitCooldown();
        rig.Send(rig.Alice, "Bob", subject: "unique", item: unique);
        rig.Store();
        int aliceCash = rig.Cash(rig.Alice);

        List<MailEntry> list = rig.Open(rig.Bob);
        ulong gift = list.Single(e => e.Subject == "gift").MailId;
        ulong cod = list.Single(e => e.Subject == "cod").MailId;
        ulong held = list.Single(e => e.Subject == "unique").MailId;

        rig.Return(rig.Bob, gift);
        StringAssert.Contains(rig.Text(rig.Bob), "To return the mail");
        rig.Take(rig.Bob, held);
        Assert.AreEqual(1, rig.Bob.Inventory.Inventory.Content.Count, "a unique already held is not taken");
        rig.Return(rig.Bob, held);
        rig.Return(rig.Bob, cod);
        rig.Return(rig.Bob, cod);
        Assert.AreEqual(1, rig.Open(rig.Bob).Count, "both went back, once");
        rig.Store();
        Assert.AreEqual(aliceCash, rig.Cash(rig.Alice));

        List<MailEntry> back = rig.Open(rig.Alice);
        Assert.AreEqual(2, back.Count);
        Assert.IsTrue(back.All(e => e.From == "Bob" && e.Subject.StartsWith("Returned: ", StringComparison.Ordinal)));
        ulong returnedCod = back.Single(e => e.Subject == "Returned: cod").MailId;
        Assert.AreEqual(0, rig.Read(rig.Alice, returnedCod).Credits, "the charge does not come back with it");
        rig.Return(rig.Alice, returnedCod);
        Assert.AreEqual(2, rig.Open(rig.Alice).Count, "a returned letter is never returned again");
        foreach (MailEntry entry in back)
            rig.Take(rig.Alice, entry.MailId);
        rig.Store();
        Assert.IsTrue(rig.Alice.Inventory.Inventory.Content.Values.Any(i => i.InstanceId == gem.InstanceId));
        Assert.IsTrue(rig.Alice.Inventory.Inventory.Content.Values.Any(i => i.InstanceId == unique.InstanceId));
        Assert.AreSame(mine, rig.Bob.Inventory.Inventory.Content[0x41]);
        rig.AssertStorageMatchesMemory();
        rig.AssertNothingLostOrMade(items: 3);
    }

    [TestMethod]
    public void OnlyEmptyLettersAreDeletedAndTheSweepKeepsEverythingThatHoldsSomething()
    {
        using var rig = new Rig(new GameplaySettings { Mail = new GameplayMail { SendCooldownSeconds = 0 } });
        Item sword = rig.Give(rig.Alice, 0x41, 1000);
        rig.Send(rig.Alice, "Bob", subject: "item", item: sword);
        rig.Send(rig.Alice, "Bob", subject: "text");
        rig.Send(rig.Alice, "Bob", subject: "credits", credits: 9);
        rig.Store();
        List<MailEntry> list = rig.Open(rig.Bob);
        ulong item = list.Single(e => e.Subject == "item").MailId;
        ulong text = list.Single(e => e.Subject == "text").MailId;

        rig.Delete(rig.Bob, item);
        Assert.AreEqual(3, rig.Open(rig.Bob).Count, "a letter holding an item is not deleted");
        rig.Delete(rig.Bob, text);
        Assert.AreEqual(2, rig.Open(rig.Bob).Count);
        rig.Take(rig.Bob, item);
        rig.Delete(rig.Bob, item);
        rig.Store();
        Assert.AreEqual(1, rig.Db.Mail.Count);

        rig.Db.Now = rig.Db.Now.AddDays(rig.Rules.RetentionDays + 1);
        rig.Service.Clock = () => rig.Db.Now;
        Assert.AreEqual(0, rig.Service.Sweep(), "the letter holding credits is kept however old");
        Assert.AreEqual(1, rig.Db.Mail.Count);
        rig.AssertStorageMatchesMemory();
        rig.AssertNothingLostOrMade(items: 1);
    }

    [TestMethod]
    public void ARefusedWriteReloadsTheReaderAndLosesNothing()
    {
        using var rig = new Rig();
        Item sword = rig.Give(rig.Alice, 0x41, 1000);
        rig.Send(rig.Alice, "Bob", item: sword, credits: 3_000);
        rig.Store();
        ulong mail = rig.Open(rig.Bob).Single().MailId;

        rig.Db.Refuse = batch => batch.Mail?.Kind == MailMutationKind.Take;
        rig.Take(rig.Bob, mail);
        rig.Store();
        Assert.IsTrue(rig.Bob.IsPersistenceQuarantined, "a refused take reloads its reader from storage");
        MailDb.Letter stored = rig.Db.Mail[mail.AsId()];
        Assert.AreEqual((3_000L, sword.InstanceId), (stored.Credits, stored.Item), "the letter still holds everything");
        Assert.AreEqual(((int)IdentityType.MailTerminal, mail.AsId()), (rig.Db.Items[sword.InstanceId].Type, rig.Db.Items[sword.InstanceId].Instance));
        Assert.AreEqual(StartCash, rig.Db.Cash[BobId]);
        rig.AssertNothingLostOrMade(items: 1);
    }

    /// <summary>
    /// A letter for a character deleted between the check and the write failed the whole save, and the player was put
    /// back to what was last stored: everything of that moment undone, on demand. It is a plain refusal now.
    /// </summary>
    [TestMethod]
    public void ALetterForACharacterJustDeletedStaysWithWhoeverHasItAndUndoesNothing()
    {
        using var rig = new Rig();
        Item sword = rig.Give(rig.Alice, 0x41, 1000);
        rig.Send(rig.Alice, "Bob", subject: "cod", item: sword, credits: -10_000);
        rig.Store();
        rig.WaitCooldown();
        ulong cod = rig.Open(rig.Bob).Single().MailId;

        // Bob gives it back; Alice is deleted before that is stored.
        rig.Return(rig.Bob, cod);
        rig.Db.Names.Remove(AliceId);
        rig.Store();
        Assert.IsFalse(rig.Bob.IsPersistenceQuarantined, "nothing of the reader's is undone");
        StringAssert.Contains(rig.Text(rig.Bob), "no longer exists");
        MailEntry kept = rig.Open(rig.Bob).Single();
        Assert.AreEqual((cod, "cod"), (kept.MailId, kept.Subject), "the letter is still there, whole");
        rig.Return(rig.Bob, cod);
        rig.Store();
        Assert.AreEqual(1, rig.Open(rig.Bob).Count);
        rig.AssertStorageMatchesMemory();
        rig.AssertNothingLostOrMade(items: 1);

        // Carol writes to Alice, who goes after being found and before the letter is stored.
        rig.Db.Names[AliceId] = "Alice";
        Item gem = rig.Give(rig.Carol, 0x42, 2000);
        rig.Send(rig.Carol, "Alice", subject: "gone", item: gem, credits: -5_000);
        rig.Db.Names.Remove(AliceId);
        rig.Store();
        Assert.IsFalse(rig.Carol.IsPersistenceQuarantined);
        StringAssert.Contains(rig.Text(rig.Carol), "no longer exists");
        ulong back = rig.Open(rig.Carol).Single().MailId;
        Assert.AreEqual(0, rig.Read(rig.Carol, back).Credits, "her own charge is not asked of her");
        rig.Return(rig.Carol, back);
        rig.Take(rig.Carol, back);
        rig.Take(rig.Carol, back);
        rig.Store();
        Assert.AreEqual(1, rig.Carol.Inventory.Inventory.Content.Values.Count(i => i.InstanceId == gem.InstanceId), "the item came back, once");
        rig.AssertStorageMatchesMemory();
        rig.AssertNothingLostOrMade(items: 2);
    }

    [TestMethod]
    public void TheEnvelopeCountsUnreadLetters()
    {
        using var rig = new Rig(new GameplaySettings { Mail = new GameplayMail { SendCooldownSeconds = 0 } });
        rig.Send(rig.Alice, "Bob", subject: "1");
        rig.Send(rig.Alice, "Bob", subject: "2");
        rig.Store();
        Assert.AreEqual(2, rig.Bob.Stats.GetOrZero(CharacterStat.UnreadMailCount, StatDetail.Base));
        StringAssert.Contains(rig.Text(rig.Bob), "You have new mail");
        rig.Read(rig.Bob, rig.Open(rig.Bob).First().MailId);
        Assert.AreEqual(1, rig.Bob.Stats.GetOrZero(CharacterStat.UnreadMailCount, StatDetail.Base));
        rig.Store();
        Assert.AreEqual(1, rig.Db.Mail.Values.Count(l => !l.Read));
        rig.AssertStorageMatchesMemory();
    }

    /// <summary>
    /// Random sends, reads, takes, deletes and returns between three characters, with each lane stored in a random
    /// order at random moments and mailbox reads finishing late: storage always ends equal to memory, and no credit or
    /// item is made or lost.
    /// </summary>
    [TestMethod]
    public void RandomActionsAndLaneOrdersNeverMakeOrLoseAnything()
    {
        int sends = 0, moved = 0;
        for (int seed = 1; seed <= 40; seed++)
        {
            var random = new Random(seed);
            using var rig = new Rig(new GameplaySettings { Mail = new GameplayMail { SendCooldownSeconds = 0, MaxLetters = 8 } });
            Player[] everyone = [rig.Alice, rig.Bob, rig.Carol];
            int items = 0;
            foreach (Player player in everyone)
                for (int slot = 0x41; slot < 0x45; slot++)
                {
                    bool unique = random.Next(4) == 0;
                    rig.Give(player, slot, unique ? 3000 + random.Next(0, 2) : 1000 + random.Next(0, 3), flags: unique ? (int)ItemFlags.Unique : 0);
                    items++;
                }

            for (int step = 0; step < 120; step++)
            {
                Player actor = everyone[random.Next(everyone.Length)];
                rig.DeferBackground = random.Next(4) == 0;
                List<MailEntry> known = rig.LastList(actor);
                ulong letter = known.Count > 0 ? known[random.Next(known.Count)].MailId : 0;
                switch (random.Next(8))
                {
                    case 0:
                    case 1:
                    {
                        Player to = everyone[random.Next(everyone.Length)];
                        int[] slots = actor.Inventory.Inventory.Content.Keys.ToArray();
                        Item? item = slots.Length > 0 && random.Next(2) == 0 ? actor.Inventory.Inventory.Content[slots[random.Next(slots.Length)]] : null;
                        int credits = random.Next(3) switch { 0 => 0, 1 => random.Next(1, 50_000), _ => item != null ? -random.Next(1, 50_000) : 0 };
                        rig.Send(actor, to.Name!, subject: "s" + step, item: item, credits: credits);
                        break;
                    }
                    case 2:
                        rig.Handle(actor, new MailMessage { Identity = actor.Identity, Action = MailAction.OpenOrRequest });
                        break;
                    case 3:
                        rig.Handle(actor, new MailMessage { Identity = actor.Identity, Action = MailAction.OpenOrRequest, MailId = letter });
                        break;
                    case 4:
                    case 5:
                        rig.Take(actor, letter);
                        break;
                    case 6:
                        rig.Delete(actor, letter);
                        break;
                    default:
                        rig.Return(actor, letter);
                        break;
                }
                rig.DeferBackground = false;
                if (random.Next(3) == 0)
                    rig.RunDeferred(random);
                if (random.Next(4) == 0)
                    rig.Store(everyone.OrderBy(_ => random.Next()).Take(random.Next(1, 4)).ToArray());
            }

            rig.RunDeferred(random);
            rig.Store();
            Assert.AreEqual(string.Empty, rig.Log.Problems, "seed " + seed);
            Assert.IsFalse(everyone.Any(p => p.IsPersistenceQuarantined), "seed " + seed + ": a write was refused");
            rig.AssertStorageMatchesMemory();
            rig.AssertNothingLostOrMade(items);
            sends += rig.Db.SendsStored;
            moved += everyone.Sum(p => p.Inventory.Inventory.Content.Values.Count(i => rig.Db.Items[i.InstanceId].Record.ContainerInstance != p.Identity.Instance));
        }
        Assert.IsTrue(sends > 200, "the soak sends letters (" + sends + ")");
        Assert.IsTrue(moved > 20, "the soak delivers items to other characters (" + moved + ")");
    }

    internal sealed class Rig : IDisposable
    {
        internal readonly Player Alice;
        internal readonly Player Bob;
        internal readonly Player Carol;
        internal readonly MailTerminal Terminal;
        internal readonly Logger Log = new();
        internal readonly MailDb Db = new();
        internal readonly MailService Service;
        internal readonly GameplayMail Rules;
        readonly MailMessageHandler _handler;
        readonly Items _items = new();
        readonly Ids _ids = new();
        readonly ZoneEngine_New.Core.Playfield.Playfield _world = Blank<ZoneEngine_New.Core.Playfield.Playfield>();
        readonly DynelRegistry _registry = new();
        readonly Dictionary<int, Player> _players = new();
        readonly InventoryFlushService _flush;
        readonly ServiceProvider _services;
        readonly List<Action> _deferred = new();
        readonly int _startItems;

        internal bool DeferBackground;

        internal Rig(GameplaySettings? settings = null)
        {
            settings ??= new GameplaySettings();
            Rules = settings.Mail;
            Set(_world, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = PlayfieldId });
            Set(_world, "<ResourceId>k__BackingField", PlayfieldId);
            Set(_world, "_dynelRegistry", _registry);
            Set(_world, "_logger", Log);

            _flush = new InventoryFlushService(id => _players.TryGetValue(id, out Player? p) ? p : null, () => _players.Values.ToArray(), Db, Log);
            var actions = new InventoryActionService(Db, _flush, _ids, Log);
            var templates = new Templates();
            IGameData gameData = Fake<IGameData>();
            var trades = new TradeService(Log, gameData, templates, new HashItemMinter(gameData, templates, _items), _ids, _flush, Db);
            Service = new MailService(actions, trades, Db, _items, _ids, settings,
                new Lazy<PlayfieldManager>(() => throw new AssertFailedException("No playfield manager in the rig")), Log)
            {
                FindOnline = id => _players.TryGetValue(id, out Player? p) ? p : null,
                Background = work =>
                {
                    if (DeferBackground)
                        lock (_deferred) _deferred.Add(work);
                    else
                        work();
                },
                Dispatch = (player, action) => action(),
                Clock = () => Db.Now
            };
            _handler = new MailMessageHandler(Service);

            var locality = new ZoneEngine_New.Core.Playfield.Locality.PlayfieldLocality(PlayfieldId, null);
            _services = new ServiceCollection().AddSingleton(_registry).AddSingleton(locality).BuildServiceProvider();
            Set(_world, "_serviceProvider", _services);

            Terminal = new MailTerminal(new Identity { Type = MailTerminal.TerminalType, Instance = TerminalId },
                new ItemTemplate { Id = 253009, Quality = 1, Name = "Mail Terminal" }) { Playfield = _world, Position = new Vector3(100, 10, 100) };
            _registry.Register(Terminal);
            Alice = Online(AliceId, "Alice");
            Bob = Online(BobId, "Bob");
            Carol = Online(CarolId, "Carol");
            Db.Names[GhostId] = "Ghost";
            Log.Reset();
        }

        Player Online(int id, string name)
        {
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = id }, Log, _items) { FirstName = name, Name = name };
            player.Inventory.Apply(new CharacterHydrationResult(), id, _items);
            player.Stats.Set(CharacterStat.Level, 200);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.Stats.Set(CharacterStat.Cash, StartCash, StatDetail.Base);
            Db.Cash[id] = StartCash;
            Db.Names[id] = name;
            var session = new Session();
            player.EnterOnline(session);
            session.BindPlayer(player);
            player.Playfield = _world;
            player.Position = new Vector3(101, 10, 100);
            _registry.Register(player);
            _players[id] = player;
            Assert.IsTrue(Terminal.TryUse(player));
            return player;
        }

        internal Item Give(Player player, int slot, int lowId, int flags = 0, bool bag = false)
        {
            Item item = _items.Make(lowId, lowId, 100, ItemSource.Loot, 1, 0, null, flags);
            item.AssignInstanceId(_items.NextInstance());
            if (bag)
                item.Identity = new Identity { Type = IdentityType.Container, Instance = item.InstanceId };
            item.IsPersisted = true;
            Container page = player.Inventory.Inventory;
            Assert.IsTrue(page.Add(slot, item), "slot " + slot + " is free");
            Db.Seed(item.ToRecord(page.Identity, slot, item.StackCount));
            return item;
        }

        internal void Handle(Player player, MailMessage message) => _handler.Handle(message, player.Session!);

        internal void Send(Player from, string to, string subject = "Hello", string body = "", Item? item = null, int credits = 0, int slot = 0)
        {
            Identity attached = Identity.None;
            if (item != null)
            {
                int at = slot != 0 ? slot : from.Inventory.Inventory.Content.FirstOrDefault(pair => ReferenceEquals(pair.Value, item)).Key;
                attached = new Identity { Type = IdentityType.Inventory, Instance = at };
            }
            Handle(from, new MailMessage
            {
                Identity = from.Identity, Action = MailAction.SendMail, Recipient = to, Subject = subject, Body = body,
                Item = attached, Credits = credits, Express = 1
            });
        }

        internal List<MailEntry> Open(Player player)
        {
            Handle(player, new MailMessage { Identity = player.Identity, Action = MailAction.OpenOrRequest });
            return LastList(player);
        }

        internal List<MailEntry> LastList(Player player)
            => Sent<MailMessage>(player).LastOrDefault(m => m.Action == MailAction.MailboxList)?.Entries ?? new List<MailEntry>();

        internal MailEntry Read(Player player, ulong mail)
        {
            Handle(player, new MailMessage { Identity = player.Identity, Action = MailAction.OpenOrRequest, MailId = mail });
            return Sent<MailMessage>(player).Last(m => m.Action == MailAction.MailDetail).Detail;
        }

        internal void Take(Player player, ulong mail) => Handle(player, new MailMessage { Identity = player.Identity, Action = MailAction.TakeAll, MailId = mail });

        internal void Delete(Player player, ulong mail) => Handle(player, new MailMessage { Identity = player.Identity, Action = MailAction.Delete, MailId = mail });

        internal void Return(Player player, ulong mail) => Handle(player, new MailMessage { Identity = player.Identity, Action = MailAction.ReturnToSender, MailId = mail });

        internal void RunDeferred(Random? random = null)
        {
            while (true)
            {
                Action work;
                lock (_deferred)
                {
                    if (_deferred.Count == 0)
                        return;
                    int index = random?.Next(_deferred.Count) ?? 0;
                    work = _deferred[index];
                    _deferred.RemoveAt(index);
                }
                work();
            }
        }

        /// <summary>The send cooldown has passed: the Computer Literacy lock a sent letter put on each player is cleared.</summary>
        internal void WaitCooldown()
        {
            foreach (Player player in _players.Values)
                player.SkillLocks.Lock((int)CharacterStat.ComputerLiteracy, 0, DateTime.UtcNow);
        }

        /// <summary>Runs the lanes (all, or the given ones in that order).</summary>
        internal void Store(params Player[] lanes)
        {
            foreach (Player player in lanes.Length == 0 ? _players.Values.ToArray() : lanes)
            {
                try
                {
                    _flush.HardFlush(player);
                }
                catch (Exception) when (player.IsPersistenceQuarantined)
                {
                }
            }
        }

        internal int Cash(Player player) => player.Stats.GetOrZero(CharacterStat.Cash, StatDetail.Base);

        internal IEnumerable<T> Sent<T>(Player player) where T : MessageBody => ((Session)player.Session!).Of<T>();

        /// <summary>Every line of plain text the player was told (FormatFeedback carries it as its last argument).</summary>
        internal string Text(Player player) => string.Join("\n", Sent<FormatFeedbackMessage>(player).Select(m => m.Message));

        /// <summary>Every item and credit in storage is what memory holds, and each read mailbox is what storage holds.</summary>
        internal void AssertStorageMatchesMemory()
        {
            var expected = new Dictionary<int, (int Type, int Instance, int Slot)>();
            foreach (Player player in _players.Values.Where(p => !p.IsPersistenceQuarantined))
            {
                Assert.AreEqual(Cash(player), Db.Cash[player.Identity.Instance], player.Name + "'s credits");
                Container page = player.Inventory.Inventory;
                foreach ((int slot, Item item) in page.Content)
                    expected.Add(item.InstanceId, ((int)page.Identity.Type, page.Identity.Instance, slot));
            }
            foreach ((int mailId, MailDb.Letter letter) in Db.Mail)
            {
                if (letter.Item > 0)
                    expected.Add(letter.Item, ((int)IdentityType.MailTerminal, mailId, 0));
            }
            foreach ((int id, var at) in expected)
            {
                Assert.IsTrue(Db.Items.TryGetValue(id, out MailDb.Row row), "item " + id + " is stored");
                Assert.AreEqual(at, (row.Type, row.Instance, row.Slot), "item " + id);
            }
            Assert.AreEqual(expected.Count, Db.Items.Count, "storage holds an item neither memory nor a letter does");

            foreach (Player player in _players.Values.Where(p => !p.IsPersistenceQuarantined))
            {
                if (!Service.TryGetMailbox(player, out MailService.Mailbox box))
                    continue;
                lock (box.Sync)
                {
                    if (!box.Loaded || box.Stale)
                        continue;
                    Assert.AreEqual(0, box.PendingWrites, player.Name + "'s mailbox writes all stored");
                    var stored = Db.Mail.Where(pair => pair.Value.Recipient == player.Identity.Instance).ToDictionary(p => p.Key, p => p.Value);
                    CollectionAssert.AreEquivalent(stored.Keys.ToArray(), box.Letters.Keys.ToArray(), player.Name + "'s letters");
                    foreach ((int id, MailService.Letter letter) in box.Letters)
                        Assert.AreEqual((stored[id].Credits, stored[id].Cod, stored[id].Item, stored[id].Read, stored[id].Sender),
                            (letter.Credits, letter.Cod, letter.ItemInstanceId, letter.Read, letter.SenderId), player.Name + "'s letter " + id);
                }
            }
        }

        /// <summary>Credits: what everyone holds, plus what letters hold, plus the postage paid, is what they began with.</summary>
        internal void AssertNothingLostOrMade(int items)
        {
            long held = Db.Cash.Values.Sum(c => (long)c) + Db.Mail.Values.Sum(l => l.Credits) + (long)Db.SendsStored * Rules.Postage;
            Assert.AreEqual((long)StartCash * _players.Count, held, "credits were made or lost");
            Assert.AreEqual(items, Db.Items.Count, "items were made or lost");
            Assert.AreEqual(items, Db.Items.Keys.Distinct().Count());
        }

        public void Dispose()
        {
            _flush.Dispose();
            _services.Dispose();
        }
    }

    /// <summary>
    /// item_instances, mail and Cash with the MySQL transaction's rules: a batch applies whole or not at all, a moved
    /// row must exist, an expected source must still be where it was, a slot holds one row, and a mail change is
    /// refused exactly where <c>WriteMail</c> refuses it. Also the reads <see cref="IMailRepository"/> makes.
    /// </summary>
    internal sealed class MailDb : ICharacterCoalesceCommit, IInventoryMutationPersistence, ITradePersistence, IMailRepository
    {
        internal readonly record struct Row(int Type, int Instance, int Slot, int Count, ItemInstanceRecord Record);

        internal sealed record Letter(int Recipient, int Sender, string SenderName, string Subject, string Body, long Credits, long Cod,
            int Item, bool Returned, DateTime Sent, bool Read);

        const int MailType = (int)IdentityType.MailTerminal;

        internal Dictionary<int, Row> Items = new();
        internal Dictionary<int, Letter> Mail = new();
        internal Dictionary<int, int> Cash = new();
        internal readonly Dictionary<int, string> Names = new();
        internal int SendsStored;
        internal DateTime Now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        internal Func<InventoryMutationBatch, bool>? Refuse;
        readonly object _sync = new();

        internal void TurnInto(int instanceId, int lowId)
        {
            lock (_sync)
            {
                Row row = Items[instanceId];
                ItemInstanceRecord r = row.Record;
                Items[instanceId] = row with
                {
                    Record = new ItemInstanceRecord
                    {
                        InstanceId = r.InstanceId, ContainerType = r.ContainerType, ContainerInstance = r.ContainerInstance,
                        ContainerPlacement = r.ContainerPlacement, ItemType = r.ItemType, LowId = lowId, HighId = lowId, Quality = r.Quality,
                        StackCount = r.StackCount, Source = r.Source, ExpiresAtUtcTicks = r.ExpiresAtUtcTicks
                    }
                };
            }
        }

        /// <summary>MySqlCharacterQuestDao.EndQuestKeys: the key's row is retired and its letter keeps nothing of it.</summary>
        internal void RetireKey(int instanceId)
        {
            lock (_sync)
            {
                Items.Remove(instanceId);
                foreach ((int id, Letter letter) in Mail.Where(pair => pair.Value.Item == instanceId).ToArray())
                    Mail[id] = letter with { Item = 0, Cod = 0 };
            }
        }

        internal void Seed(ItemInstanceRecord record)
        {
            lock (_sync)
                Items.Add(record.InstanceId, new Row(record.ContainerType, record.ContainerInstance, record.ContainerPlacement, record.StackCount, record));
        }

        public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
            IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks)
            => Apply(_ => WriteItems(inserts, updates));

        public void Persist(TradePersistenceBatch batch) => throw new AssertFailedException("Mail never writes a trade batch.");

        public void Persist(InventoryMutationBatch batch)
        {
            if (Refuse?.Invoke(batch) == true)
                throw new InvalidOperationException("The database refused the batch.");
            Apply(_ =>
            {
                foreach (ItemInstanceRecord source in batch.ExpectedSources)
                {
                    if (!Items.TryGetValue(source.InstanceId, out Row row) || row.Type != source.ContainerType
                        || row.Instance != source.ContainerInstance || row.Slot != source.ContainerPlacement || row.Count != source.StackCount
                        || row.Record.LowId != source.LowId || row.Record.Quality != source.Quality)
                        throw new InvalidOperationException("The shared container item was moved or changed before the transfer could commit.");
                }
                WriteItems(batch.Inserts, batch.Locations);
                foreach (StatRecord stat in batch.FinalStats)
                {
                    if (stat.StatId == (int)CharacterStat.Cash)
                        Cash[batch.CharacterId] = stat.StatValue;
                }
                if (batch.Mail is MailMutationData mail)
                    WriteMail(batch.CharacterId, mail);
            });
        }

        void Apply(Action<object?> write)
        {
            lock (_sync)
            {
                var items = new Dictionary<int, Row>(Items);
                var mail = new Dictionary<int, Letter>(Mail);
                var cash = new Dictionary<int, int>(Cash);
                int sends = SendsStored;
                try
                {
                    write(null);
                    if (Items.Values.GroupBy(r => (r.Type, r.Instance, r.Slot)).Any(g => g.Count() > 1))
                        throw new InvalidOperationException("Duplicate entry for the unique slot key.");
                }
                catch
                {
                    Items = items;
                    Mail = mail;
                    Cash = cash;
                    SendsStored = sends;
                    throw;
                }
            }
        }

        void WriteItems(IEnumerable<ItemInstanceRecord> inserts, IEnumerable<ItemLocationUpdate> updates)
        {
            foreach (ItemLocationUpdate update in updates)
            {
                if (!Items.TryGetValue(update.InstanceId, out Row row))
                    throw new InvalidOperationException("Moved item " + update.InstanceId + " has no row.");
                Items[update.InstanceId] = row with
                {
                    Type = update.ContainerType, Instance = update.ContainerInstance, Slot = update.ContainerPlacement, Count = update.StackCount ?? row.Count
                };
            }
            foreach (ItemInstanceRecord insert in inserts)
            {
                if (!Items.TryAdd(insert.InstanceId, new Row(insert.ContainerType, insert.ContainerInstance, insert.ContainerPlacement, insert.StackCount, insert)))
                    throw new InvalidOperationException("Duplicate item " + insert.InstanceId);
            }
        }

        int Held(int mailId) => Items.Values.Count(r => r.Type == MailType && r.Instance == mailId);

        /// <summary>Exactly where MySqlCharacterPersistenceDao.WriteMail refuses.</summary>
        void WriteMail(int me, MailMutationData mail)
        {
            if (mail.MailId <= 0)
                throw new ArgumentOutOfRangeException(nameof(mail));
            if (mail.Kind != MailMutationKind.Send && mail.RecipientId != me)
                throw new ArgumentException("Only the character whose mailbox holds a letter changes it.");
            switch (mail.Kind)
            {
                case MailMutationKind.Send:
                    if (mail.SenderId != me || mail.RecipientId <= 0 || mail.RecipientId == me)
                        throw new ArgumentException("A letter is sent by the acting character to another character.");
                    if (mail.Credits < 0 || mail.Cod < 0 || mail.ItemInstanceId < 0 || (mail.Cod > 0 && (mail.ItemInstanceId == 0 || mail.Credits > 0)))
                        throw new ArgumentOutOfRangeException(nameof(mail));
                    if (string.IsNullOrEmpty(mail.SenderName) || Mail.ContainsKey(mail.MailId))
                        throw new InvalidOperationException("No sender name, or a duplicate letter.");
                    mail.Undeliverable = !Names.ContainsKey(mail.RecipientId);
                    if (mail.ItemInstanceId > 0
                        ? Held(mail.MailId) != 1 || !Items.TryGetValue(mail.ItemInstanceId, out Row put) || put.Type != MailType
                            || put.Instance != mail.MailId || put.Slot != 0
                        : Held(mail.MailId) != 0)
                        throw new InvalidOperationException("The letter's item is not the one the same transaction put in it.");
                    Mail[mail.MailId] = mail.Undeliverable
                        ? new Letter(me, 0, mail.SenderName, mail.Subject, mail.Body, mail.Credits, 0, mail.ItemInstanceId, true, Now, false)
                        : new Letter(mail.RecipientId, me, mail.SenderName, mail.Subject, mail.Body, mail.Credits, mail.Cod,
                            mail.ItemInstanceId, false, Now, false);
                    SendsStored++;
                    return;
                case MailMutationKind.MarkRead:
                    if (Mail.TryGetValue(mail.MailId, out Letter? read) && read.Recipient == me)
                        Mail[mail.MailId] = read with { Read = true };
                    return;
                case MailMutationKind.Take:
                {
                    if (!Mail.TryGetValue(mail.MailId, out Letter? letter) || letter.Recipient != me || letter.Sender != mail.ExpectedSenderId
                        || letter.Credits != mail.Credits || letter.Cod != mail.Cod || letter.Item != mail.ItemInstanceId)
                        throw new InvalidOperationException("The letter changed before it could be emptied.");
                    if (letter.Credits <= 0 && letter.Item <= 0)
                        throw new InvalidOperationException("The letter holds nothing to take.");
                    if (letter.Cod > 0 && (letter.Item <= 0 || letter.Sender <= 0))
                        throw new InvalidOperationException("A cash-on-delivery letter holds an item from a character.");
                    if (Held(mail.MailId) != 0)
                        throw new InvalidOperationException("The letter's item did not leave the letter.");
                    Mail[mail.MailId] = letter with { Credits = 0, Cod = 0, Item = 0, Read = true };
                    if (letter.Cod <= 0)
                        return;
                    if (mail.PaymentMailId <= 0 || mail.PaymentMailId == mail.MailId || string.IsNullOrEmpty(mail.PaymentSenderName)
                        || Mail.ContainsKey(mail.PaymentMailId))
                        throw new ArgumentOutOfRangeException(nameof(mail));
                    Mail[mail.PaymentMailId] = new Letter(letter.Sender, 0, mail.PaymentSenderName, mail.PaymentSubject, mail.PaymentBody,
                        letter.Cod, 0, 0, true, Now, false);
                    return;
                }
                case MailMutationKind.Delete:
                    if (Held(mail.MailId) != 0)
                        throw new InvalidOperationException("A letter that holds an item cannot be deleted.");
                    if (Mail.TryGetValue(mail.MailId, out Letter? deleted))
                    {
                        if (deleted.Recipient != me || deleted.Credits != 0 || deleted.Cod != 0 || deleted.Item != 0)
                            throw new InvalidOperationException("The letter still holds something, or is not the reader's.");
                        Mail.Remove(mail.MailId);
                    }
                    return;
                case MailMutationKind.Return:
                {
                    if (!Mail.TryGetValue(mail.MailId, out Letter? letter) || letter.Recipient != me || letter.Sender != mail.ExpectedSenderId
                        || letter.Credits != mail.Credits || letter.Cod != mail.Cod || letter.Item != mail.ItemInstanceId)
                        throw new InvalidOperationException("The letter changed before it could be returned.");
                    if (letter.Returned || letter.Sender <= 0 || letter.Sender == me || string.IsNullOrEmpty(mail.SenderName))
                        throw new InvalidOperationException("The letter cannot be returned.");
                    mail.Undeliverable = !Names.ContainsKey(letter.Sender);
                    if (mail.Undeliverable)
                        return;
                    if (letter.Item > 0 ? Held(mail.MailId) != 1 || Items[letter.Item].Instance != mail.MailId || Items[letter.Item].Type != MailType
                        : Held(mail.MailId) != 0)
                        throw new InvalidOperationException("The letter's item is not in it.");
                    Mail[mail.MailId] = letter with
                    {
                        Recipient = letter.Sender, Sender = me, SenderName = mail.SenderName, Subject = mail.Subject, Cod = 0, Returned = true,
                        Read = false, Sent = Now
                    };
                    return;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(mail));
            }
        }

        public MailRecipient? FindRecipient(string name)
        {
            lock (_sync)
            {
                KeyValuePair<int, string>[] found = Names.Where(pair => string.Equals(pair.Value, name, StringComparison.OrdinalIgnoreCase)).ToArray();
                return found.Length == 1 ? new MailRecipient(found[0].Key, found[0].Value, Mail.Values.Count(l => l.Recipient == found[0].Key)) : null;
            }
        }

        public MailboxSnapshot LoadMailbox(int characterId, int limit)
        {
            lock (_sync)
            {
                PersistedMailData[] letters = Mail.Where(pair => pair.Value.Recipient == characterId)
                    .OrderByDescending(pair => pair.Value.Sent).ThenByDescending(pair => pair.Key).Take(limit)
                    .Select(pair => new PersistedMailData
                    {
                        MailId = pair.Key, SenderId = pair.Value.Sender, SenderName = pair.Value.SenderName, Subject = pair.Value.Subject,
                        Body = pair.Value.Body, Credits = pair.Value.Credits, Cod = pair.Value.Cod, ItemInstanceId = pair.Value.Item,
                        Returned = pair.Value.Returned, SentAtUtc = pair.Value.Sent, Read = pair.Value.Read,
                        SenderExists = pair.Value.Sender > 0 && Names.ContainsKey(pair.Value.Sender)
                    }).ToArray();
                HashSet<int> ids = letters.Where(l => l.ItemInstanceId > 0).Select(l => l.MailId).ToHashSet();
                ItemInstanceRecord[] items = Items.Values.Where(r => r.Type == MailType && ids.Contains(r.Instance))
                    .Select(r => new ItemInstanceRecord
                    {
                        InstanceId = r.Record.InstanceId, ContainerType = r.Type, ContainerInstance = r.Instance, ContainerPlacement = r.Slot,
                        ItemType = r.Record.ItemType, LowId = r.Record.LowId, HighId = r.Record.HighId, Quality = r.Record.Quality,
                        StackCount = r.Count, Source = r.Record.Source
                    }).ToArray();
                return new MailboxSnapshot(letters, items);
            }
        }

        public int CountUnread(int characterId)
        {
            lock (_sync)
                return Mail.Values.Count(l => l.Recipient == characterId && !l.Read);
        }

        public int ReleaseDeadItems(int missionKeyLowId) => 0;

        public int DeleteExpired(DateTime sentBeforeUtc, int limit)
        {
            lock (_sync)
            {
                int[] gone = Mail.Where(pair => pair.Value.Sent < sentBeforeUtc && pair.Value.Credits == 0 && pair.Value.Cod == 0 && pair.Value.Item == 0)
                    .Select(pair => pair.Key).Take(limit).ToArray();
                foreach (int id in gone)
                    Mail.Remove(id);
                return gone.Length;
            }
        }
    }

    internal sealed class Logger : IZoneLogger
    {
        readonly object _sync = new();
        string _problems = string.Empty;

        internal string Problems { get { lock (_sync) return _problems; } }

        internal void Reset() { lock (_sync) _problems = string.Empty; }

        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { lock (_sync) _problems += "WARN " + message + Environment.NewLine; }
        public void Error(string message) { lock (_sync) _problems += "ERROR " + message + Environment.NewLine; }
        public void Error(Exception exception, string message) { lock (_sync) _problems += "ERROR " + message + " " + exception + Environment.NewLine; }
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }

    sealed class Session : IZoneSession
    {
        readonly List<MessageBody> _sent = [];
        public SessionState State { get; set; } = SessionState.InPlay;
        public Player? Player { get; private set; }
        public void BindPlayer(Player player) => Player = player;
        public void UnbindPlayer() => Player = null;
        public bool TransferToPlayfield(ZoneEngine_New.Core.Playfield.Playfield destination, Vector3 landing) => false;
        public void Send(byte[] packet) { }
        public void Send(MessageBody body) { lock (_sent) _sent.Add(body); }
        public void Send(MessageBody body, int sender, int receiver) => Send(body);
        public void SendInitiateCompression() { }
        public void Close() => State = SessionState.Closed;
        internal IEnumerable<T> Of<T>() where T : MessageBody { lock (_sent) return _sent.OfType<T>().ToArray(); }
    }

    /// <summary>Items as stored: an item read back from a row keeps the flags its template had.</summary>
    sealed class Items : IItemBuilder
    {
        readonly Dictionary<int, int> _flags = new();
        int _next = 700000;

        internal int NextInstance() => Interlocked.Increment(ref _next);

        public Item Create(int lowId, int highId, int quality, ItemSource source, int stackCount = 1, int instanceId = 0,
            Identity? identity = null, byte[]? statsBlob = null) => Make(lowId, highId, quality, source, stackCount, instanceId, identity, FlagsOf(lowId));

        int FlagsOf(int lowId)
        {
            lock (_flags)
                return _flags.TryGetValue(lowId, out int flags) ? flags : 0;
        }

        internal Item Make(int lowId, int highId, int quality, ItemSource source, int stackCount, int instanceId, Identity? identity, int flags)
        {
            lock (_flags)
                _flags[lowId] = flags;
            return new Item
            {
                LowId = lowId, HighId = highId, Quality = quality, Source = source, StackCount = stackCount,
                InstanceId = instanceId, Identity = identity ?? Identity.None,
                Definition = new ItemTemplate { Id = lowId, Quality = quality, Flags = flags }
            };
        }

        public Item CreateWithNewInstance(int lowId, int highId, int quality, ItemSource source, int stackCount = 1)
        {
            Item item = Make(lowId, highId, quality, source, stackCount, 0, null, FlagsOf(lowId));
            item.AssignInstanceId(NextInstance());
            return item;
        }

        public ItemTemplate CreateTemplate(int lowId, int highId, int quality) => new() { Id = lowId, Quality = quality };

        public bool TryFromInstanceRecord(ItemInstanceRecord row, out Item item)
        {
            item = Make(row.LowId, row.HighId, row.Quality, row.Source, row.StackCount, row.InstanceId,
                row.ItemType != 0 ? new Identity { Type = (IdentityType)row.ItemType, Instance = row.InstanceId } : Identity.None, FlagsOf(row.LowId));
            item.IsPersisted = true;
            return true;
        }
    }

    sealed class Templates : IItemTemplateCatalog
    {
        public bool TryGet(int aoid, out ItemTemplate template)
        {
            template = null!;
            return false;
        }

        public ItemTemplate Require(int aoid) => throw new KeyNotFoundException(aoid.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    sealed class Ids : IItemInstanceIdAllocator
    {
        int _next = 800000;
        public int Allocate() => Interlocked.Increment(ref _next);
    }

    public class FakeProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler != null ? Handler(targetMethod!, args) : throw new AssertFailedException("Unexpected call " + targetMethod!.Name);
    }

    static T Fake<T>(Func<MethodInfo, object?[]?, object?>? handler = null) where T : class
    {
        T proxy = DispatchProxy.Create<T, FakeProxy>();
        ((FakeProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

    static FieldInfo Field(Type type, string name)
    {
        for (Type? at = type; at != null; at = at.BaseType)
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is FieldInfo field)
                return field;
        throw new MissingFieldException(type.Name, name);
    }
}

static class MailIdExtensions
{
    internal static int AsId(this ulong mailId) => checked((int)mailId);
}
