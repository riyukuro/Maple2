using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

public class ItemPickupHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.RequestItemPickup;

    public override void Handle(GameSession session, IByteReader packet) {
        int objectId = packet.ReadInt();
        // CDropItem::SendRequestItemPickup (dropitem.cpp:936): a bool, then the picker's object id when a pet picks.
        int pickerId = packet.ReadBool() ? packet.ReadInt() : 0;

        if (session.Field == null) {
            return;
        }

        // Ensure item exists.
        if (!session.Field.TryGetItem(objectId, out FieldItem? fieldItem)) {
            return;
        }

        // A refused pickup of a drop that stays is answered, so the client asks again later. The player's own pickup is
        // not the client's while it is dead or on a disablePickUp ride (PickupRules.OwnPickupRefuses); its answer lets it ask
        // again after the revival or the ride.
        // A picker id comes only from the summoned pet (StateSummonItemPick, statesummon.cpp:908-909): any other id is
        // refused, so it cannot skip the own-pickup test above.
        if ((fieldItem.ReceiverId != 0 && fieldItem.ReceiverId != session.CharacterId)
            || (pickerId == 0 && PickupRules.OwnPickupRefuses(session, Environment.TickCount64))
            || (pickerId != 0 && pickerId != session.Pet?.ObjectId)) {
            session.Send(ItemPickupPacket.Refuse(objectId));
            return;
        }

        // The client asks only for a drop in its picker's range: the player, or the summoned pet it names.
        if (!InReach(session, fieldItem, pickerId)) {
            Logger.Debug("Pickup of drop {ObjectId} out of reach", objectId);
            session.Send(ItemPickupPacket.Refuse(objectId));
            return;
        }

        // Currency items are handled differently
        if (fieldItem.Value.IsCurrency()) {
            // Remove objectId from Field, make sure item still exists (multiple looters). A score orb is no item: its
            // amount goes to the open score board.
            session.Field.PickupItem(session.Player, objectId, out _, deliver: picked => {
                if (session.Field.TakeScoreOrb(picked)) {
                    return;
                }
                if (picked.IsMeso()) {
                    session.Item.Inventory.AddPickedMeso(picked);
                } else {
                    session.Item.Inventory.Add(picked);
                }
            });
            return;
        }

        lock (session.Item) {
            // Room for the whole amount (Add takes all of it or none): a free slot alone does not hold a drop of
            // more than SlotMax next to stacks that do not take it.
            if (!session.Item.Inventory.HasRoomFor(fieldItem.Value)) {
                session.Send(ItemPickupPacket.Refuse(objectId));
                return;
            }

            // Remove objectId from Field, make sure item still exists (multiple looters). Items with pick up effects
            // are not added to player inventory; the rest is added before the field hears of the pickup.
            bool pickUpEffect = fieldItem.Value.Metadata.AdditionalEffects.Any(buff => buff.PickUpEffect);
            bool added = false;
            int amount = fieldItem.Value.Amount;
            if (!session.Field.PickupItem(session.Player, objectId, out Item? item, deliver: picked => {
                    if (!pickUpEffect) {
                        picked.Slot = -1;
                        added = session.Item.Inventory.Add(picked, true);
                    }
                })) {
                return;
            }

            session.ConditionUpdate(ConditionType.item_pickup, counter: amount, codeLong: item.Id);

            if (pickUpEffect) {
                foreach (ItemMetadataAdditionalEffect additionalEffect in item.Metadata.AdditionalEffects.Where(buff => buff.PickUpEffect)) {
                    session.Player.Buffs.AddBuff(session.Player, session.Player, additionalEffect.Id, additionalEffect.Level, session.Field.FieldTick);
                }
                return;
            }

            if (!added) {
                // Only a failed item write gets here (HasRoomFor checked the bag or furnishing storage): what Add did
                // not deliver (the item keeps that amount) is put back on the ground at the player, for them.
                session.Field.DropItem(session.Player.Position, session.Player.Rotation, item, owner: session.Player, characterId: session.CharacterId);
                return;
            }
            if (item.Metadata.Limit.TransferType == TransferType.BindOnLoot) {
                session.Item.Bind(item);
            }
        }
    }

    private static bool InReach(GameSession session, FieldItem fieldItem, int pickerId) {
        float reach = PickupRules.Reach(session.ServerTableMetadata.ConstantsTable.DropItemMaxLength);
        if (pickerId == 0) {
            return PickupRules.Reaches(session, session.Player.Position, fieldItem.Position, reach);
        }
        // The pet's pickup is in the pet's range, not the player's.
        PetManager? pet = session.Pet;
        return pet != null && pickerId == pet.ObjectId
               && PickupRules.Reaches(session, pet.Position, fieldItem.Position, reach + pet.FollowDistance);
    }
}
