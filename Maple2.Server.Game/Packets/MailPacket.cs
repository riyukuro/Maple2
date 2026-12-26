using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.Packets;

public static class MailPacket {
    private enum Command : byte {
        Load = 0,
        Send = 1,
        Read = 2,
        Returned = 3,
        Collect = 10,
        CollectRead = 11,
        AdBill = 12,
        Deleted = 13,
        Notify = 14,
        NotifyTemporary = 15,
        StartList = 16,
        EndList = 17,
        Error = 20,
        Gift = 22,
    }

    public static ByteWriter Load(ICollection<Mail> mails) {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.Load);

        pWriter.WriteInt(mails.Count);
        foreach (Mail mail in mails) {
            pWriter.WriteClass<Mail>(mail);
        }

        return pWriter;
    }

    // OnMail mode 1 (scenestategame.cpp:11521) reads nothing more: it shows the sent message and closes the send dialog.
    // The global server sent the new mail's id behind it, which that client leaves unread.
    public static ByteWriter Send(long mailId) {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.Send);
        if (ClientVersion.IsGms2) {
            pWriter.WriteLong(mailId);
        }

        return pWriter;
    }

    public static ByteWriter Read(Mail mail) {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.Read);
        pWriter.WriteLong(mail.Id);
        pWriter.WriteLong(mail.ReadTime);

        return pWriter;
    }

    // s_mail_return
    // - Mail has been returned.
    public static ByteWriter Returned() {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.Returned);
        pWriter.WriteLong();

        return pWriter;
    }

    // OnMail mode 10 reads the id, a byte, a slot byte and a time. Byte 1: the attachment in that slot (0-4) gets the
    // time as its receive time. Byte 0: the meso gets it as its collect time and the slot byte is not used.
    public static ByteWriter CollectItem(long mailId, byte slot, long time) {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.Collect);
        pWriter.WriteLong(mailId);
        pWriter.WriteByte(1);
        pWriter.WriteByte(slot);
        pWriter.WriteLong(time);

        return pWriter;
    }

    public static ByteWriter CollectMeso(long mailId, long time) {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.Collect);
        pWriter.WriteLong(mailId);
        pWriter.WriteByte(0);
        pWriter.WriteByte(0);
        pWriter.WriteLong(time);

        return pWriter;
    }

    // OnMail mode 11 gives the time to the three currencies and to every attachment slot that has none yet. A time
    // of 0 claims nothing (the client reads 0 as not collected), so the mail must have a read time by now.
    public static ByteWriter CollectRead(Mail mail) {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.CollectRead);
        pWriter.WriteLong(mail.Id);
        pWriter.WriteLong(mail.ReadTime);

        return pWriter;
    }

    public static ByteWriter AdBill(Mail mail) {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.AdBill);
        pWriter.WriteLong(mail.Id);
        pWriter.WriteLong(); // timestamp

        return pWriter;
    }

    public static ByteWriter Deleted(long mailId) {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.Deleted);
        pWriter.WriteLong(mailId);

        return pWriter;
    }

    // The last int is the client's unread alarm (CUserMail::SetUnreadAlarm): above 0 it highlights the mail menu.
    public static ByteWriter Notify(int unreadCount, bool alert, int alarmCount) {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.Notify);
        pWriter.WriteInt(unreadCount);
        pWriter.WriteBool(alert);
        pWriter.WriteInt(alarmCount);

        return pWriter;
    }

    // s_mail_period_item_include
    // - Mail has arrived with a temporary item attached
    // s_mail_period_item_include_chat
    // - Mail has arrived with a temporary item attached.\nBe sure to claim it before it expires!
    public static ByteWriter NotifyTemporary() {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.NotifyTemporary);

        return pWriter;
    }

    public static ByteWriter StartList() {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.StartList);

        return pWriter;
    }

    public static ByteWriter EndList() {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.EndList);

        return pWriter;
    }

    public static ByteWriter Error(MailError error, byte code = 0) {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.Write<Command>(Command.Error);
        pWriter.WriteByte(code); // used in default case
        pWriter.Write<MailError>(error);

        return pWriter;
    }

    // 0x16, read by the game scene's ReadGiftNew: the sender's name, a type byte the client does not use, the item
    // (id, rarity, amount) and, for a design, its url and title. The client shows s_mail_notify_recieve_gift with the
    // sender's name and adds the item to the notice dialog with s_mail_get_gift_item.
    public static ByteWriter Gift(string sender, int itemId, int rarity, int amount, string ugcUrl, string ugcTitle) {
        var pWriter = Packet.Of(SendOp.Mail);
        pWriter.WriteByte((byte) Command.Gift);
        pWriter.WriteUnicodeString(sender);
        pWriter.WriteByte();
        pWriter.WriteInt(itemId);
        pWriter.WriteByte((byte) rarity);
        pWriter.WriteInt(amount);
        pWriter.WriteString(ugcUrl);
        pWriter.WriteUnicodeString(ugcTitle);

        return pWriter;
    }
}
