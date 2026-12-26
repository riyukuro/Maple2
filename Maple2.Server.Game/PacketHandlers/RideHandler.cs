using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;

namespace Maple2.Server.Game.PacketHandlers;

public class RideHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.RequestRide;

    private enum Command : byte {
        Start = 0,
        Stop = 1,
        Change = 2,
        Join = 3,
        Leave = 4,
        RideAlone = 6,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required RideMetadataStorage RideMetadata { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Start:
                HandleStart(session, packet);
                return;
            case Command.Stop:
                HandleStop(session, packet);
                return;
            case Command.Change:
                HandleChange(session, packet);
                return;
            case Command.Join:
                HandleJoin(session, packet);
                return;
            case Command.Leave:
                HandleLeave(session);
                return;
            case Command.RideAlone:
                HandleRideAlone(session, packet);
                return;
        }
    }

    private void HandleStart(GameSession session, IByteReader packet) {
        Logger.Debug("RequestRide Start: map={Map} limitRide={Limit} alreadyRiding={Riding}", session.Field?.MapId, session.Field?.Metadata.Limit.Ride, session.Ride.Ride != null);
        // The client asks the home's ground mount row before any ride item (WorldService::FUN_141bcb210).
        // A ride while stunned is logged, and refused only with the switch on (PlayerControlRules).
        if (session.Field == null || !RideShare.CanStart(session.Player.IsDead, session.Field.Metadata.Limit.Ride, session.Ride.Ride != null)
            || HomeRowCheck.Blocks(session, HomePermission.GroundMount) || PlayerControlRules.Stunned(session.Player, "RequestRide Start")) {
            session.Send(NoticePacket.MessageBox(StringCode.s_action_cant_ride));
            return;
        }

        var type = packet.Read<RideOnType>();
        int rideId = packet.ReadInt();
        packet.ReadInt(); // ObjectId, Unset
        bool flag = !ClientVersion.IsGms2 && packet.ReadBool(); // KMS2: RideOnAction byte +0x28 (ride option flag), not in the global client
        packet.ReadInt(); // ItemId, Unset
        long itemUid = packet.ReadLong();
        // client doesn't set this data?
        //var ugc = packet.ReadClass<UgcItemLook>();

        Logger.Debug("RequestRide Start: type={Type} rideId={Ride} itemUid={Uid}", type, rideId, itemUid);
        if (type != RideOnType.Default) {
            return;
        }

        Item? item = session.Item.Inventory.Get(itemUid, InventoryType.Mount);
        Logger.Debug("RequestRide Start: item={Item} itemRide={ItemRide} expired={Expired}", item?.Id, item?.Metadata.Property.Ride, item?.IsExpired());
        if (item == null) {
            session.Send(NoticePacket.MessageBox(StringCode.s_item_invalid_do_not_have));
            return;
        }
        if (item.IsExpired() || item.Metadata.Property.Ride != rideId) {
            session.Send(NoticePacket.MessageBox(StringCode.s_item_invalid_function_item));
            return;
        }
        if (session.PcBang.Refuses(item)) {
            session.Send(NoticePacket.MessageBox(StringCode.s_item_err_puton_pcbang));
            return;
        }
        if (!RideItemUsable(session, item)) {
            session.Send(NoticePacket.MessageBox(StringCode.s_item_invalid_function_item));
            return;
        }

        session.Ride.Mount(item, flag);
    }

    // The community game option "ride alone" changed. The same byte ends the ride-on action of a mount.
    private void HandleRideAlone(GameSession session, IByteReader packet) {
        bool alone = packet.ReadBool();
        if (session.Field == null) {
            return;
        }

        Ride? ride = session.Ride.Ride;
        if (ride != null && ride.OwnerId == session.Player.ObjectId) {
            ride.Action.Flag = alone;
        }
        session.Field.Broadcast(RidePacket.RideAlone(session.Player.ObjectId, alone));
    }

    private void HandleStop(GameSession session, IByteReader packet) {
        if (session.Field == null) {
            return;
        }

        // The client sends a typed ride-off action and continues it after the dismount.
        RideOffAction action = RideOffAction.Read(packet);
        Logger.Debug("RequestRide Stop: type={Type} forced={Forced} riding={Riding}", action.Type, action.Forced, session.Ride.Ride != null);
        if (session.Ride.Ride == null) {
            // The client still rides while the server has no ride for it, and it sends no new Start while it rides,
            // so dropping the request would leave it on the mount for good. It gets off only on a Stop for its own
            // object id (OnResponseRide mode 1), so the requester gets one back (chosen here).
            session.Send(RidePacket.Stop(session.Player.ObjectId, action));
            return;
        }
        Maple2.Model.Metadata.RideMetadataBasic basic = session.Ride.Ride.Metadata.Basic;
        if (!RideShare.MayRideOff(basic.Type, action.Type, basic.EnableRideOffUi)) {
            Logger.Debug("Ride-off {Type} of a {RideType} mount refused: the client sends none", action.Type, basic.Type);
            return;
        }
        session.Ride.Dismount(action);
    }

    // ResponseRide has no refusal mode, so a refused swap is answered like a refused ride start, with the
    // s_action_cant_ride box (chosen here).
    private void HandleChange(GameSession session, IByteReader packet) {
        if (session.Field == null || session.Ride.Ride == null || HomeRowCheck.Blocks(session, HomePermission.GroundMount)) {
            session.Send(NoticePacket.MessageBox(StringCode.s_action_cant_ride));
            return;
        }

        int rideId = packet.ReadInt();
        long itemUid = packet.ReadLong();

        Item? item = session.Item.Inventory.Get(itemUid, InventoryType.Mount);
        if (item == null) {
            session.Send(NoticePacket.MessageBox(StringCode.s_item_invalid_do_not_have));
            return;
        }
        if (item.IsExpired() || item.Metadata.Property.Ride != rideId) {
            session.Send(NoticePacket.MessageBox(StringCode.s_item_invalid_function_item));
            return;
        }
        if (session.PcBang.Refuses(item)) {
            session.Send(NoticePacket.MessageBox(StringCode.s_item_err_puton_pcbang));
            return;
        }
        if (!RideItemUsable(session, item)) {
            session.Send(NoticePacket.MessageBox(StringCode.s_item_invalid_function_item));
            return;
        }

        if (!session.Ride.Change(rideId, itemUid)) {
            session.Send(NoticePacket.MessageBox(StringCode.s_action_cant_ride));
        }
    }

    // The rest of MyPC's mount item checks (mypc.cpp:4643, 4657-4667): PC::CanUseItem (premium club, the owner bind)
    // and a wedding item only while married. The client sends no request for such an item.
    private static bool RideItemUsable(GameSession session, Item item) =>
        PcItemUse.CanUseItem(session, item)
        && (!item.Metadata.Limit.RequireWedding || MarriageManager.InProgress(session.Marriage.Marriage.Status));

    private void HandleJoin(GameSession session, IByteReader packet) {
        if (session.Field == null || session.Ride.Ride != null) {
            return;
        }

        int otherId = packet.ReadInt();
        if (!session.Field.TryGetPlayer(otherId, out FieldPlayer? other)) {
            return;
        }
        if (PlayerControlRules.Stunned(session.Player, "RequestRide Join")) {
            return;
        }
        if (other.Session.Ride.Ride == null) {
            return;
        }
        if (!RideShare.InJoinReach(session.Player.Position, other.Position,
                session.ServerTableMetadata.ConstantsTable.FindHoldTargetRange)) {
            Logger.Debug("Ride join of {OwnerId} out of reach", otherId);
            return;
        }
        if (session.ServerTableMetadata.FeatureTable.IsOn("RideShareAuthority")) {
            long ownerCharacterId = other.Session.CharacterId;
            if (!RideShare.MayBoard(session.Buddy.IsBuddy(ownerCharacterId),
                    session.Party.Party?.Members.ContainsKey(ownerCharacterId) == true,
                    session.Guild.Id, other.Session.Guild.Id)) {
                Logger.Debug("Ride join of {OwnerId} refused: not a buddy, party member or guildmate", otherId);
                return;
            }
        }

        // The owner riding alone (Action.Flag) gets no board prompt in the client; see RideShare for the rest.
        int seat = RideShare.Seat(session.Player.IsDead, other.IsDead, other.Session.Ride.Ride.Action.Flag,
            other.Session.Ride.Ride.Passengers);
        if (seat < 0) {
            return;
        }
        sbyte index = (sbyte) seat;

        other.Session.Ride.Ride.Passengers[index] = session.Player.ObjectId;
        session.Ride.Ride = other.Session.Ride.Ride;
        // Its fall after getting off is not tested (FallHeightWatch).
        session.Config.FallWatch.Passenger();

        session.Field.Broadcast(RidePacket.Join(session.Ride.Ride.OwnerId, session.Player.ObjectId, index));
    }

    private void HandleLeave(GameSession session) {
        if (session.Field == null || session.Ride.Ride == null) {
            return;
        }
        if (session.Ride.Ride.Passengers.Length == 0) {
            return;
        }

        sbyte index = (sbyte) Array.FindIndex(session.Ride.Ride.Passengers, objectId => objectId == session.Player.ObjectId);
        if (index < 0) {
            return;
        }

        int ownerId = session.Ride.Ride.OwnerId;
        if (session.Field.TryGetPlayer(ownerId, out FieldPlayer? owner) && owner.Session.Ride.Ride == session.Ride.Ride) {
            session.Player.MoveToPosition(session.Player.Position, session.Player.Rotation);
        }

        session.Ride.Ride.Passengers[index] = 0;
        session.Ride.Ride = null;

        session.Field.Broadcast(RidePacket.Leave(ownerId, session.Player.ObjectId));
        session.Ride.RefreshIfDeferred();
    }
}
