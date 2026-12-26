using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

public class MapleopolyHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Mapleopoly;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required ItemMetadataStorage ItemMetadata { private get; init; }
    // ReSharper restore All
    #endregion

    private enum Command : byte {
        Load = 0,
        Roll = 1,
        Result = 3,
        DebugDice = 5,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Load:
                HandleLoad(session);
                return;
            case Command.Roll:
                HandleRoll(session);
                return;
            case Command.Result:
                HandleResult(session);
                return;
            case Command.DebugDice:
                if (!GmCheck.Allow(session, OpCode, (int) command)) {
                    return;
                }

                // The debug dice button: one roll with the two dice the GM picked. It costs what a roll costs.
                int debugDice1 = packet.ReadInt();
                int debugDice2 = packet.ReadInt();
                if (!DebugButtonRules.DiceAllowed(debugDice1, debugDice2)) {
                    return;
                }
                HandleRoll(session, debugDice1, debugDice2);
                return;
        }
    }

    // With no live board the client is told it cannot roll right now (its error 5): the notice shows and the dice
    // button turns back on, where silence would leave the button off. The same for a board without a tile.
    private static (GameEvent, BlueMarble)? LiveBoard(GameSession session) {
        GameEvent? gameEvent = session.FindEvent(GameEventType.BlueMarble).FirstOrDefault();
        if (gameEvent?.Metadata.Data is not BlueMarble { Slots.Length: > 0 } blueMarble) {
            session.Send(MapleopolyPacket.Error(MapleopolyError.s_bluemarble_result_dice_not_complete));
            return null;
        }
        return (gameEvent, blueMarble);
    }

    private void HandleLoad(GameSession session) {
        if (LiveBoard(session) is not (GameEvent gameEvent, BlueMarble blueMarble)) {
            return;
        }

        SettleOpenResult(session, gameEvent, blueMarble);
        (int totalSlotValue, int freeRollValue) = Position(session, gameEvent);

        // The client shows the fourth value as the ticket count one roll costs; it counts the owned tickets itself.
        session.Send(MapleopolyPacket.Load(blueMarble.Slots, blueMarble.RequiredItem.ItemId, totalSlotValue, freeRollValue, blueMarble.RequiredItem.Amount));
    }

    private void HandleRoll(GameSession session, int dice1 = 0, int dice2 = 0) {
        if (LiveBoard(session) is not (GameEvent gameEvent, BlueMarble blueMarble)) {
            return;
        }

        // The last roll's result was never asked for (a logout, a crash or a closed page in between): it is paid before
        // it is replaced. A refused store rolls nothing.
        if (!SettleOpenResult(session, gameEvent, blueMarble)) {
            session.Send(MapleopolyPacket.Error(MapleopolyError.s_bluemarble_result_dice_not_complete));
            return;
        }
        (int totalSlotValue, int freeRollValue) = Position(session, gameEvent);
        // The position before the roll, with no open result: written again when the ticket left the bag before its take.
        if (EventClaim.Marks(session, Marks(gameEvent, totalSlotValue, freeRollValue, 0)) is not var (writeBack, _)) {
            session.Send(MapleopolyPacket.Error(MapleopolyError.s_bluemarble_result_consume_fail));
            return;
        }

        IReadOnlyList<(long Uid, int Amount)>? tickets = [];
        if (freeRollValue > 0) {
            freeRollValue--;
        } else {
            tickets = session.Item.Inventory.PlanItemComponents([blueMarble.RequiredItem]);
            if (tickets == null) {
                session.Send(MapleopolyPacket.Error(MapleopolyError.s_bluemarble_result_consume_fail));
                return;
            }
        }

        // roll two dice, unless the GM debug button gave them
        if (!DebugButtonRules.DiceAllowed(dice1, dice2)) {
            dice1 = Random.Shared.Next(1, 7);
            dice2 = Random.Shared.Next(1, 7);
        }

        (totalSlotValue, freeRollValue) = DebugButtonRules.AfterRoll(totalSlotValue, freeRollValue, dice1, dice2);

        // The ticket (or the free roll), the new position and the open result are stored in one transaction. Before, only
        // the ticket was stored, and the roll was kept in memory: a crash or a logout before its result lost it.
        if (EventClaim.Marks(session, Marks(gameEvent, totalSlotValue, freeRollValue, 1)) is not var (save, set)
            || !StoredGift.Give(session, [], tickets, save, set, writeBack: writeBack)) {
            session.Send(MapleopolyPacket.Error(MapleopolyError.s_bluemarble_result_consume_fail));
            return;
        }
        session.GameEvent.Mapleopoly.Rolled();
        session.Send(MapleopolyPacket.Roll(totalSlotValue, dice1, dice2, freeRollValue));
    }

    private static List<EventClaim.Mark> Marks(GameEvent gameEvent, int totalSlotValue, int freeRollValue, int resultPending) => [
        EventClaim.Of(gameEvent.Id, GameEventUserValueType.MapleopolyFreeRollAmount, freeRollValue),
        EventClaim.Of(gameEvent.Id, GameEventUserValueType.MapleopolyTotalSlotCount, totalSlotValue),
        EventClaim.Of(gameEvent.Id, GameEventUserValueType.MapleopolyResultPending, resultPending),
    ];

    private void HandleResult(GameSession session) {
        if (LiveBoard(session) is not (GameEvent gameEvent, BlueMarble blueMarble)) {
            return;
        }

        if (PayResult(session, gameEvent, blueMarble, out bool refused) is not { } slot) {
            // Not stored: the result stays open, and the client may roll or open the board again to get it.
            if (refused) {
                session.Send(MapleopolyPacket.Error(MapleopolyError.s_bluemarble_result_dice_not_complete));
            }
            return;
        }
        (int totalSlotValue, int freeRollValue) = Position(session, gameEvent);
        session.Send(MapleopolyPacket.Result(slot, totalSlotValue, freeRollValue));
    }

    // The board position (never wrapped) and the free rolls. Holds the open result's value too, and takes a stored open
    // result into the session's turn.
    private static (int TotalSlot, int FreeRolls) Position(GameSession session, GameEvent gameEvent) {
        int freeRolls = session.GameEvent.Get(GameEventUserValueType.MapleopolyFreeRollAmount, gameEvent.Id, gameEvent.EndTime).Int();
        int totalSlot = session.GameEvent.Get(GameEventUserValueType.MapleopolyTotalSlotCount, gameEvent.Id, gameEvent.EndTime).Int();
        if (session.GameEvent.Get(GameEventUserValueType.MapleopolyResultPending, gameEvent.Id, gameEvent.EndTime).Int() == 1) {
            session.GameEvent.Mapleopoly.Rolled();
        }
        return (totalSlot, freeRolls);
    }

    // Pays a result still open, and the results of the tiles its move tiles lead to (at most one round of the board).
    // False when a store refused it; a tile whose item cannot be made does not hold the board.
    private bool SettleOpenResult(GameSession session, GameEvent gameEvent, BlueMarble blueMarble) {
        for (int i = 0; i < blueMarble.Slots.Length; i++) {
            if (PayResult(session, gameEvent, blueMarble, out bool refused) == null) {
                return !refused;
            }
        }
        return true;
    }

    // Pays the open result: the tile's item (or its move) and the result's state are stored in one transaction. Null
    // when none is open, when the tile's item cannot be made, or when the store refused it (refused); the result stays
    // open then.
    private BlueMarble.Slot? PayResult(GameSession session, GameEvent gameEvent, BlueMarble blueMarble, out bool refused) {
        refused = false;
        (int totalSlotValue, _) = Position(session, gameEvent);
        // One result per roll: without this a repeated result request pays the tile again.
        if (!session.GameEvent.Mapleopoly.ResultPending) {
            return null;
        }

        int currentSlotPosition = totalSlotValue % blueMarble.Slots.Length;
        BlueMarble.Slot slot = blueMarble.Slots[currentSlotPosition];
        List<Item> items = [];
        switch (slot.Type) {
            case BlueMarbleSlotType.Item:
            case BlueMarbleSlotType.Paradise:
                Item? tileItem = session.Field?.ItemDrop.CreateItem(slot.Item.ItemId, slot.Item.Rarity, slot.Item.Amount);
                if (tileItem == null) {
                    Logger.Error("Mapleopoly tile item {ItemId} could not be created", slot.Item.ItemId);
                    return null;
                }
                items.Add(tileItem);
                break;
            case BlueMarbleSlotType.Backward:
                totalSlotValue = MapleopolyTurn.MoveBackward(totalSlotValue, slot.MoveAmount);
                break;
            case BlueMarbleSlotType.Forward:
                totalSlotValue += slot.MoveAmount;
                break;
            case BlueMarbleSlotType.WorldTour:
                totalSlotValue += blueMarble.Slots.Length;
                break;
            case BlueMarbleSlotType.GoToStarting:
                totalSlotValue += blueMarble.Slots.Length - currentSlotPosition;
                break;
            case BlueMarbleSlotType.Start:
                // Do nothing
                break;
            case BlueMarbleSlotType.Lose:
            case BlueMarbleSlotType.Roll:
            case BlueMarbleSlotType.Trap:
            default:
                Logger.Warning("Unhandled Mapleopoly slot type: {SlotType}", slot.Type);
                break;
        }

        // The position a move tile leads to is kept: after a backward or forward result the client asks for the
        // result of the tile it walked to. Before, the result was closed first and its item written after it, so a
        // failed write lost the item.
        StoredGift? gift = null;
        if (EventClaim.Marks(session, [
                EventClaim.Of(gameEvent.Id, GameEventUserValueType.MapleopolyTotalSlotCount, totalSlotValue),
                EventClaim.Of(gameEvent.Id, GameEventUserValueType.MapleopolyResultPending, MapleopolyTurn.KeepsOpen(slot.Type) ? 1 : 0),
            ]) is var (save, set)) {
            gift = StoredGift.Store(session, items, alsoSave: save, afterCommit: set);
        }
        if (gift == null) {
            refused = true;
            return null;
        }
        session.GameEvent.Mapleopoly.TakeResult(slot.Type);
        gift.Hand();
        // Stores the trip count itself.
        RewardNewTrips(session, gameEvent, totalSlotValue / blueMarble.Slots.Length);
        return slot;
    }

    private void RewardNewTrips(GameSession session, GameEvent gameEvent, int totalNewTrips) {
        int trips = session.GameEvent.Get(GameEventUserValueType.MapleopolyTotalTrips, gameEvent.Id, gameEvent.EndTime).Int();
        var blueMarble = (gameEvent.Metadata.Data as BlueMarble)!;
        if (trips >= totalNewTrips) {
            return;
        }
        var items = new List<Item>();
        while (trips < totalNewTrips) {
            trips++;

            // The reward of every lap (round 0), then the reward of this lap count, each at its amount.
            BlueMarble.Round? entry1 = blueMarble.Rounds.FirstOrDefault(entry => entry.RoundCount == 0);
            if (entry1 != default) {
                AddTripReward(session, items, entry1.Item);
            }

            BlueMarble.Round? entry2 = blueMarble.Rounds.FirstOrDefault(entry => entry.RoundCount == trips);
            if (entry2 != default) {
                AddTripReward(session, items, entry2.Item);
            }
        }

        // The lap rewards and the lap count are stored together (EventClaim): a lap count lost with the session would
        // pay the lap again after a restart. When the store fails nothing is given and the count stays, so the next
        // roll pays these laps.
        EventClaim.Give(session, items, [EventClaim.Of(gameEvent.Id, GameEventUserValueType.MapleopolyTotalTrips, trips)]);
    }

    private void AddTripReward(GameSession session, List<Item> items, ItemComponent reward) {
        Item? item = session.Field?.ItemDrop.CreateItem(reward.ItemId, reward.Rarity, reward.Amount);
        if (item == null) {
            Logger.Error("Mapleopoly lap reward {ItemId} could not be created", reward.ItemId);
            return;
        }
        items.Add(item);
    }
}
