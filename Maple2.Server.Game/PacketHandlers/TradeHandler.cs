using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using static Maple2.Model.Error.TradeError;

namespace Maple2.Server.Game.PacketHandlers;

public class TradeHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Trade;

    private enum Command : byte {
        Request = 0,
        Acknowledge = 2,
        Accept = 3,
        Decline = 4,
        Cancel = 7,
        AddItem = 8,
        RemoveItem = 9,
        SetMesos = 10,
        Finalize = 11,
        Complete = 13,
        Unknown14 = 14,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();

        switch (command) {
            case Command.Request:
                HandleRequest(session, packet);
                return;
            case Command.Acknowledge:
                HandleAcknowledge(session, packet);
                return;
            case Command.Accept:
                HandleAccept(session, packet);
                return;
            case Command.Decline:
                HandleDecline(session, packet);
                return;
            case Command.Cancel:
                HandleCancel(session);
                return;
            case Command.AddItem:
                HandleAddItem(session, packet);
                return;
            case Command.RemoveItem:
                HandleRemoveItem(session, packet);
                return;
            case Command.SetMesos:
                HandleSetMesos(session, packet);
                return;
            case Command.Finalize:
                HandleFinalize(session);
                return;
            case Command.Complete:
                HandleComplete(session);
                return;
            case Command.Unknown14:
                HandleBusy(session, packet);
                return;
        }
    }

    private static void HandleRequest(GameSession session, IByteReader packet) {
        if (session.Field == null) {
            return;
        }

        // Nothing enters or leaves a room without rewards: no trade there (the map's trade limit error).
        if (session.Field.NoRewards) {
            session.Send(TradePacket.Error(s_trade_error_mapLimit));
            return;
        }

        if (session.Trade != null) {
            // KMS2 answers a second request while the first still waits with mode 14 (s_trade_already_requested).
            session.Send(session.Trade.IsPendingRequestOf(session) ? TradePacket.AlreadyRequest() : TradePacket.Error(s_trade_error_trading_now));
            return;
        }

        long characterId = packet.ReadLong();
        if (!session.Field.TryGetPlayerById(characterId, out FieldPlayer? target)) {
            session.Send(TradePacket.Error(s_trade_error_decline));
            return;
        }

        if (TradeRules.CheckRequest(session.CharacterId, characterId, session.Buddy.IsBlocked(characterId),
                target.Session.Buddy.IsBlocked(session.CharacterId), session.Player.Position, target.Position,
                session.ServerTableMetadata.ConstantsTable.TradeDistance) is { } error) {
            session.Send(TradePacket.Error(error, name: target.Value.Character.Name));
            return;
        }

        // A player whose connection is lost (extension SessionResume) can answer nothing: as one who is busy.
        if (target.Session.Trade != null || target.Session.Held) {
            session.Send(TradePacket.Error(s_trade_error_already_request, name: target.Value.Character.Name));
            return;
        }

        if (RefuseFlood(session, Environment.TickCount64)) {
            return;
        }

        session.Trade = new TradeManager(session, target.Session);
    }

    // The rate limit on trade requests (CharacterLimits.TradeRequests): only a request that would reach its target
    // takes from it, and a request declined or run out has used its take. A refused one gets the client's own
    // "already requested" answer (mode 14, s_trade_already_requested). A GM is not limited.
    internal static bool RefuseFlood(GameSession session, long now) {
        if (CharacterLimits.Exempt(session.Player.AdminPermissions)) {
            return false;
        }
        session.Limits.Used(now);
        if (session.Limits.TradeRequests.TryTake(now, out _)) {
            return false;
        }
        if (session.Limits.TradeLog.Count(now) is > 0 and int count) {
            Serilog.Log.Logger.ForContext<TradeHandler>().Information("Trade request dropped by the rate limit: {Player} ({CharacterId}) ({Count} since the last line)",
                session.PlayerName, session.CharacterId, count);
        }
        session.Send(TradePacket.AlreadyRequest());
        return true;
    }

    private static void HandleAcknowledge(GameSession session, IByteReader packet) {
        if (session.Field == null) {
            return;
        }

        if (session.Trade != null) {
            session.Send(TradePacket.Error(s_trade_error_trading_now));
            return;
        }

        long characterId = packet.ReadLong();
        if (!session.Field.TryGetPlayerById(characterId, out FieldPlayer? target) || target.Session.Trade == null) {
            session.Send(TradePacket.Error(s_trade_error_decline));
            return;
        }

        // Only the player the request was sent to gets the trade (Acknowledge gives it, under the trade's lock):
        // anyone else naming a trader is refused and holds nothing it could cancel.
        TradeManager trade = target.Session.Trade;
        if (!trade.Acknowledge(session)) {
            session.Send(TradePacket.Error(s_trade_error_decline));
        }
    }

    // Sent instead of Acknowledge when the client cannot show the request (another message box is open).
    private static void HandleBusy(GameSession session, IByteReader packet) {
        long characterId = packet.ReadLong();
        if (session.Field == null || !session.Field.TryGetPlayerById(characterId, out FieldPlayer? requester)) {
            return;
        }

        requester.Session.Trade?.Busy(session);
    }

    private static void HandleAccept(GameSession session, IByteReader packet) {
        long characterId = packet.ReadLong();

        // The client has no mode that closes a request box, so a request that ended while the box was up (the
        // requester left the field or logged out) is told here, when the box is accepted.
        if (session.Trade?.Accept(session) != true) {
            session.Send(TradePacket.Error(s_trade_error_system));
        }
    }

    // The requester's character id. The request box's decline (uimessagebox.cpp:1507) follows Acknowledge, so the
    // receiver holds the trade; the client's own refusal (trade refusal option or GM action block 0x20,
    // CTradeManagerEx::OnTradeRequest trademanagerex_1.cpp:390/397) comes without one, so the request is found
    // through the requester.
    private static void HandleDecline(GameSession session, IByteReader packet) {
        long characterId = packet.ReadLong();

        TradeManager? trade = session.Trade;
        if (trade == null && session.Field != null && session.Field.TryGetPlayerById(characterId, out FieldPlayer? requester)) {
            trade = requester.Session.Trade;
        }
        trade?.Decline(session);
    }

    private static void HandleCancel(GameSession session) {
        TradeManager? trade = session.Trade;
        if (trade == null) {
            return;
        }
        if (!trade.IsTrader(session)) {
            session.Trade = null;
            return;
        }

        trade.Cancel(session);
    }

    private static void HandleAddItem(GameSession session, IByteReader packet) {
        long itemUid = packet.ReadLong();
        int amount = packet.ReadInt();
        int tradeSlot = packet.ReadInt();

        session.Trade?.AddItem(session, itemUid, amount, tradeSlot);
    }

    private static void HandleRemoveItem(GameSession session, IByteReader packet) {
        long itemUid = packet.ReadLong();
        int tradeSlot = packet.ReadInt();

        session.Trade?.RemoveItem(session, itemUid, tradeSlot);
    }

    private static void HandleSetMesos(GameSession session, IByteReader packet) {
        long amount = packet.ReadLong();

        session.Trade?.SetMesos(session, amount);
    }

    private static void HandleFinalize(GameSession session) {
        session.Trade?.Finalize(session);
    }

    private static void HandleComplete(GameSession session) {
        session.Trade?.Complete(session);
    }
}
