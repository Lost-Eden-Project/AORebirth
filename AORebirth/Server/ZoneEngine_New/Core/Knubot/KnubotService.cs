namespace ZoneEngine_New.Core.Knubot;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages;
using LostEden.Protocol.Messages.N3Messages;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Trade;

/// <summary>
/// Knubot conversations: open picks the first opener whose conditions pass, each line applies its effects
/// (all or none, at once, before a word of it is queued) and then sends its text, and each reply points at the
/// next line. Inbound messages and <see cref="Tick"/> run on the playfield owner; delays are owner-tick deadlines,
/// never sleeps. One conversation per player. Every step revalidates the session, playfield, NPC and range.
/// </summary>
/// <param name="pick">Index in [0, count) for a <c>{goto}</c> with several lines; <see cref="Random.Shared"/> when null.</param>
public sealed class KnubotService(KnubotCatalog catalog, KnubotEffectServices effects, IZoneLogger logger, Func<long>? milliseconds = null,
    Func<int, int>? pick = null)
{
    /// <summary>Gap between two KnuBot packets, as in the retail captures.</summary>
    const int PacketPacingMilliseconds = 20;

    /// <summary>A conversation with no answer for this long is closed.</summary>
    const long IdleMilliseconds = 10 * 60 * 1000;

    const int DefaultCloseSeconds = 3;

    /// <summary>Characters of a closing line a player is given a second to read, on top of <see cref="DefaultCloseSeconds"/>.</summary>
    const int ReadingCharactersPerSecond = 15;

    const int MaxReadingCloseSeconds = 30;

    /// <summary>
    /// How long a line that ends the chat stays up when it names no CloseSeconds: long enough to read it (bug #219: a
    /// long last line closed after the same 3 seconds as a short one).
    /// </summary>
    static int ReadingCloseSeconds(KnubotLine line)
    {
        int characters = 0;
        foreach (KnubotPiece piece in line.Pieces)
        {
            if (piece is KnubotTextPiece text)
                characters += text.Text.Length;
        }

        return Math.Min(DefaultCloseSeconds + characters / ReadingCharactersPerSecond, MaxReadingCloseSeconds);
    }

    readonly Func<long> _milliseconds = milliseconds ?? (() => Environment.TickCount64);
    readonly Func<int, int> _pick = pick ?? Random.Shared.Next;
    readonly ConcurrentDictionary<int, Conversation> _sessions = new();
    readonly ConditionalWeakTable<Player, HashSet<string>> _met = new();

    /// <summary>
    /// <c>{npcevent N}</c> tags of chats that ended before their text reached them, each raised when it would have
    /// been reached. Locked; ticked by the NPC's playfield.
    /// </summary>
    readonly List<DetachedEvent> _detachedEvents = new();

    readonly record struct DetachedEvent(long DueMs, NpcCharacter Npc, Playfield Playfield, KnubotNpcEvent Event);

    public KnubotCatalog Catalog => catalog;

    /// <summary>
    /// One queued step, in the order written: a packet, a window or npcevent the text has reached, or the end of a line (its
    /// replies, goto or close). Each waits <see cref="DelayMilliseconds"/> after the previous one. A line's takes and
    /// grants are never queued: they are all applied when it is chosen, so a chat that ends mid-line drops only text
    /// and windows, which change nothing the player holds.
    /// </summary>
    sealed class Outgoing
    {
        public MessageBody? Body;
        public KnubotEffect? Window;
        public KnubotLine? Line;
        public int Chain;
        public int DelayMilliseconds;

        public static Outgoing Packet(MessageBody body, int delay) => new() { Body = body, DelayMilliseconds = delay };

        public static Outgoing Open(KnubotEffect window, KnubotLine line, int chain, int delay)
            => new() { Window = window, Line = line, Chain = chain, DelayMilliseconds = delay };

        public static Outgoing Finish(KnubotLine line, int chain, int delay)
            => new() { Line = line, Chain = chain, DelayMilliseconds = delay };
    }

    sealed class Conversation(Player player, IZoneSession transport, NpcCharacter npc, Playfield playfield, KnubotScript script, bool met, long now)
    {
        public readonly Player Player = player;
        public readonly IZoneSession Transport = transport;
        public readonly NpcCharacter Npc = npc;
        public readonly Playfield Playfield = playfield;
        public readonly KnubotScript Script = script;
        public readonly bool Met = met;
        public readonly Queue<Outgoing> Packets = new();
        public KnubotReply[] Replies = [];
        public long LastSentAt;
        public long LastActivityAt = now;
        public bool Closing;
    }

    /// <summary>
    /// True when the NPC has a script or the player is already in a Knubot chat (refused); false when the
    /// NPC has nothing to say.
    /// </summary>
    public bool TryOpen(IZoneSession transport, Identity target)
    {
        if (!Current(transport, out Player player, out Playfield playfield))
            return false;

        Conversation? opened = null;
        lock (player.PersistenceGate)
        {
            if (_sessions.TryGetValue(player.Identity.Instance, out Conversation? previous))
            {
                if (Valid(previous))
                {
                    logger.Info(string.Format(CultureInfo.InvariantCulture,
                        "Knubot: char={0} clicked an NPC while a chat with {1} ({2}) is still open; ignored",
                        player.Identity.Instance, previous.Npc.Name, previous.Script.Id));
                    return true;
                }

                Remove(previous);
            }

            if (!playfield.GetRequiredService<DynelRegistry>().TryGet(target, out var dynel) || dynel is not NpcCharacter npc
                || !catalog.TryResolve(npc, out KnubotScript script))
                return false;

            if (!InReach(player, npc))
            {
                logger.Info(string.Format(CultureInfo.InvariantCulture, "Knubot {0}: char={1} is out of reach of {2}",
                    script.Id, player.Identity.Instance, npc.Name));
                return true;
            }

            HashSet<string> met = _met.GetValue(player, _ => new HashSet<string>(StringComparer.Ordinal));
            var conversation = new Conversation(player, transport, npc, playfield, script, met.Contains(script.Id), _milliseconds());
            KnubotContext context = Context(conversation);
            KnubotOpener? opener = script.Openers.FirstOrDefault(x => x.Passes(context));
            if (opener == null)
            {
                logger.Info(string.Format(CultureInfo.InvariantCulture, "Knubot {0}: no opener applies for char={1}",
                    script.Id, player.Identity.Instance));
                return true;
            }

            if (opener.Vicinity != null)
            {
                met.Add(script.Id);
                playfield.GetService<ZoneEngine_New.Core.Chat.VicinityChatRelay>()?.Speak(npc, opener.Vicinity);
                return true;
            }

            if (!_sessions.TryAdd(player.Identity.Instance, conversation))
                return true;

            met.Add(script.Id);
            npc.Brain?.BeginConversation(player);
            conversation.Packets.Enqueue(Outgoing.Packet(new KnuBotOpenChatWindowMessage
            {
                Identity = player.Identity, Target = npc.Identity, Unknown1 = 2, Unknown2 = 1
            }, 0));
            Say(conversation, opener.Say!, 0);
            Pump(conversation);
            opened = conversation;
        }

        // Outside the player's gate: module handlers never run under it.
        Modules.ModuleHooks.KnubotChatOpened(playfield, player, opened.Npc, opened.Script.Id);
        return true;
    }

    /// <summary>True when the answer belongs to this player's Knubot chat with <paramref name="target"/>.</summary>
    public bool TryAnswer(IZoneSession transport, Identity target, int wireAnswer)
    {
        if (!TryConversation(transport, target, out Conversation conversation))
            return false;

        lock (conversation.Player.PersistenceGate)
        {
            // Answers are only taken once the whole line is on screen, and only for a listed reply.
            if (!Valid(conversation) || conversation.Closing || conversation.Packets.Count != 0
                || wireAnswer < 0 || wireAnswer >= conversation.Replies.Length)
                return true;

            KnubotReply reply = conversation.Replies[wireAnswer];
            conversation.LastActivityAt = _milliseconds();
            // State may have changed since the list was sent (trade, another NPC); recheck before acting.
            if (!KnubotCondition.All(reply.If, Context(conversation)))
                return true;

            KnubotReply[] offered = conversation.Replies;
            conversation.Replies = [];
            if (conversation.Script.IsDeadEnd(reply))
            {
                // No content behind this reply yet: say so and put the same choices back.
                conversation.Packets.Enqueue(Outgoing.Packet(Append(conversation, string.Format(CultureInfo.InvariantCulture,
                    "<font color=#FF0000>[Debug] Dead end: '{0}' has no content yet.</font>", Render(conversation, reply.Text)), 0), 0));
                QueueReplies(conversation, offered);
            }
            else
                Continue(conversation, reply.Goto);

            Pump(conversation);
            return true;
        }
    }

    /// <summary>Goes where a reply or trade points: a line, <c>close</c>, or <c>opener</c>.</summary>
    void Continue(Conversation conversation, string target)
    {
        if (target == KnubotScript.CloseTarget)
        {
            QueueClose(conversation, DefaultCloseSeconds);
            return;
        }

        if (target != KnubotScript.OpenerTarget)
        {
            Say(conversation, target, 0);
            return;
        }

        KnubotContext context = Context(conversation);
        KnubotOpener? opener = conversation.Script.Openers.FirstOrDefault(x => x.Passes(context));
        if (opener?.Say == null)
        {
            if (opener?.Vicinity != null)
                conversation.Playfield.GetService<ZoneEngine_New.Core.Chat.VicinityChatRelay>()?.Speak(conversation.Npc, opener.Vicinity);
            QueueClose(conversation, DefaultCloseSeconds);
        }
        else
            Say(conversation, opener.Say, 0);
    }

    /// <summary>Text the Give Item window is opened with; the client needs at least one character.</summary>
    public static string TradeText(NpcCharacter npc) => string.IsNullOrWhiteSpace(npc.Name) ? "Trade" : npc.Name;

    /// <summary>
    /// The player opened the Give Item window on the NPC directly. Joins the chat already open with that NPC, or opens
    /// one without an opener line, so a matching trade has somewhere to say its line. True when the NPC has a script.
    /// </summary>
    public bool TryStartTrade(IZoneSession transport, Identity target)
    {
        if (!Current(transport, out Player player, out Playfield playfield))
            return false;

        lock (player.PersistenceGate)
        {
            if (!playfield.GetRequiredService<DynelRegistry>().TryGet(target, out var dynel) || dynel is not NpcCharacter npc
                || !catalog.TryResolve(npc, out KnubotScript script))
                return false;

            // A script with only a TradeRefused line still opens the window: the NPC takes nothing and says it.
            if ((script.Trades.Length == 0 && script.TradeRefused == null) || !InReach(player, npc))
                return true;

            if (_sessions.TryGetValue(player.Identity.Instance, out Conversation? conversation))
            {
                bool usable = Valid(conversation) && !conversation.Closing;
                if (usable && !ReferenceEquals(conversation.Npc, npc))
                    return true;

                if (!usable)
                {
                    Remove(conversation);
                    conversation = null;
                }
            }

            if (conversation == null)
            {
                HashSet<string> met = _met.GetValue(player, _ => new HashSet<string>(StringComparer.Ordinal));
                conversation = new Conversation(player, transport, npc, playfield, script, met.Contains(script.Id), _milliseconds());
                if (!_sessions.TryAdd(player.Identity.Instance, conversation))
                    return true;

                met.Add(script.Id);
                npc.Brain?.BeginConversation(player);
                conversation.Packets.Enqueue(Outgoing.Packet(new KnuBotOpenChatWindowMessage
                {
                    Identity = player.Identity, Target = npc.Identity, Unknown1 = 2, Unknown2 = 1
                }, 0));
                Pump(conversation);
            }

            conversation.LastActivityAt = _milliseconds();
            effects.Trades.TryOpenKnubot(player, npc, TradeText(npc), script.TradeSlots);
            return true;
        }
    }

    /// <summary>An item put into or taken out of the Give Item window.</summary>
    public bool TryTrade(IZoneSession transport, KnuBotTradeMessage message)
    {
        if (!TryConversation(transport, message.Target, out Conversation conversation))
            return false;

        lock (conversation.Player.PersistenceGate)
        {
            if (!Valid(conversation))
                return true;

            conversation.LastActivityAt = _milliseconds();
            effects.Trades.HandleKnubot(conversation.Player, message);
            return true;
        }
    }

    /// <summary>
    /// The player accepted or declined the Give Item window. On accept the first trade whose conditions pass and
    /// which the window matches exactly is taken and the chat goes to its Goto; anything else hands every item back
    /// and refunds the <paramref name="credits"/> the client already took off its Cash.
    /// </summary>
    public bool TryFinishTrade(IZoneSession transport, Identity target, bool decline, int credits)
    {
        if (!TryConversation(transport, target, out Conversation conversation))
        {
            // No chat behind the window (it closed meanwhile): hand everything back.
            if (Current(transport, out Player player, out _))
            {
                lock (player.PersistenceGate)
                {
                    if (effects.Trades.TryGetSession(player, out TradeSession orphan) && orphan.Kind == TradeKind.Knubot
                        && orphan.Npc != null && orphan.Npc.Identity == target)
                        effects.Trades.EndKnubot(player, orphan.Npc, decline ? 0 : credits, "no chat");
                }
            }

            return false;
        }

        lock (conversation.Player.PersistenceGate)
        {
            Player player = conversation.Player;
            NpcCharacter npc = conversation.Npc;
            if (!effects.Trades.TryGetKnubot(player, npc, out TradeSession session))
                return true;

            int refund = decline ? 0 : credits;
            if (decline)
            {
                effects.Trades.EndKnubot(player, npc, refund, "declined");
                return true;
            }

            // Like answers, a trade is only taken once the NPC's current line is fully out.
            if (!Valid(conversation) || conversation.Closing || conversation.Packets.Count != 0)
            {
                effects.Trades.EndKnubot(player, npc, refund, "npc busy");
                return true;
            }

            KnubotContext context = Context(conversation);
            ZoneEngine_New.Core.Inventory.Item[] offered = session.InitiatorOffer.Items.Values.ToArray();
            KnubotTrade? trade = conversation.Script.Trades.FirstOrDefault(x => KnubotCondition.All(x.If, context) && x.Matches(offered, credits));
            if (trade == null || (!trade.InspectItems && !effects.Trades.TryCommitKnubot(player, npc, credits)))
            {
                effects.Trades.EndKnubot(player, npc, refund, trade == null ? "no matching trade" : "commit failed");
                // The items are back with the player; a script may have the NPC say why.
                if (trade == null && conversation.Script.TradeRefused is string refused)
                {
                    conversation.LastActivityAt = _milliseconds();
                    conversation.Replies = [];
                    Continue(conversation, refused);
                    Pump(conversation);
                }

                return true;
            }

            // Inspected, not given: everything offered goes back (as on a refusal), then the trade's line runs.
            if (trade.InspectItems)
                effects.Trades.EndKnubot(player, npc, refund, "inspected");

            logger.Info(string.Format(CultureInfo.InvariantCulture, "Knubot {0}: trade '{1}' {2} char={3}",
                conversation.Script.Id, trade.Id, trade.InspectItems ? "inspected for" : "taken from", player.Identity.Instance));
            conversation.LastActivityAt = _milliseconds();
            conversation.Replies = [];
            Continue(conversation, trade.Goto);
            Pump(conversation);
            return true;
        }
    }

    /// <summary>True when the close belongs to this player's Knubot chat with <paramref name="target"/>.</summary>
    public bool TryClose(IZoneSession transport, Identity target)
    {
        if (!TryConversation(transport, target, out Conversation conversation))
            return false;

        lock (conversation.Player.PersistenceGate)
        {
            Remove(conversation);
            transport.Send(CloseMessage(conversation, DefaultCloseSeconds));
            return true;
        }
    }

    public bool HasSession(Player player)
        => _sessions.TryGetValue(player.Identity.Instance, out Conversation? conversation) && ReferenceEquals(conversation.Player, player);

    public void Tick(Playfield playfield)
    {
        RaiseDetachedEvents(playfield);
        foreach (Conversation conversation in _sessions.Values)
        {
            if (!ReferenceEquals(conversation.Playfield, playfield))
                continue;

            // A write-behind thread holds the gate while it stores this player (a checkpoint, the inventory, a queued
            // quest reward): this chat waits a tick rather than stalling the playfield on the database.
            object gate = conversation.Player.PersistenceGate;
            if (!Monitor.TryEnter(gate))
                continue;
            try
            {
                if (!Valid(conversation))
                {
                    // Walked away, NPC died, zoned or logged off: close the window if the player is still here, saying why.
                    Remove(conversation);
                    if (Current(conversation.Transport, out Player player, out _) && ReferenceEquals(player, conversation.Player))
                        conversation.Transport.Send(CloseMessage(conversation, 0, LostReason(player, conversation.Npc)));
                }
                else if (!conversation.Closing && _milliseconds() - conversation.LastActivityAt > IdleMilliseconds)
                {
                    Remove(conversation);
                    conversation.Transport.Send(CloseMessage(conversation, 0));
                }
                else
                    Pump(conversation);
            }
            finally
            {
                Monitor.Exit(gate);
            }
        }
    }

    public void Shutdown(Playfield playfield)
    {
        foreach (Conversation conversation in _sessions.Values)
        {
            if (ReferenceEquals(conversation.Playfield, playfield))
                lock (conversation.Player.PersistenceGate) Remove(conversation);
        }

        lock (_detachedEvents)
            _detachedEvents.RemoveAll(entry => ReferenceEquals(entry.Playfield, playfield));
    }

    /// <summary>Raises the due <c>{npcevent}</c> tags of ended chats on this playfield.</summary>
    void RaiseDetachedEvents(Playfield playfield)
    {
        List<DetachedEvent>? due = null;
        lock (_detachedEvents)
        {
            if (_detachedEvents.Count == 0)
                return;

            long now = _milliseconds();
            for (int i = _detachedEvents.Count - 1; i >= 0; i--)
            {
                DetachedEvent entry = _detachedEvents[i];
                if (!ReferenceEquals(entry.Playfield, playfield) || entry.DueMs > now)
                    continue;

                (due ??= new List<DetachedEvent>()).Add(entry);
                _detachedEvents.RemoveAt(i);
            }
        }

        if (due == null)
            return;

        // Collected newest first; raised in the order written.
        for (int i = due.Count - 1; i >= 0; i--)
            due[i].Event.Raise(due[i].Npc, playfield);
    }

    /// <summary>
    /// Checks all of the line's effects, applies them at once (the caller holds the player's persistence gate),
    /// then queues its text in the order written, and its end. A line whose effects cannot all be applied says its
    /// Fail line instead; one whose effect still fails before any grant landed gives back what it took first.
    /// </summary>
    void Say(Conversation conversation, string lineId, int chain)
    {
        if (chain > KnubotCatalog.MaxChain || !conversation.Script.Lines.TryGetValue(lineId, out KnubotLine? line))
        {
            logger.Warn(string.Format(CultureInfo.InvariantCulture, "Knubot {0}: chain stopped at line '{1}' for char={2}",
                conversation.Script.Id, lineId, conversation.Player.Identity.Instance));
            QueueClose(conversation, DefaultCloseSeconds);
            return;
        }

        if (!KnubotEffect.CanApplyAll(line.Effects, Context(conversation), effects))
        {
            logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Knubot {0}: line '{1}' cannot run for char={2}: {3}; {4}",
                conversation.Script.Id, lineId, conversation.Player.Identity.Instance, BlockingEffect(conversation, line),
                line.Fail != null ? "saying '" + line.Fail + "'" : "closing (no Fail line)"));
            Fail(conversation, line, chain);
            return;
        }

        if (!KnubotEffect.ApplyAll(line.Effects, Context(conversation), effects, out string failure))
        {
            logger.Warn(string.Format(CultureInfo.InvariantCulture,
                "Knubot {0}: line '{1}' stopped for char={2}: {3}; {4}",
                conversation.Script.Id, lineId, conversation.Player.Identity.Instance, failure,
                line.Fail != null ? "saying '" + line.Fail + "'" : "closing (no Fail line)"));
            Fail(conversation, line, chain);
            return;
        }

        // Applied, but a grant after the first one landed did not, or a take came up short: the line stands.
        if (failure.Length != 0)
            logger.Warn(string.Format(CultureInfo.InvariantCulture, "Knubot {0}: line '{1}' for char={2}: {3}",
                conversation.Script.Id, lineId, conversation.Player.Identity.Instance, failure));

        int pendingDelay = QueueText(conversation, line, chain);
        conversation.Packets.Enqueue(Outgoing.Finish(line, chain, pendingDelay));
    }

    /// <summary>The first of the line's effects that cannot be applied, or the inventory space they need together.</summary>
    string BlockingEffect(Conversation conversation, KnubotLine line)
    {
        KnubotContext context = Context(conversation);
        if (!conversation.Player.Inventory.IsHydrated)
            return "inventory not loaded";
        var plan = new KnubotPlan();
        foreach (KnubotEffect effect in line.Effects)
        {
            if (!effect.Check(context, plan, effects))
                return effect.ToString();
        }

        return "needs room for " + plan.SlotsNeeded + " items, has " + KnubotEffect.RoomFor(line.Effects, conversation.Player);
    }

    void Fail(Conversation conversation, KnubotLine line, int chain)
    {
        if (line.Fail != null)
            Say(conversation, line.Fail, chain + 1);
        else
            QueueClose(conversation, DefaultCloseSeconds);
    }

    /// <summary>The line's text and effects are done: continue to its goto, or send its replies, or close.</summary>
    void Finish(Conversation conversation, KnubotLine line, int chain)
    {
        if (line.Goto != null)
        {
            // Picked here on the server, once the line is out: the client never names the branch.
            string next = line.Goto.Length == 1 ? line.Goto[0] : line.Goto[_pick(line.Goto.Length)];
            if (line.Goto.Length > 1)
                logger.Info(string.Format(CultureInfo.InvariantCulture, "Knubot {0}: line '{1}' picked '{2}' for char={3}",
                    conversation.Script.Id, line.Id, next, conversation.Player.Identity.Instance));
            Say(conversation, next, chain + 1);
            return;
        }

        // Evaluated after the line's effects, so a reply can depend on what the line just gave.
        KnubotContext context = Context(conversation);
        KnubotReply[] visible = line.Replies.Where(x => KnubotCondition.All(x.If, context)).ToArray();

        // A line that opened the Give Item window waits for the trade rather than closing (which would cancel it).
        if (line.CloseSeconds == null && visible.Length == 0 && effects.Trades.TryGetKnubot(conversation.Player, conversation.Npc, out _))
        {
            QueueReplies(conversation, [KnubotScript.Goodbye]);
            return;
        }

        if (line.CloseSeconds != null || visible.Length == 0)
        {
            QueueClose(conversation, line.CloseSeconds ?? ReadingCloseSeconds(line));
            return;
        }

        QueueReplies(conversation, [.. visible, KnubotScript.Goodbye]);
    }

    /// <summary>The wire index is the position in this list; hidden replies can never be picked.</summary>
    void QueueReplies(Conversation conversation, KnubotReply[] replies)
    {
        conversation.Replies = replies;
        conversation.Packets.Enqueue(Outgoing.Packet(new KnuBotAnswerListMessage
        {
            Identity = conversation.Player.Identity,
            Target = conversation.Npc.Identity,
            Unknown1 = 2,
            DialogOptions = replies.Select(x => new KnuBotDialogOption { Text = Render(conversation, x.Text) }).ToArray()
        }, 0));
    }

    /// <summary>
    /// One AppendText per run of spoken or emote text; a delay starts a new packet held back that long. A window or
    /// npcevent is queued where it was written; any other effect piece is already applied (<see cref="Say"/>) and takes no place
    /// in the queue. Text is sent as written: the
    /// client joins packets without a separator, so line breaks are the author's \n. Returns a delay left over
    /// after the last piece.
    /// </summary>
    int QueueText(Conversation conversation, KnubotLine line, int chain)
    {
        var text = new StringBuilder();
        bool emote = false;
        int delay = 0;

        void Flush()
        {
            string value = text.ToString();
            // Whitespace alone (a \n before a delay) rides along with the next packet.
            if (value.Trim().Length == 0)
                return;

            text.Clear();
            conversation.Packets.Enqueue(Outgoing.Packet(Append(conversation, value, emote ? 1 : 0), delay));
            delay = 0;
        }

        foreach (KnubotPiece piece in line.Pieces)
        {
            switch (piece)
            {
                case KnubotDelayPiece pause:
                    Flush();
                    delay += pause.Milliseconds;
                    break;

                case KnubotEffectPiece { Effect.Phase: KnubotEffectPhase.Window or KnubotEffectPhase.Event } window:
                    Flush();
                    conversation.Packets.Enqueue(Outgoing.Open(window.Effect, line, chain, delay));
                    delay = 0;
                    break;

                case KnubotEffectPiece:
                    break;

                case KnubotTextPiece part:
                    if (part.Emote != emote)
                    {
                        Flush();
                        emote = part.Emote;
                    }

                    text.Append(Render(conversation, part));
                    break;
            }
        }

        Flush();
        return delay;
    }

    void QueueClose(Conversation conversation, int seconds)
    {
        conversation.Replies = [];
        conversation.Closing = true;
        conversation.Packets.Enqueue(Outgoing.Packet(CloseMessage(conversation, seconds), 0));
    }

    /// <summary>
    /// Runs every step that is due. Packets are paced; a window or a line end runs as soon as its delay has passed.
    /// </summary>
    void Pump(Conversation conversation)
    {
        while (conversation.Packets.Count != 0)
        {
            long now = _milliseconds();
            Outgoing next = conversation.Packets.Peek();
            int wait = next.Body != null ? Math.Max(PacketPacingMilliseconds, next.DelayMilliseconds) : next.DelayMilliseconds;
            if (now - conversation.LastSentAt < wait)
                return;

            conversation.Packets.Dequeue();
            if (next.Body != null)
            {
                conversation.Transport.Send(next.Body);
                conversation.LastSentAt = now;
                conversation.LastActivityAt = now;
                if (conversation.Closing && conversation.Packets.Count == 0)
                    Remove(conversation);
                return;
            }

            // A served delay counts from here for whatever follows.
            if (next.DelayMilliseconds > 0)
                conversation.LastSentAt = now;

            if (next.Window == null)
                Finish(conversation, next.Line!, next.Chain);
            else if (next.Window is KnubotNpcEvent npcEvent)
                npcEvent.Raise(conversation.Npc, conversation.Playfield);
            else if (!OpenWindow(conversation, next.Window, next.Line!, next.Chain))
                return;
        }
    }

    /// <summary>
    /// Opens a window the line's text has reached, after one more check against the player as they are now. A line
    /// that is only text and windows says its Fail line instead when the window will not open; one whose takes and
    /// grants already applied stands, and the miss is logged. False when the rest of the line was dropped.
    /// </summary>
    bool OpenWindow(Conversation conversation, KnubotEffect window, KnubotLine line, int chain)
    {
        KnubotContext context = Context(conversation);
        if (window.EndsChat && window.Check(context, new KnubotPlan(), effects))
        {
            // The player leaves the NPC: the chat closes before the move, and the rest of the line is dropped.
            Remove(conversation);
            conversation.Transport.Send(CloseMessage(conversation, 0));
            if (!window.Apply(context, effects))
                logger.Warn(string.Format(CultureInfo.InvariantCulture, "Knubot {0}: {1} did not apply on line '{2}' for char={3}",
                    conversation.Script.Id, window, line.Id, conversation.Player.Identity.Instance));
            return false;
        }

        if (window.Check(context, new KnubotPlan(), effects) && window.Apply(context, effects))
            return true;

        if (line.Effects.Any(effect => effect.Phase != KnubotEffectPhase.Window))
        {
            logger.Warn(string.Format(CultureInfo.InvariantCulture, "Knubot {0}: {1} did not open on line '{2}' for char={3}; the line's effects stand",
                conversation.Script.Id, window, line.Id, conversation.Player.Identity.Instance));
            return true;
        }

        logger.Info(string.Format(CultureInfo.InvariantCulture, "Knubot {0}: {1} no longer applies on line '{2}' for char={3}",
            conversation.Script.Id, window, line.Id, conversation.Player.Identity.Instance));
        conversation.Packets.Clear();
        Fail(conversation, line, chain);
        return false;
    }

    void Remove(Conversation conversation)
    {
        // Every chat ends here: the NPC may walk on (NpcBrain.IsHeldByConversation).
        if (_sessions.TryRemove(new KeyValuePair<int, Conversation>(conversation.Player.Identity.Instance, conversation)))
            conversation.Npc.Brain?.EndConversation(conversation.Player);
        DetachEvents(conversation);
        conversation.Packets.Clear();
        conversation.Replies = [];
        effects.Trades.EndKnubot(conversation.Player, conversation.Npc, 0, "chat closed");
    }

    /// <summary>
    /// Keeps the <c>{npcevent}</c> tags still queued in an ending chat, each due when <see cref="Pump"/> would have
    /// reached it: the line was chosen, so its events stand like its grants.
    /// </summary>
    void DetachEvents(Conversation conversation)
    {
        long now = _milliseconds();
        long at = conversation.LastSentAt;
        List<DetachedEvent>? detached = null;
        foreach (Outgoing next in conversation.Packets)
        {
            int wait = next.Body != null ? Math.Max(PacketPacingMilliseconds, next.DelayMilliseconds) : next.DelayMilliseconds;
            long due = Math.Max(now, at + wait);
            if (next.Body != null || next.DelayMilliseconds > 0)
                at = due;
            if (next.Window is KnubotNpcEvent npcEvent)
                (detached ??= new List<DetachedEvent>()).Add(new DetachedEvent(due, conversation.Npc, conversation.Playfield, npcEvent));
        }

        if (detached != null)
            lock (_detachedEvents) _detachedEvents.AddRange(detached);
    }

    KnubotContext Context(Conversation conversation)
        => new(conversation.Player, conversation.Npc, conversation.Script, conversation.Met, effects.Quests);

    static string Render(Conversation conversation, KnubotTextPiece[] pieces)
    {
        var text = new StringBuilder();
        foreach (KnubotTextPiece piece in pieces)
            text.Append(Render(conversation, piece));
        return text.ToString().Trim();
    }

    static string Render(Conversation conversation, KnubotTextPiece piece) => piece.Kind switch
    {
        KnubotTextKind.PlayerName => string.IsNullOrWhiteSpace(conversation.Player.Name) ? "stranger" : conversation.Player.Name,
        KnubotTextKind.NpcName => conversation.Npc.Name ?? string.Empty,
        _ => piece.Text
    };

    static KnuBotAppendTextMessage Append(Conversation conversation, string text, int kind) => new()
    {
        Identity = conversation.Player.Identity, Target = conversation.Npc.Identity, Unknown1 = 2, Kind = kind, Text = text
    };

    static KnuBotCloseChatWindowMessage CloseMessage(Conversation conversation, int seconds, string? text = null) => new()
    {
        Identity = conversation.Player.Identity, Target = conversation.Npc.Identity, Unknown = 0, Unknown1 = 2, Seconds = seconds, Text = text ?? string.Empty
    };

    /// <summary>Retail's line for a chat that ended by itself: the NPC is gone, or the player walked off (team request #157).</summary>
    static string LostReason(Player player, NpcCharacter npc)
        => npc.IsDead || npc.Playfield == null || !ReferenceEquals(player.Playfield, npc.Playfield)
            ? npc.Name + " is no longer available for conversation."
            : "You are too far away from " + npc.Name + " to continue this conversation.";

    bool TryConversation(IZoneSession transport, Identity target, out Conversation conversation)
    {
        conversation = null!;
        return Current(transport, out Player player, out _) && _sessions.TryGetValue(player.Identity.Instance, out conversation!)
            && ReferenceEquals(conversation.Player, player) && ReferenceEquals(conversation.Transport, transport)
            && conversation.Npc.Identity == target;
    }

    bool Valid(Conversation conversation) => Current(conversation.Transport, out Player player, out Playfield playfield)
        && ReferenceEquals(player, conversation.Player) && ReferenceEquals(playfield, conversation.Playfield)
        && InReach(player, conversation.Npc)
        && _sessions.TryGetValue(player.Identity.Instance, out Conversation? current) && ReferenceEquals(current, conversation);

    static bool InReach(Player player, NpcCharacter npc)
        => npc.Playfield != null && ReferenceEquals(player.Playfield, npc.Playfield) && !npc.IsDead
            && player.GetEdgeDistanceTo(npc) <= LootableDynel.OpenRange;

    static bool Current(IZoneSession transport, out Player player, out Playfield playfield)
    {
        player = transport?.Player!;
        playfield = player?.Playfield!;
        return transport != null && transport.State == SessionState.InPlay && player != null && playfield != null
            && ReferenceEquals(player.Session, transport) && !player.IsDead && !player.IsPersistenceQuarantined
            && player.Inventory.IsHydrated && playfield.GetRequiredService<DynelRegistry>().TryGet(player.Identity, out var current)
            && ReferenceEquals(current, player);
    }
}
