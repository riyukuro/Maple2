using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Packets;

namespace Maple2.Server.Tests.Core;

// The bytes of the extension ServerWindows: what the server sends, and that no bytes of a client do more than be dropped.
public class ServerWindowPacketTests {
    private static byte[] Body(byte[] packet, int at) {
        int size = BitConverter.ToInt32(packet, at + 1), here = BitConverter.ToInt32(packet, at + 5);
        Assert.That(packet, Has.Length.EqualTo(at + 9 + here));
        byte[] sent = packet[(at + 9)..];
        if (packet[at] == 0) {
            Assert.That(here, Is.EqualTo(size));
            return sent;
        }
        using var output = new MemoryStream();
        using (var inflate = new DeflateStream(new MemoryStream(sent), CompressionMode.Decompress)) {
            inflate.CopyTo(output);
        }
        Assert.That(output.Length, Is.EqualTo(size));
        return output.ToArray();
    }

    private static byte[] Sent(Action<ByteWriter> write) {
        var writer = new ByteWriter();
        write(writer);
        return writer.ToArray();
    }

    private static void Name(ByteWriter writer, string name) {
        writer.WriteByte((byte) name.Length);
        writer.WriteBytes(Encoding.ASCII.GetBytes(name));
    }

    private static byte[] Press(int values = 2) => Sent(writer => {
        writer.WriteByte(2);
        writer.WriteInt(7);
        writer.WriteInt(3);
        writer.WriteInt(12);
        Name(writer, "goals");
        Name(writer, "kill-10");
        Name(writer, "claim");
        writer.WriteByte((byte) values);
        for (int i = 0; i < values; i++) {
            Name(writer, $"n{i}");
            writer.WriteInt(-i);
        }
    });

    [Test]
    public void TheServersFiveMessages_HaveTheirFieldsInOrder() {
        byte[] open = ServerWindowPacket.Open(5, 2, ServerWindowCause.Act, 9, "{}"u8.ToArray()).ToArray();
        byte[] offer = ServerWindowPacket.Offer(new JsonObject { ["entries"] = new JsonArray() }).ToArray();
        byte[] change = ServerWindowPacket.Change(5, 3, "{}"u8.ToArray()).ToArray();
        byte[] answer = ServerWindowPacket.Answer(5, 9, false, "No").ToArray();

        Assert.Multiple(() => {
            Assert.That(offer[..5], Is.EqualTo(new byte[] { 0x00, 0x7E, 12, 0, 1 }));
            Assert.That(Encoding.UTF8.GetString(Body(offer, 5)), Is.EqualTo("{\"entries\":[]}"));
            Assert.That(open, Is.EqualTo(new byte[] {
                0x00, 0x7E, 12, 1, 5, 0, 0, 0, 2, 0, 0, 0, 1, 9, 0, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, (byte) '{', (byte) '}',
            }));
            Assert.That(change[..12], Is.EqualTo(new byte[] { 0x00, 0x7E, 12, 2, 5, 0, 0, 0, 3, 0, 0, 0 }));
            Assert.That(ServerWindowPacket.Close(5).ToArray(), Is.EqualTo(new byte[] { 0x00, 0x7E, 12, 3, 5, 0, 0, 0 }));
            Assert.That(answer[..13], Is.EqualTo(new byte[] { 0x00, 0x7E, 12, 4, 5, 0, 0, 0, 9, 0, 0, 0, 1 }));
            Assert.That(Encoding.UTF8.GetString(Body(answer, 13)), Is.EqualTo("{\"text\":\"No\"}"));
            Assert.That(Encoding.UTF8.GetString(Body(ServerWindowPacket.Answer(5, 9, true, null).ToArray(), 13)), Is.EqualTo("{}"));
        });
    }

    [Test]
    public void ABodyThatGetsSmaller_IsPacked_AndTextsAreNotEscaped() {
        byte[] body = ServerWindowPacket.Bytes(new JsonObject { ["title"] = string.Concat(Enumerable.Repeat("\uC624\uB298\uC758 ", 50)) });
        byte[] open = ServerWindowPacket.Open(1, 1, ServerWindowCause.None, 0, body).ToArray();

        Assert.Multiple(() => {
            Assert.That(open[17], Is.EqualTo(1));
            Assert.That(open, Has.Length.LessThan(body.Length));
            Assert.That(Body(open, 17), Is.EqualTo(body));
            Assert.That(Encoding.UTF8.GetString(body), Does.Contain("\uC624\uB298\uC758"));
        });
    }

    [Test]
    public void TheClientsFiveMessages_AreRead() {
        byte[] hello = Sent(writer => {
            writer.WriteByte(0);
            writer.WriteByte(1);
            Name(writer, "en");
            writer.WriteByte(2);
            Name(writer, "list");
            Name(writer, "some:wheel");
        });
        var press = (ServerWindowRequest.Press) ServerWindowRequest.Read(Press())!;

        Assert.Multiple(() => {
            Assert.That(ServerWindowRequest.Read(hello), Is.InstanceOf<ServerWindowRequest.Hello>()
                .With.Property("Language").EqualTo("en").And.Property("Parts").EqualTo(new[] { "list", "some:wheel" }));
            Assert.That(ServerWindowRequest.Read([1, 4, 0, 0, 0, 1, (byte) 'a']), Is.EqualTo(new ServerWindowRequest.Ask(4, "a")));
            Assert.That((press.Act, press.Window, press.Revision, press.Part, press.Row, press.Button), Is.EqualTo((7u, 3u, 12u, "goals", "kill-10", "claim")));
            Assert.That(press.Values, Is.EqualTo(new KeyValuePair<string, int>[] { new("n0", 0), new("n1", -1) }));
            Assert.That(ServerWindowRequest.Read([3, 5, 0, 0, 0]), Is.EqualTo(new ServerWindowRequest.Closed(5)));
            Assert.That(ServerWindowRequest.Read([4, 5, 0, 0, 0]), Is.EqualTo(new ServerWindowRequest.Again(5)));
        });
    }

