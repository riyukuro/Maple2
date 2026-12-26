using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

public class MailHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Mail;

    public required BanWordStorage BanWordStorage { private get; init; }

    private enum Command : byte {
        Load = 0,
        Send = 1,
        Read = 2,
        Collect = 11,
        AdBill = 12, // ASMailAdBillData
        Delete = 13,
        BulkRead = 18,
        BulkCollect = 19,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Load:
                HandleLoad(session);
                return;
            case Command.Send:
                if (DesignLabRules.RefusesTransfer(session)) {
                    // The mail window waits for the send's answer.
                    session.Send(MailPacket.Error(MailError.s_mail_error_sendmail, (byte) Command.Send));
                    return;
                }
                HandleSend(session, packet);
                return;
            case Command.Read:
                Counted(session, () => HandleRead(session, packet));
                return;
            case Command.Collect:
                if (DesignLabRules.RefusesTransfer(session)) {
                    return;
                }
                Counted(session, () => HandleCollect(session, packet));
                return;
            case Command.AdBill:
                HandleAdBill(session, packet);
                return;
            case Command.Delete:
                Counted(session, () => HandleDelete(session, packet));
                return;
            case Command.BulkRead:
                Counted(session, () => HandleBulkRead(session, packet));
                return;
            case Command.BulkCollect:
                if (DesignLabRules.RefusesTransfer(session)) {
                    return;
                }
                Counted(session, () => HandleBulkCollect(session, packet));
                return;
        }
    }

    // A read, collect or delete that changed the unread count sends it (MailManager.SendCounts): the client's badge
    // has no other source. With the mail list open the client answers any count notice by asking for the list again
    // a second later (UIMailListDialog::RequestRefresh, uimaillistdialog.cpp:414,462); Load sends no count, so it stops.
    private static void Counted(GameSession session, Action handle) {
        int unread = session.Mail.UnreadCount;
        handle();
        if (session.Mail.UnreadCount != unread) {
            session.Mail.SendCounts();
        }
    }

    private static void HandleLoad(GameSession session) {
        session.Mail.Load();
    }

    private void HandleSend(GameSession session, IByteReader packet) {
        string receiverName = packet.ReadUnicodeString();
        string title = packet.ReadUnicodeString();
        string content = packet.ReadUnicodeString();

        if (!MailRules.CanSend(title, content)) {
            session.Send(MailPacket.Error(MailError.s_mail_error_sendmail, (byte) Command.Send));
            return;
        }
        // UIMailSendDialog::OnSend runs the title and the text through its ban-text check before it sends, so a
        // banned word on the wire did not come from the client's box: the mail error for it (31), nothing written.
        if (MailRules.TextBanned(title, content, BanWordStorage.Checker(BanTextChecks.Text))) {
            session.Send(MailPacket.Error(MailError.s_mail_error_bancheck, (byte) Command.Send));
            return;
        }

        // No character has a longer name: refused without a lookup.
        if (receiverName.Length > Maple2.Model.Metadata.Constant.CharacterNameLengthMax) {
            session.Send(MailPacket.Error(MailError.s_mail_error_username, (byte) Command.Send));
            return;
        }
        // Names are looked up without case (GetCharacterId), so the own name in another case is the sender too.
        if (string.Equals(receiverName, session.PlayerName, StringComparison.OrdinalIgnoreCase)) {
            session.Send(MailPacket.Error(MailError.s_mail_error_recipient_equal_sender, (byte) Command.Send));
            return;
        }
        if (CharacterLimits.RefuseInvite(session, Environment.TickCount64)) {
            session.Send(MailPacket.Error(MailError.s_mail_error_sendmail, (byte) Command.Send));
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        long receiverId = db.GetCharacterId(receiverName);
        if (receiverId == default) {
            session.Send(MailPacket.Error(MailError.s_mail_error_username, (byte) Command.Send));
            return;
        }
        if (receiverId == session.CharacterId) {
            session.Send(MailPacket.Error(MailError.s_mail_error_recipient_equal_sender, (byte) Command.Send));
            return;
        }
        // The client has a text for both directions of a block (OnMail error 27 and 28).
        if (session.Buddy.IsBlocked(receiverId)) {
            session.Send(MailPacket.Error(MailError.s_mail_error_block_from_me, (byte) Command.Send));
            return;
        }
        if (db.GetBuddyType(receiverId, session.CharacterId) == BuddyType.Blocked) {
            session.Send(MailPacket.Error(MailError.s_mail_error_block_from_other, (byte) Command.Send));
            return;
        }

        var mail = new Mail {
            SenderId = session.CharacterId,
            ReceiverId = receiverId,
            Type = MailType.Player,
            SenderName = session.PlayerName,
            Title = title,     // TODO: xml escaping?
            Content = content, // TODO: xml escaping?
        };

        mail = db.CreateMail(mail);
        if (mail == null) {
            session.Send(MailPacket.Error(MailError.s_mail_error_createmail, (byte) Command.Send));
            return;
        }

        session.ConditionUpdate(ConditionType.send_mail);
        session.Send(MailPacket.Send(mail.Id));
        try {
            session.World.NotifyMail(receiverId, mail.Id);
        } catch { /* ignored */ }
    }

    private static void HandleRead(GameSession session, IByteReader packet) {
        long mailId = packet.ReadLong();

        MailError error = session.Mail.Read(mailId);
        if (error != MailError.none && !Gone(session, mailId, error)) {
            session.Send(MailPacket.Error(error, (byte) Command.Read));
        }
    }

    private static void HandleCollect(GameSession session, IByteReader packet) {
        long mailId = packet.ReadLong();

        MailError error = session.Mail.Collect(mailId);
        if (error != MailError.none && !Gone(session, mailId, error)) {
            session.Send(MailPacket.Error(error, (byte) Command.Collect));
        }
    }

    // A mail the player no longer has (expired and deleted, or not theirs): the client has no error text for it (OnMail
    // mode 0x14 shows "System Error: Mail" for any code it does not know, scenestategame.cpp:11733), so the mail is
    // taken off the client's list instead (mode 0xd, CUserMail::RemoveMail, scenestategame.cpp:11596).
    private static bool Gone(GameSession session, long mailId, MailError error) {
        if (error != MailError.mail_not_found) {
            return false;
        }
        session.Send(MailPacket.Deleted(mailId));
        return true;
    }

    private static void HandleAdBill(GameSession session, IByteReader packet) {
        long mailId = packet.ReadLong();
    }

    private static void HandleDelete(GameSession session, IByteReader packet) {
        int count = packet.ReadInt();
        if (!MailRules.BulkCountFits(count, session.Mail.ListCount)) {
            return;
        }

        for (int i = 0; i < count; i++) {
            long mailId = packet.ReadLong();

            session.Mail.Delete(mailId);
        }
    }

    private static void HandleBulkRead(GameSession session, IByteReader packet) {
        int count = packet.ReadInt();
        if (!MailRules.BulkCountFits(count, session.Mail.ListCount)) {
            return;
        }

        for (int i = 0; i < count; i++) {
            long mailId = packet.ReadLong();

            MailError error = session.Mail.Read(mailId);
            if (error != MailError.none && !Gone(session, mailId, error) && !MailRules.BulkSkips(error)) {
                session.Send(MailPacket.Error(error, (byte) Command.BulkRead));
                return;
            }
        }
    }

    private static void HandleBulkCollect(GameSession session, IByteReader packet) {
        int count = packet.ReadInt();
        if (!MailRules.BulkCountFits(count, session.Mail.ListCount)) {
            return;
        }

        for (int i = 0; i < count; i++) {
            long mailId = packet.ReadLong();

            MailError error = session.Mail.Collect(mailId);
            if (error != MailError.none && !Gone(session, mailId, error) && !MailRules.BulkSkips(error)) {
                session.Send(MailPacket.Error(error, (byte) Command.BulkCollect));
                return;
            }
        }
    }
}
