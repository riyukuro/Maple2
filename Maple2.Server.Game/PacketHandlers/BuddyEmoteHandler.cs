using System.Numerics;
using Maple2.Model.Error;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using static Maple2.Model.Error.BuddyEmoteError;

namespace Maple2.Server.Game.PacketHandlers;

public class BuddyEmoteHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.BuddyEmote;

    private enum Command : byte {
        Invite = 0,
        InviteConfirm = 1,
        Error = 2,
        Accept = 3,
        Decline = 4,
        Cancel = 6,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Invite:
                HandleInvite(session, packet);
                return;
            case Command.InviteConfirm:
                HandleInviteConfirm(session, packet);
                return;
            case Command.Error:
                HandleError(session, packet);
                return;
            case Command.Accept:
                HandleAccept(session, packet);
                return;
            case Command.Decline:
                HandleDecline(session, packet);
                return;
            case Command.Cancel:
                HandleCancel(session, packet);
                return;
        }
    }

    private void HandleInvite(GameSession session, IByteReader packet) {
        (int emoteId, long receiverId) = BuddyEmoteRules.ReadEmoteAndPlayer(packet);

        if (!session.Player.Value.Unlock.Emotes.Contains(emoteId)) {
            session.Send(BuddyEmotePacket.Error(s_couple_emotion_failed_request_not_exist_skill));
            return;
        }
        if (session.Field?.TryGetPlayerById(receiverId, out FieldPlayer? receiver) is null or false) {
            session.Send(BuddyEmotePacket.Error(s_couple_emotion_target_user_wrong_position));
            return;
        }

        if (receiver.Session == session) {
            return;
        }
        if (!BuddyEmoteRules.InReach(session.Player.Position, receiver.Position)) {
            session.Send(BuddyEmotePacket.Error(s_couple_emotion_failed_teleport_limit_distance));
            return;
        }

        if (CharacterLimits.RefuseInvite(session, Environment.TickCount64)) {
            session.Send(BuddyEmotePacket.Error(s_couple_emotion_target_user_wrong_position));
            return;
        }

        receiver.Session.BuddyEmoteInvites.Add(session.CharacterId, emoteId);
        receiver.Session.Send(BuddyEmotePacket.Invite(emoteId, session.Player));
    }

    private void HandleInviteConfirm(GameSession session, IByteReader packet) {
        long senderId = packet.ReadLong();

        if (!session.BuddyEmoteInvites.Has(senderId)) {
            return;
        }
        if (session.Field?.TryGetPlayerById(senderId, out FieldPlayer? sender) is null or false) {
            session.Send(BuddyEmotePacket.Error(s_couple_emotion_failed_accept_cannot_find_request_user));
            return;
        }

        sender.Session.Send(BuddyEmotePacket.InviteConfirm(session.CharacterId));
    }

    private void HandleError(GameSession session, IByteReader packet) {
        (long characterId, byte reason) = BuddyEmoteRules.ReadError(packet);
        if (!BuddyEmoteRules.ReasonAllowed(reason)) {
            return;
        }
        var error = (BuddyEmoteError) reason;
        // An error is the invited player's answer to an invite, and it ends that invite.
        if (!session.BuddyEmoteInvites.Take(characterId)) {
            return;
        }
        if (session.Field?.TryGetPlayerById(characterId, out FieldPlayer? player) is null or false) {
            return;
        }

        player.Session.Send(BuddyEmotePacket.Error(error));
    }

    private void HandleAccept(GameSession session, IByteReader packet) {
        int emoteId = packet.ReadInt();
        long senderId = packet.ReadLong();
        var senderPosition = packet.Read<Vector3>();
        var receiverPosition = packet.Read<Vector3>();
        float rotationZ = packet.ReadFloat();

        // Only an invite of that player for that emote can be accepted, and only once.
        if (!session.BuddyEmoteInvites.Take(senderId, emoteId)) {
            session.Send(BuddyEmotePacket.Error(s_couple_emotion_failed_accept_cannot_find_request_user));
            return;
        }
        if (session.Field?.TryGetPlayerById(senderId, out FieldPlayer? sender) is null or false) {
            session.Send(BuddyEmotePacket.Error(s_couple_emotion_failed_accept_cannot_find_request_user));
            return;
        }
        // The start point the accepting client chose has to lie near it, and the two players near each other; the
        // rotation both are turned to has to be a finite number.
        if (!float.IsFinite(rotationZ)
            || !BuddyEmoteRules.InReach(session.Player.Position, sender.Position)
            || !BuddyEmoteRules.StartInReach(session.Player.Position, senderPosition)) {
            session.Send(BuddyEmotePacket.Error(s_couple_emotion_failed_teleport_limit_distance));
            sender.Session.Send(BuddyEmotePacket.Error(s_couple_emotion_failed_teleport_limit_distance));
            return;
        }

        sender.Session.Send(BuddyEmotePacket.Accept(emoteId, session.CharacterId));
        ByteWriter start = BuddyEmotePacket.Start(emoteId, senderId, session.CharacterId, senderPosition, new Vector3(0, 0, rotationZ), Environment.TickCount);
        session.Send(start);
        sender.Session.Send(start);
    }

    private void HandleDecline(GameSession session, IByteReader packet) {
        (int emoteId, long senderId) = BuddyEmoteRules.ReadEmoteAndPlayer(packet);

        if (!session.BuddyEmoteInvites.Take(senderId)) {
            return;
        }
        if (session.Field?.TryGetPlayerById(senderId, out FieldPlayer? sender) is null or false) {
            return;
        }

        sender.Session.Send(BuddyEmotePacket.Decline(emoteId, session.CharacterId));
    }

    private void HandleCancel(GameSession session, IByteReader packet) {
        (int emoteId, long characterId) = BuddyEmoteRules.ReadCancel(packet);

        if (session.Field?.TryGetPlayerById(characterId, out FieldPlayer? player) is null or false) {
            return;
        }

        // The inviter gave up: its invite on the partner ends here, so the partner's later accept or
        // decline finds nothing and is not passed back.
        player.Session.BuddyEmoteInvites.Cancel(session.CharacterId);

        player.Session.Send(BuddyEmotePacket.Cancel(emoteId, BuddyEmoteRules.CancelSubject(session.CharacterId, characterId)));
    }
}
