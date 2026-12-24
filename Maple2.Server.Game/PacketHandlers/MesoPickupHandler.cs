using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

public class MesoPickupHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.RequestMesoPickup;

    public override void Handle(GameSession session, IByteReader packet) {
        if (session.Field == null) {
            return;
        }

        // Mesos come only from the client's loot tick, which sends nothing while the player is dead or on a
        // disablePickUp ride (PickupRules.OwnPickupRefuses): each such drop is refused, so the client asks again later.
        bool ownRefuses = PickupRules.OwnPickupRefuses(session, Environment.TickCount64);
        byte count = packet.ReadByte();
        for (byte i = 0; i < count; i++) {
            int objectId = packet.ReadInt();
            // Check that the item being looted is mesos
            if (!session.Field.TryGetItem(objectId, out FieldItem? fieldItem)) {
                continue;
            }

            // A drop that stays (no meso, or another player's) is refused, so the client can ask for it again.
            if (ownRefuses || !fieldItem.Value.IsMeso() || (fieldItem.ReceiverId != 0 && fieldItem.ReceiverId != session.CharacterId)) {
                session.Send(ItemPickupPacket.Refuse(objectId));
                continue;
            }

            // The client lists only mesos within DropMoneyMaxLength of the player (WorldService::CollectDropItems,
            // worldservice_1.cpp:6386); a pet's meso pickup comes as RequestItemPickup.
            if (!PickupRules.Reaches(session, session.Player.Position, fieldItem.Position, PickupRules.Reach(session.ServerTableMetadata.ConstantsTable.DropMoneyMaxLength))) {
                Logger.Debug("Meso pickup of drop {ObjectId} out of reach", objectId);
                session.Send(ItemPickupPacket.Refuse(objectId));
                continue;
            }

            // If item is mesos, attempt to loot it
            if (session.Field.PickupItem(session.Player, objectId, out Item? item, deliver: session.Item.Inventory.AddPickedCurrency)) {
                session.ConditionUpdate(ConditionType.meso, item.Amount);
            }
        }
    }
}
