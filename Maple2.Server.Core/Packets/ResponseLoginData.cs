using Maple2.PacketLib.Tools;

namespace Maple2.Server.Core.Packets;

/// <summary>
/// The body of c2s ResponseLogin. The client's login dialog writes form A (WriteLoginA, commonfiles/classobject.cpp:112):
/// byte type, string id, string password, short login type (0 from the login dialog, the channel from the server
/// list), 16 bytes machine id, int machine value, int client value, narrow string language.
/// A ticket login writes form B (WriteLoginB, classobject.cpp:147, the passport login of the Korean platform): byte
/// type, string passport in the id's place, string hardware id in the password's place, short login type, int value,
/// 16 bytes machine id, int machine value, int client value, and no language. Both forms can have the same length, so
/// a ticket is told by its prefix (TicketPrefix): Ticket is then set, User and Password are empty.
/// </summary>
public readonly record struct ResponseLoginData(byte Type, string User, string Password, short LoginType, Guid MachineId,
    int MachineValue, int ClientValue, string Language, string? Ticket = null) {
    // Every login ticket starts with this (LoginTickets): a typed id cannot be a ticket, as an id with it is refused.
    public const string TicketPrefix = "m2t.";

    public static bool IsTicket(string user) => user.StartsWith(TicketPrefix, StringComparison.OrdinalIgnoreCase);

    public static ResponseLoginData Read(IByteReader packet) {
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
        int machineValue = packet.ReadInt();
        int clientValue = packet.ReadInt();
        string language = packet.ReadString();

        return new ResponseLoginData(type, user, password, loginType, machineId, machineValue, clientValue, language);
    }
}
