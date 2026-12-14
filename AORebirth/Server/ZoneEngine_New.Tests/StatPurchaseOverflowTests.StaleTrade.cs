namespace ZoneEngine_New.Tests;

using AORebirth.Enums;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Trade;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// rubi-ka.org bug 1013: after zoning or logging out at the wrong moment the ICC shop answered every purchase "busy"
/// until the server restarted. Trade and shop windows are kept per character for the whole engine; a window an earlier
/// login left open (a logout whose save is refused skips closing it, and a departed character is never visited by the
/// playfield's window check again) answered for the character's next login too, and a purchase refuses while a window
/// is open.
/// </summary>
public sealed partial class StatPurchaseOverflowTests
{
    const int PartnerId = 7102;

    [TestMethod]
    public void AWindowLeftOpenByAnEarlierLoginDoesNotBlockTheIccShopAfterARelog()
    {
        using var rig = new Rig();
        Player partner = rig.AddPlayer(PartnerId, "Partner");
        rig.OpenTrade(rig.Player, partner);
        Assert.IsTrue(rig.Trades.TryGetSession(partner, out _), "the trade window is open");

        // The logout could not save, so the window was not closed; the character logs in again.
        rig.LeaveWithoutClosingWindows(rig.Player);
        Player relogged = rig.Relog();
        relogged.Stats.Set(Commendations, 100, StatDetail.Base);

        Assert.AreEqual(PurchaseStatus.Bought, rig.Buy(), "the new login has no window open; an old login's window must not make it busy");
        Assert.AreEqual(100 - Price, relogged.Stats.GetOrZero(Commendations, StatDetail.Base), "paid once");
        Assert.IsFalse(rig.Trades.TryGetSession(relogged, out _));
        Assert.AreEqual(PurchaseStatus.Bought, rig.Buy(), "and stays able to buy");
    }

    [TestMethod]
    public void ThePartnerOfACharacterThatLeftWithoutClosingTheTradeIsFreedOnTheNextTick()
    {
        using var rig = new Rig();
        Player partner = rig.AddPlayer(PartnerId, "Partner");
        rig.OpenTrade(rig.Player, partner);

        rig.LeaveWithoutClosingWindows(rig.Player);
        rig.Tick();

        Assert.IsFalse(rig.Trades.TryGetSession(partner, out _), "the partner's window closes once the other side is gone");
        partner.Stats.Set(Commendations, 100, StatDetail.Base);
        Assert.AreEqual(PurchaseStatus.Bought, rig.BuyAs(partner), "the partner can buy again");
    }

    [TestMethod]
    public void AnOpenTradeStillMakesTheSameLoginBusy()
    {
        using var rig = new Rig();
        Player partner = rig.AddPlayer(PartnerId, "Partner");
        rig.OpenTrade(rig.Player, partner);
        rig.Player.Stats.Set(Commendations, 100, StatDetail.Base);

        Assert.AreEqual(PurchaseStatus.Busy, rig.Buy(), "a window this login has open still holds the purchase");
        Assert.IsTrue(rig.Trades.TryGetSession(rig.Player, out _), "and the window stays open");
    }

    sealed partial class Rig
    {
        /// <summary>Another character in play beside the buyer.</summary>
        internal Player AddPlayer(int characterId, string name)
        {
            var session = new Session();
            var player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = characterId }, Log, _items) { FirstName = name, Name = name };
            player.Inventory.Apply(new CharacterHydrationResult(), characterId, _items);
            player.Stats.Set(CharacterStat.Level, 100);
            player.Stats.Set(CharacterStat.Health, 100);
            player.Stats.Set(CharacterStat.MaxHealth, 100);
            player.EnterOnline(session);
            session.BindPlayer(player);
            player.Playfield = _world;
            player.Position = new Vector3(102, 10, 100);
            _registry.Register(player);
            return player;
        }

        /// <summary><paramref name="initiator"/> opens a trade with <paramref name="partner"/>, as the client's Open does, on the tick.</summary>
        internal void OpenTrade(Player initiator, Player partner)
        {
            lock (_tick)
                Trades.Handle(initiator, new TradeMessage { Identity = initiator.Identity, Target = partner.Identity, Action = TradeAction.Open });
        }

        /// <summary>The character leaves the world as a logout that skips the trade cancel does: off the playfield, its session closed.</summary>
        internal void LeaveWithoutClosingWindows(Player player)
        {
            player.Session?.Close();
            player.Session = null;
            _registry.UnregisterExact(player);
            player.Playfield = null;
        }

        /// <summary>The buyer's character logs in again: a new character object, session and inventory.</summary>
        internal Player Relog()
        {
            Session = new Session();
            Player = new Player(new Identity { Type = IdentityType.SimpleChar, Instance = CharacterId }, Log, _items) { FirstName = "Buyer", Name = "Buyer" };
            Player.Inventory.Apply(new CharacterHydrationResult(), CharacterId, _items);
            Player.Stats.Set(CharacterStat.Level, 100);
            Player.Stats.Set(CharacterStat.Health, 100);
            Player.Stats.Set(CharacterStat.MaxHealth, 100);
            Player.Stats.Set(CharacterStat.Cash, 1000, StatDetail.Base);
            Player.EnterOnline(Session);
            Session.BindPlayer(Player);
            Player.Playfield = _world;
            Player.Position = new Vector3(101, 10, 100);
            _registry.Register(Player);
            return Player;
        }

        /// <summary>A purchase by <paramref name="buyer"/> at the ICC terminal, on the tick.</summary>
        internal PurchaseStatus BuyAs(Player buyer)
        {
            lock (_tick)
                return Trades.BuyForStat(buyer, _terminal.Identity, NcuLowId, NcuLowId, 100, Commendations, Price, new[] { TerminalTemplate });
        }

        /// <summary>The playfield's window check, on the tick.</summary>
        internal void Tick()
        {
            lock (_tick)
                Trades.Tick(_world, 0.1);
        }
    }
}
