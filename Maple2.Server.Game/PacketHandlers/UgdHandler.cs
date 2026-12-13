using System.Text;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.PacketHandlers;

// The GameMaker dialog's script request (our design lab, not retail): Play sends the script file, the console's
// Execute one line, both as sub 0x1e + the text (u16 byte length + UTF-8). It runs in the owner's own design lab room
// only (DesignLabRoom.Run); anywhere else, or from anyone else, it is refused with a notice.
public class UgdHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Ugd;

    public const short ScriptCommand = 0x1e;
    public const string Refused = "[lab] scripts run only in your own design lab";

    public required BanWordStorage BanWordStorage { private get; init; }

    public override void Handle(GameSession session, IByteReader packet) {
        if (packet.Available < 2 || packet.ReadShort() != ScriptCommand) {
            return;
        }
        if (!TryReadText(packet, out string? text)) {
            return;
        }
        Run(session, text, BanWordStorage.ContainsBannedWord);
    }

    // The text after the sub: a u16 byte length and that many UTF-8 bytes. false: the packet is shorter.
    public static bool TryReadText(IByteReader packet, out string text) {
        text = string.Empty;
        if (packet.Available < 2) {
            return false;
        }
        int length = packet.Read<ushort>();
        if (packet.Available < length) {
            return false;
        }
        text = Encoding.UTF8.GetString(packet.ReadBytes(length));
        return true;
    }

    public static void Run(GameSession session, string text, Func<string, bool> banned) {
        FieldManager? field = session.Field;
        if (field == null || field.DesignLabOwner == 0 || field.DesignLabOwner != session.CharacterId
            || field.FieldInstance?.Type != InstanceType.GameMaker) {
            session.Send(NoticePacket.Message(Refused));
            return;
        }
        field.OpenDesignLab(banned).Run(text);
    }
}