    // A later client's hello may be longer; every other message ends where it ends.
    [Test]
    public void BytesTooFewOrTooMany_AreNoRequest() {
        byte[] press = Press();
        byte[] hello = [0, 1, 2, (byte) 'e', (byte) 'n', 0];

        Assert.Multiple(() => {
            Assert.That(Enumerable.Range(0, press.Length).Select(length => ServerWindowRequest.Read(press.AsSpan(0, length))), Has.All.Null);
            Assert.That(ServerWindowRequest.Read([.. press, 0]), Is.Null);
            Assert.That(ServerWindowRequest.Read(hello), Is.Not.Null);
            Assert.That(ServerWindowRequest.Read([.. hello, 0]), Is.Null);
            Assert.That(ServerWindowRequest.Read([0, 2, .. hello[2..], 1, 2, 3]), Is.Not.Null);
            Assert.That(ServerWindowRequest.Read([0, 0, .. hello[2..]]), Is.Null, "there is no format 0");
        });
    }

    [Test]
    public void NamesACLientCannotMean_AreNoRequest() {
        static ServerWindowRequest? Ask(byte[] name) => ServerWindowRequest.Read([1, 1, 0, 0, 0, (byte) name.Length, .. name]);

        Assert.Multiple(() => {
            Assert.That(Ask(Encoding.ASCII.GetBytes(new string('a', 40))), Is.Not.Null);
            Assert.That(Ask(Encoding.ASCII.GetBytes(new string('a', 41))), Is.Null);
            Assert.That(Ask([]), Is.Null);
            Assert.That(Ask("A"u8.ToArray()), Is.Null);
            Assert.That(Ask("a/b"u8.ToArray()), Is.Null);
            Assert.That(Ask("a:b"u8.ToArray()), Is.Null, "only a kind of part has a prefix");
            Assert.That(Ask("a\n"u8.ToArray()), Is.Null);
            Assert.That(Ask([0xEA, 0xB0, 0x80]), Is.Null);
            Assert.That(ServerWindowRequest.Read(Press(ServerWindowRequest.MaxValues)), Is.Not.Null);
            Assert.That(ServerWindowRequest.Read(Press(ServerWindowRequest.MaxValues + 1)), Is.Null);
        });
    }

    // Damaged and random bytes: a whole request inside the limits, or null; never an exception.
    [Test]
    public void AnyBytes_AreARequestInsideTheLimitsOrNothing() {
        var random = new Random(1796);
        byte[] press = Press(5);
        int read = 0;
        for (int i = 0; i < 200_000; i++) {
            byte[] bytes;
            if (i % 2 == 0) {
                bytes = new byte[random.Next(0, 60)];
                random.NextBytes(bytes);
                if (bytes.Length > 0) {
                    bytes[0] %= 6;
                }
            } else {
                bytes = (byte[]) press.Clone();
                for (int n = random.Next(1, 4); n > 0; n--) {
                    bytes[random.Next(bytes.Length)] = (byte) random.Next(256);
                }
            }
            switch (ServerWindowRequest.Read(bytes)) {
                case null:
                    continue;
                case ServerWindowRequest.Press got:
                    if (got.Values.Count > ServerWindowRequest.MaxValues || !ServerWindowRequest.IsName(got.Part) || !ServerWindowRequest.IsName(got.Button)
                        || got.Row.Length > 0 && !ServerWindowRequest.IsName(got.Row)) {
                        Assert.Fail(Convert.ToHexString(bytes));
                    }
                    break;
                case ServerWindowRequest.Hello got:
                    if (got.Parts.Count > ServerWindowRequest.MaxParts || got.Language.Length > 16) {
                        Assert.Fail(Convert.ToHexString(bytes));
                    }
                    break;
            }
            read++;
        }
        Assert.That(read, Is.InRange(1000, 199_000));
    }

    // Not a test case: an attribute cannot hold half a character.
    [Test]
    public void HalfACharacter_IsRefused() {
        Assert.That(ServerWindowText.IsValid("a" + (char) 0xD800 + "b"), Is.False);
        Assert.That(ServerWindowText.IsValid("a" + (char) 0xDC00), Is.False);
    }

    [TestCase("Defeat 10 monsters\nin any field", true)]
    [TestCase("\uC624\uB298\uC758 \uBAA9\uD45C 😀", true)]
    [TestCase("a\tb", false)]
    [TestCase("a\u2028b", false)]
    [TestCase("a\u202Eb", false)]
    [TestCase("a\u2067b", false)]
    [TestCase("a\u0301\u0301\u0301\u0301", true)]
    [TestCase("a\u0301\u0301\u0301\u0301\u0301", false)]
    public void TextsTheClientRefuses_AreKnownHere(string text, bool valid) => Assert.That(ServerWindowText.IsValid(text), Is.EqualTo(valid));

    [Test]
    public void ACharacterOutsideTheBasicPlane_CountsOnce() => Assert.That(ServerWindowText.Length("a😀b"), Is.EqualTo(3));

    [TestCase("goals/kill.png", true)]
    [TestCase("kill", true)]
    [TestCase("", false)]
    [TestCase("/kill", false)]
    [TestCase("a//b", false)]
    [TestCase("../a", false)]
    [TestCase("a/.b", false)]
    [TestCase("A", false)]
    [TestCase("a\\b", false)]
    public void APicturesPath_StaysInsideThePack(string path, bool valid) => Assert.That(ServerWindowText.IsPath(path), Is.EqualTo(valid));
}
