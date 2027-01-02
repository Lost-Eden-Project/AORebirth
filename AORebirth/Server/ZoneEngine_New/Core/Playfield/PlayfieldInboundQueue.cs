namespace ZoneEngine_New.Core.Playfield
{
    using System.Threading.Channels;

    using LostEden.Protocol.Messages;

    using ZoneEngine_New.Core.Network;

    internal sealed class PlayfieldInboundQueue
    {
        private readonly Channel<PlayfieldInboundItem> _channel = Channel.CreateUnbounded<PlayfieldInboundItem>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

        public bool TryEnqueue(PlayfieldInboundItem item) =>
            _channel.Writer.TryWrite(item);

        internal bool HasPendingItems => _channel.Reader.TryPeek(out _);

        /// <summary>Called from <see cref="Playfield.Tick"/> only.</summary>
        /// <summary>Stall-watch stage per message type ("in.CharDCMoveMessage"), built once per type.</summary>
        static readonly System.Collections.Concurrent.ConcurrentDictionary<System.Type, string> InboundStageNames = new();

        static string InboundStageName(object body)
            => InboundStageNames.GetOrAdd(body.GetType(), static type => "in." + type.Name);

        static string InboundItemStage(PlayfieldInboundItem item) => item switch
        {
            TransferDepartureInboundItem => "in.transfer-depart",
            TransferArrivalInboundItem => "in.transfer-arrive",
            TransferReturnInboundItem => "in.transfer-return",
            PlayerProjectionInboundItem => "in.projection",
            PlayfieldActionInboundItem => "in.action",
            PendingSpawnInboundItem => "in.spawn",
            PendingReconnectInboundItem => "in.reconnect",
            _ => "in.other"
        };

        // How often one connection's messages may fail before it is closed: a burst, then one every few seconds.
        readonly System.Runtime.CompilerServices.ConditionalWeakTable<IZoneSession, Helpers.RateLimit> _failures = new();

        static Helpers.RateLimit NewFailureLimit(IZoneSession _) => new(20, 0.2);

        /// <summary>
        /// Runs everything queued. An item that fails is logged and ends there: letting it out dropped the rest of the
        /// playfield's tick (loot rolls, trades, saves, movement) for everybody on it. A connection that keeps failing is
        /// closed. A move that fails puts its own state right before it throws (<see cref="PlayfieldTransfer"/>).
        /// </summary>
        public void Drain(IMessageRouter router, SpawnService spawn, Playfield owner)
        {
            while (_channel.Reader.TryRead(out PlayfieldInboundItem? item))
            {
                try
                {
                    Run(item, router, spawn, owner);
                }
                catch (System.Exception exception)
                {
                    var gameplay = item as GameplayInboundItem;
                    owner.ReportInboundFailure(exception, gameplay != null ? InboundStageName(gameplay.Body) : InboundItemStage(item),
                        gameplay?.Session.Player?.Identity.Instance ?? 0);
                    IZoneSession? failing = gameplay?.Session ?? (item as PendingReconnectInboundItem)?.Session
                        ?? (item as PendingSpawnInboundItem)?.Session;
                    // A login that failed before it was in play has nothing to go on with.
                    if (failing != null && (gameplay == null ? failing.State != SessionState.InPlay : !_failures.GetValue(failing, NewFailureLimit).TryTake()))
                        Close(failing, owner);
                }
            }
        }

        static void Close(IZoneSession session, Playfield owner)
        {
            try
            {
                session.Close();
            }
            catch (System.Exception exception)
            {
                owner.ReportInboundFailure(exception, "in.close", 0);
            }
        }

        static void Run(PlayfieldInboundItem item, IMessageRouter router, SpawnService spawn, Playfield owner)
        {
            {
                if (item is not GameplayInboundItem)
                    Metrics.TickStallWatch.Stage(InboundItemStage(item));

                switch (item)
                {
                    case TransferDepartureInboundItem departure:
                        departure.Transfer.Depart();
                        break;
                    case TransferArrivalInboundItem arrival:
                        arrival.Transfer.Arrive();
                        break;
                    case TransferReturnInboundItem returned:
                        returned.Transfer.Return();
                        break;
                    case PlayerProjectionInboundItem projection:
                        if (ReferenceEquals(projection.Player.Playfield, owner))
                            projection.Projection();
                        else
                            projection.Player.Playfield?.DispatchPlayerProjection(projection.Player, projection.Projection);
                        break;

                    case PlayfieldActionInboundItem queued:
                        queued.Action();
                        break;

                    case PendingSpawnInboundItem pendingSpawn:
                        spawn.CompletePendingSpawn(pendingSpawn.Session, pendingSpawn);
                        break;

                    // The character was moved to another phase while the reconnect waited here: it goes after them.
                    case PendingReconnectInboundItem moved when owner.TryForwardToPhase(moved):
                        break;

                    case PendingReconnectInboundItem pendingReconnect:
                        spawn.CompletePendingReconnect(pendingReconnect.Session, pendingReconnect);
                        break;

                    case GameplayInboundItem gameplay:
                        Metrics.TickStallWatch.Stage(
                            InboundStageName(gameplay.Body),
                            gameplay.Session.Player?.Identity.Instance ?? 0);
                        // Module events this message causes carry its receive time as RequestTimestamp.
                        using (Modules.ModuleRequest.Begin(gameplay.ReceivedAt))
                            router.Route(gameplay.Body, gameplay.Session);
                        break;
                }
            }
        }
    }
}
