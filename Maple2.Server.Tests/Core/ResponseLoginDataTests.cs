using System;
using System.Text;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;

namespace Maple2.Server.Tests.Core;

// The bytes are the client's sender: WriteLoginA (commonfiles/classobject.cpp:112), called by the login dialog
// (type 1) and the server list (type 2).
public class ResponseLoginDataTests {
    private static readonly byte[] MachineId = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];

    private static byte[] ClientBytes(byte type, string user, string password, short loginType, int machineValue, int clientValue, string language) {
        var writer = new ByteWriter();
        writer.WriteByte(type);
        writer.WriteUnicodeString(user);
        writer.WriteUnicodeString(password);
        writer.WriteShort(loginType);
        writer.WriteBytes(MachineId);
        writer.WriteInt(machineValue);
        writer.WriteInt(clientValue);
        writer.WriteString(language);
        return writer.Buffer.AsSpan(0, writer.Length).ToArray();
    }

    [TestCase("a", "b", "K", 38)]
    [TestCase("a", "b", "KR", 39)]
    [TestCase("", "", "", 33)]
    public void Read_ConsumesEveryByteTheClientWrites(string user, string password, string language, int size) {
        byte[] bytes = ClientBytes(2, user, password, 7, 0x11223344, 0x55667788, language);
        Assert.That(bytes, Has.Length.EqualTo(size));

        var reader = new ByteReader(bytes, 0);
        ResponseLoginData data = ResponseLoginData.Read(reader);

        Assert.That(reader.Position, Is.EqualTo(bytes.Length));
        Assert.That(data.Type, Is.EqualTo(2));
        Assert.That(data.User, Is.EqualTo(user));
        Assert.That(data.Password, Is.EqualTo(password));
        Assert.That(data.LoginType, Is.EqualTo(7));
        Assert.That(data.MachineId, Is.EqualTo(new Guid(MachineId)));
        Assert.That(data.MachineValue, Is.EqualTo(0x11223344));
        Assert.That(data.ClientValue, Is.EqualTo(0x55667788));
        Assert.That(data.Language, Is.EqualTo(language));
    }

    [Test]
    public void Read_KnownBytes() {
        byte[] bytes = [
            1, // type
            1, 0, (byte) 'a', 0, // id
            1, 0, (byte) 'b', 0, // password
            0, 0, // login type
            1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, // machine id
            9, 0, 0, 0, // machine value
            3, 0, 0, 0, // client value
            2, 0, (byte) 'K', (byte) 'R', // language
        ];
        var reader = new ByteReader(bytes, 0);
        ResponseLoginData data = ResponseLoginData.Read(reader);

        Assert.That(reader.Position, Is.EqualTo(39));
        Assert.That(data, Is.EqualTo(new ResponseLoginData(1, "a", "b", 0, new Guid(MachineId), 9, 3, "KR")));
    }

    // WriteLoginB (classobject.cpp:147, CClientPlatformNexonKorea's passport login): the ticket in the id's place, the
    // hardware id string in the password's, short login type, int value, 16 bytes machine id, int machine value, int
    // client value, no language. Its 28 bytes after the login type are as long as form A's with a two-letter language,
    // so the ticket's prefix tells them apart.
    private static byte[] TicketBytes(byte type, string ticket, string hardwareId, short loginType) {
        var writer = new ByteWriter();
        writer.WriteByte(type);
        writer.WriteUnicodeString(ticket);
        writer.WriteUnicodeString(hardwareId);
        writer.WriteShort(loginType);
        writer.WriteInt(0x0BADF00D);
        writer.WriteBytes(MachineId);
        writer.WriteInt(0x11223344);
        writer.WriteInt(0x55667788);
        return writer.Buffer.AsSpan(0, writer.Length).ToArray();
    }

    [TestCase("m2t.abcDEF-_0123", "")]
    [TestCase("M2T.upper", "hardware")]
    public void Read_TheTicketForm(string ticket, string hardwareId) {
        byte[] bytes = TicketBytes(2, ticket, hardwareId, 3);

        var reader = new ByteReader(bytes, 0);
        ResponseLoginData data = ResponseLoginData.Read(reader);

        Assert.Multiple(() => {
            Assert.That(reader.Position, Is.EqualTo(bytes.Length));
            Assert.That(data, Is.EqualTo(new ResponseLoginData(2, "", "", 3, new Guid(MachineId), 0x11223344, 0x55667788, "", ticket)));
        });
    }

    // Form A with a two-letter language is as long as the ticket form: an id without the prefix stays form A.
    [Test]
    public void Read_FormAOfTheSameLength_StaysFormA() {
        byte[] formA = ClientBytes(1, "m2tx", "pw", 0, 9, 3, "KR");
        byte[] ticket = TicketBytes(1, "m2tx", "pw", 0);

        ResponseLoginData data = ResponseLoginData.Read(new ByteReader(formA, 0));

        Assert.Multiple(() => {
            Assert.That(formA, Has.Length.EqualTo(ticket.Length));
            Assert.That(data.Ticket, Is.Null);
            Assert.That((data.User, data.Password, data.Language), Is.EqualTo(("m2tx", "pw", "KR")));
        });
    }

    // The login server's packet log (Session.LogRecv) shows a login's length only: its bytes hold the password or the ticket.
    [Test]
    public void ThePacketLogShowsNeitherThePasswordNorTheTicket() {
        const string ticket = ResponseLoginData.TicketPrefix + "logtest";
        foreach ((string user, string secret) in new[] { ("someone", "pw-in-log"), (ticket, ticket) }) {
            byte[] body = ClientBytes(1, user, user == ticket ? "" : secret, 0, 0, 0, "KR");
            byte[] packet = [0x03, 0x00, .. body];
            string text = Session.RecvText(packet);
            string hex = Encoding.Unicode.GetBytes(secret).ToHexString(secret.Length * 2, ' ');
            Assert.Multiple(() => {
                Assert.That(text, Is.EqualTo($"{packet.Length} bytes (a login: not shown)"));
                Assert.That(text, Does.Not.Contain(hex));
            });
        }
        byte[] other = [0x01, 0x00, 0xAB];
        Assert.That(Session.RecvText(other), Is.EqualTo("01 00 AB"));
    }

    // The local test capture (TST_PKT_DIR) writes received packets to a file: a login shows its length only there too.
    [Test]
    public void TheTestCaptureShowsNeitherThePasswordNorTheTicket() {
        const string ticket = ResponseLoginData.TicketPrefix + "capturetest";
        foreach ((string user, string secret) in new[] { ("someone", "pw-in-capture"), (ticket, ticket) }) {
            byte[] body = ClientBytes(1, user, user == ticket ? "" : secret, 0, 0, 0, "KR");
            byte[] packet = [0x03, 0x00, .. body];
            string line = Session.TstText(0x0003, packet);
            Assert.Multiple(() => {
                Assert.That(line, Is.EqualTo($"0x0003\t{packet.Length}\t(a login: not shown)"));
                Assert.That(line, Does.Not.Contain(Convert.ToHexString(Encoding.Unicode.GetBytes(secret))));
            });
        }
        Assert.That(Session.TstText(0x0001, [0x01, 0x00, 0xAB]), Is.EqualTo("0x0001\t3\t0100AB"));
    }
}
