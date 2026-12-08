using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Game.Packets;

public static class PlayerHostPacket {
    private enum Command : byte {
        UseHongBao = 0,
        GiftHongBao = 2,
        StartMiniGame = 3,
        MiniGameRewardNotice = 4,
        MiniGameRewardReceive = 5,
        AdBalloonWindow = 6,
        BillboardInstallResult = 7,
    }

    public static ByteWriter UseHongBao(HongBao hongBao, int amount) {
        var pWriter = Packet.Of(SendOp.PlayerHost);
        pWriter.Write<Command>(Command.UseHongBao);
        pWriter.WriteInt(hongBao.SourceItemId);
        pWriter.WriteInt(hongBao.ObjectId);
        pWriter.WriteInt(hongBao.ItemId);
        pWriter.WriteInt(amount);
        pWriter.WriteInt(hongBao.MaxUserCount - 1);
        pWriter.WriteUnicodeString(hongBao.Owner.Value.Character.Name);

        return pWriter;
    }

    public static ByteWriter GiftHongBao(FieldPlayer player, HongBao hongBao, int amount) {
        return GiftHongBao(hongBao.SourceItemId, hongBao.ItemId, amount, hongBao.Owner.Value.Character.Name, player.Value.Character.Name);
    }

    // Mode 2, read at scenestategame.cpp:5106-5125: bool; if set i32 envelope item, i32 reward item,
    // i32 count, string opener of the envelope, string receiver.
    public static ByteWriter GiftHongBao(int sourceItemId, int itemId, int amount, string ownerName, string playerName) {
        var pWriter = Packet.Of(SendOp.PlayerHost);
        pWriter.WriteByte((byte) Command.GiftHongBao);
        pWriter.WriteBool(true);
        pWriter.WriteInt(sourceItemId);
        pWriter.WriteInt(itemId);
        pWriter.WriteInt(amount);
        pWriter.WriteUnicodeString(ownerName);
        pWriter.WriteUnicodeString(playerName);

        return pWriter;
    }

    public static ByteWriter InactiveHongBao() {
        var pWriter = Packet.Of(SendOp.PlayerHost);
        pWriter.WriteByte((byte) Command.GiftHongBao);
        pWriter.WriteBool(false);

        return pWriter;
    }

    public static ByteWriter StartMiniGame(string hostName, int mapId) {
        var pWriter = Packet.Of(SendOp.PlayerHost);
        pWriter.Write<Command>(Command.StartMiniGame);
        pWriter.WriteUnicodeString(hostName);
        pWriter.WriteInt(mapId);

        return pWriter;
    }

    // Modes 4 and 5, read at scenestategame.cpp:5135-5154: two uints, the notice's daily count and that count plus
    // the rewards left (MiniGameClearRules.NoticeArgs). Mode 4 says the clear pays an extra reward, mode 5 that it did.
    public static ByteWriter MiniGameRewardNotice(int maxPerDay, int maxPlusLeft) {
        var pWriter = Packet.Of(SendOp.PlayerHost);
        pWriter.WriteByte((byte) Command.MiniGameRewardNotice);
        pWriter.WriteInt(maxPerDay);
        pWriter.WriteInt(maxPlusLeft);

        return pWriter;
    }

    public static ByteWriter MiniGameRewardReceive(int maxPerDay, int maxPlusLeft) {
        var pWriter = Packet.Of(SendOp.PlayerHost);
        pWriter.WriteByte((byte) Command.MiniGameRewardReceive);
        pWriter.WriteInt(maxPerDay);
        pWriter.WriteInt(maxPlusLeft);

        return pWriter;
    }

    // Read by the billboard dialog: a banner for success, account limit, field limit or failure.
    public static ByteWriter BillboardInstallResult(BillboardInstallResult result) {
        var pWriter = Packet.Of(SendOp.PlayerHost);
        pWriter.WriteByte((byte) Command.BillboardInstallResult);
        pWriter.WriteInt((int) result);

        return pWriter;
    }

    // BillBoardInfo::Read (commonstruct.cpp:54-62): first i64 is character id (profile image at
    // uiitembillboarddialog.cpp:278), second i64 is account id (OpenHome at uiitembillboarddialog.cpp:564-567).
    public static ByteWriter AdBalloonWindow(InteractBillBoardObject billboard) {
        var pWriter = Packet.Of(SendOp.PlayerHost);
        pWriter.Write<Command>(Command.AdBalloonWindow);
        pWriter.WriteLong(billboard.OwnerCharacterId);
        pWriter.WriteLong(billboard.OwnerAccountId);
        pWriter.WriteUnicodeString(billboard.OwnerPicture);
        pWriter.WriteUnicodeString(billboard.OwnerName);
        pWriter.WriteShort(billboard.OwnerLevel);
        pWriter.Write<JobCode>(billboard.OwnerJobCode);
        pWriter.WriteShort();
        pWriter.WriteUnicodeString(billboard.Title);
        pWriter.WriteUnicodeString(billboard.Description);
        pWriter.WriteBool(billboard.PublicHouse);
        pWriter.WriteLong(billboard.CreationTime);
        pWriter.WriteLong(billboard.ExpirationTime);
        pWriter.WriteLong(billboard.BoardUid);

        return pWriter;
    }
}
