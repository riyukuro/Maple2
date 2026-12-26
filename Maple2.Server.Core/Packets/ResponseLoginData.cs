using System.Text;
using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Server.Core.Packets;

/// <summary>
/// The body of c2s ResponseLogin. The client's login dialog writes form A (WriteLoginA, commonfiles/classobject.cpp:112):
/// byte type, string id, string password, short login type (0 from the login dialog, the channel from the server
/// list), 16 bytes machine id, int machine value, int client value, narrow string language.
/// A ticket login writes form B (WriteLoginB, classobject.cpp:147, the passport login of the Korean platform): byte
/// type, string passport in the id's place, string hardware id in the password's place, short login type, int value,
/// 16 bytes machine id, int machine value, int client value, and no language. Both forms can have the same length, so
/// a ticket is told by its prefix (TicketPrefix): Ticket is then set, User and Password are empty.
/// The global client has a third form, from its launcher platform (its 0x140dae5d0): byte type, long bypass key, narrow
/// string ticket, short channel, int own address, 16 bytes machine id, int machine value, int client value, narrow string
/// language, byte platform. No password is typed there. A login ticket (TicketPrefix) in it is one here too; any other
/// text is the account's name, with an empty password.
/// </summary>
public readonly record struct ResponseLoginData(byte Type, string User, string Password, short LoginType, Guid MachineId,
    int MachineValue, int ClientValue, string Language, string? Ticket = null) {
    // Every login ticket starts with this (LoginTickets): a typed id cannot be a ticket, as an id with it is refused.
    public const string TicketPrefix = "m2t.";

    public static bool IsTicket(string user) => user.StartsWith(TicketPrefix, StringComparison.OrdinalIgnoreCase);

    // No name is longer. What the publisher's launcher hands over is, and it says nothing to this server.
    public const int MaxLauncherName = 64;

    public static ResponseLoginData Read(IByteReader packet) {
        if (ClientVersion.IsGms2) {
            byte[] body = packet.ReadBytes(packet.Available);
            if (ReadLauncher(body) is { } launcher) {
                return launcher;
            }
            packet = new ByteReader(body, 0);
        }
        byte type = packet.ReadByte();
        string user = packet.ReadUnicodeString();
        string password = packet.ReadUnicodeString();
        short loginType = packet.ReadShort();
        if (IsTicket(user)) {
            packet.ReadInt();
            var ticketMachineId = new Guid(packet.ReadBytes(16));
            int ticketMachineValue = packet.ReadInt();
            int ticketClientValue = packet.ReadInt();
            return new ResponseLoginData(type, "", "", loginType, ticketMachineId, ticketMachineValue, ticketClientValue, "", user);
        }
        var machineId = new Guid(packet.ReadBytes(16));
        if (ClientVersion.IsGms2 && packet.Available == 0) {
            return new ResponseLoginData(type, user, password, loginType, machineId, 0, 0, "");
        }
        int machineValue = packet.ReadInt();
        int clientValue = packet.ReadInt();
        string language = packet.ReadString();

        return new ResponseLoginData(type, user, password, loginType, machineId, machineValue, clientValue, language);
    }

    // The launcher form is told by its length: its two strings have to end where they say, and the packet with them. Null
    // for any other packet.
    private static ResponseLoginData? ReadLauncher(byte[] body) {
        const int beforeText = 1 + 8;
        const int beforeLanguage = 2 + 4 + 16 + 4 + 4;
        if (Text(body, beforeText) is not { } text) return null;
        int languageAt = beforeText + 2 + text.Length + beforeLanguage;
        if (Text(body, languageAt) is not { } code || languageAt + 2 + code.Length + 1 != body.Length) return null;
        if (code.Length > 8 || !code.All(char.IsAsciiLetterOrDigit)) return null;

        var packet = new ByteReader(body, 0);
        byte type = packet.ReadByte();
        packet.ReadLong(); // bypass key
        string name = Encoding.UTF8.GetString(packet.ReadBytes(packet.ReadShort()));
        short channel = packet.ReadShort();
        packet.ReadInt(); // the address the client has on its own network
        var machineId = new Guid(packet.ReadBytes(16));
        int machineValue = packet.ReadInt();
        int clientValue = packet.ReadInt();
        string language = packet.ReadString();
        packet.ReadByte(); // platform: 1 the launcher, 2 Steam
        return IsTicket(name)
            ? new ResponseLoginData(type, "", "", channel, machineId, machineValue, clientValue, language, name)
            : new ResponseLoginData(type, name, "", channel, machineId, machineValue, clientValue, language);
    }

    // The bytes of a narrow string at a place, one char each; null when the packet ends before it does.
    private static string? Text(ReadOnlySpan<byte> body, int at) {
        if (at + 2 > body.Length) return null;
        int length = BitConverter.ToUInt16(body[at..]);
        return length <= short.MaxValue && at + 2 + length <= body.Length ? Encoding.Latin1.GetString(body.Slice(at + 2, length)) : null;
    }
}
