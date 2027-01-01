using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Packets;

namespace Maple2.Server.Tests.Core;

// The bytes of the extension ServerBlocks: what the server sends, and that no bytes of a client do more than be dropped.
public class ServerBlockPacketTests {
    private static byte[] Sent(Action<ByteWriter> write) {
        var writer = new ByteWriter();
        write(writer);
        return writer.ToArray();
    }

    private static void Name(ByteWriter writer, string name) {
        writer.WriteByte((byte) name.Length);
        writer.WriteBytes(Encoding.ASCII.GetBytes(name));
    }

    internal static byte[] Hello(int format = 1, bool phone = false, string language = "en", params (int Group, string Name, int Version)[] knows) => Sent(writer => {
        writer.WriteByte(0);
        writer.WriteByte((byte) format);
        writer.WriteByte((byte) (phone ? 1 : 0));
        Name(writer, language);
        writer.WriteShort((short) knows.Length);
        foreach ((int group, string name, int version) in knows) {
            writer.WriteByte((byte) group);
            Name(writer, name);
            writer.WriteByte((byte) version);
        }
    });

    internal static byte[] Press(uint panel, uint state, string part, string row, string button, params (string Name, object Value)[] values) => Sent(writer => {
        writer.WriteByte(6);
        writer.WriteInt((int) panel);
        writer.WriteInt((int) state);
        Name(writer, part);
        Name(writer, row);
        Name(writer, button);
        writer.WriteByte((byte) values.Length);
        foreach ((string name, object value) in values) {
            Name(writer, name);
            if (value is string text) {
                writer.WriteByte(1);
                writer.WriteShort((short) Encoding.UTF8.GetByteCount(text));
                writer.WriteBytes(Encoding.UTF8.GetBytes(text));
            } else {
                writer.WriteByte(0);
                writer.WriteLong(Convert.ToInt64(value));
            }
        }
    });

    internal static byte[] Asked(byte what, uint panel) => Sent(writer => {
        writer.WriteByte(7);
        writer.WriteByte(what);
        writer.WriteInt((int) panel);
    });

    private static readonly byte[][] Real = [
        Hello(knows: [(0, "text", 1), (0, "table", 2), (1, "hud", 1), (2, "goal", 1), (3, "bag.tabs", 1), (4, "knight", 1)]),
        Hello(phone: true, language: "zh-tw"),
        Press(7, 3, "slots", "1", "use", ("colour", 5L), ("name", "Ann\u00e9")),
        Press(1, 1, "foot", "", "again"),
        Asked(0, 9),
    ];

    [Test]
    public void TheServersMessages_HaveTheirFieldsInOrder() {
        byte[] show = ServerBlockPacket.Show(5, 2, true, "{}"u8.ToArray()).ToArray();
        byte[] pack = ServerBlockPacket.ShowFromPack(5, 2, false, "meter").ToArray();
        byte[] values = ServerBlockPacket.Values(5, 2, [new(1, -2), new(2, 1L << 40), new(3, 0, "ab")]).ToArray();
        byte[] marks = ServerBlockPacket.Marks([
            new(ServerBlockMark.Act.RemoveAll, 0), new(ServerBlockMark.Act.Put, 1, "{}"u8.ToArray()), new(ServerBlockMark.Act.Move, 1, null, 1, -1, 2),
            new(ServerBlockMark.Act.Remove, 3),
        ]).ToArray();

        Assert.Multiple(() => {
            Assert.That(show, Is.EqualTo(new byte[] { 0x00, 0x7E, 13, 1, 5, 0, 0, 0, 2, 0, 0, 0, 1, 0, 2, 0, 0, 0, 2, 0, 0, 0, (byte) '{', (byte) '}' }));
            Assert.That(pack, Is.EqualTo(new byte[] { 0x00, 0x7E, 13, 1, 5, 0, 0, 0, 2, 0, 0, 0, 0, 2, 5, (byte) 'm', (byte) 'e', (byte) 't', (byte) 'e', (byte) 'r' }));
            Assert.That(values, Is.EqualTo(new byte[] {
                0x00, 0x7E, 13, 2, 5, 0, 0, 0, 2, 0, 0, 0, 3, 0, 1, 0, 0, 0xFE, 0xFF, 0xFF, 0xFF, 2, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 3, 0, 2, 2, 0, (byte) 'a', (byte) 'b',
            }));
            Assert.That(ServerBlockPacket.Hide(5).ToArray(), Is.EqualTo(new byte[] { 0x00, 0x7E, 13, 3, 5, 0, 0, 0 }));
            Assert.That(marks, Is.EqualTo(new byte[] {
                0x00, 0x7E, 13, 4, 4, 0, 3, 0, 0, 0, 0, 0, 1, 0, 0, 0, 2, 0, (byte) '{', (byte) '}', 1, 1, 0, 0, 0, 1, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 2, 0, 0, 0, 2, 3, 0, 0, 0,
            }));
            Assert.That(ServerBlockPacket.Word("a.b", null).ToArray(), Is.EqualTo(new byte[] { 0x00, 0x7E, 13, 5, 1, 3, (byte) 'a', (byte) '.', (byte) 'b' }));
            Assert.That(ServerBlockPacket.Word("a", "1"u8.ToArray()).ToArray(), Is.EqualTo(new byte[] { 0x00, 0x7E, 13, 5, 0, 1, (byte) 'a', 0, 1, 0, 0, 0, 1, 0, 0, 0, (byte) '1' }));
        });
    }

    [Test]
    public void AClientsMessages_AreReadWhole() {
        var hello = (ServerBlockRequest.Hello) ServerBlockRequest.Read(Real[0])!;
        var press = (ServerBlockRequest.Press) ServerBlockRequest.Read(Real[2])!;

        Assert.Multiple(() => {
            Assert.That((hello.Format, hello.Phone, hello.Language, hello.Knows.Count), Is.EqualTo(((byte) 1, false, "en", 6)));
            Assert.That(hello.Has(ServerBlockGroup.Part, "table", 2), Is.True);
            Assert.That(hello.Has(ServerBlockGroup.Part, "table"), Is.False, "another version");
            Assert.That(hello.Has(ServerBlockGroup.Place, "text"), Is.False, "another group");
            Assert.That(((ServerBlockRequest.Hello) ServerBlockRequest.Read(Real[1])!).Phone, Is.True);
            Assert.That((press.Panel, press.State, press.Part, press.Row, press.Button), Is.EqualTo((7u, 3u, "slots", "1", "use")));
            Assert.That(press.Values["colour"], Is.EqualTo(new ServerBlockRequest.Handed(5)));
            Assert.That(press.Values["name"].Text, Is.EqualTo("Ann\u00e9"));
            Assert.That(ServerBlockRequest.Read(Real[4]), Is.EqualTo(new ServerBlockRequest.Asked(ServerBlockRequest.Sight.Opened, 9)));
            Assert.That(ServerBlockRequest.Read([.. Hello(format: 2), 1, 2, 3]), Is.Not.Null, "fields of a later format are left");
        });
    }

    [Test]
    public void WhatIsOverALimitOrNoMessage_IsNull() {
        (int, string, int)[] Names(int count) => Enumerable.Range(0, count).Select(i => (0, $"p{i}", 1)).ToArray();
        (string, object)[] Handed(int count) => Enumerable.Range(0, count).Select(i => ($"p{i}", (object) 1L)).ToArray();

        Assert.Multiple(() => {
            Assert.That(ServerBlockRequest.Read(Hello(knows: Names(ServerBlockLimits.Names))), Is.Not.Null);
            Assert.That(ServerBlockRequest.Read(Hello(knows: Names(ServerBlockLimits.Names + 1))), Is.Null);
            Assert.That(ServerBlockRequest.Read([.. Hello(), 0]), Is.Null, "a byte behind this format's own");
            Assert.That(ServerBlockRequest.Read(Hello(knows: [(0, "text", 1), (0, "text", 1)])), Is.Null, "twice");
            Assert.That(ServerBlockRequest.Read(Hello(knows: [(0, "text", 0)])), Is.Null, "no version");
            Assert.That(ServerBlockRequest.Read(Hello(knows: [(0, "../x", 1)])), Is.Null, "no name");
            Assert.That(((ServerBlockRequest.Hello) ServerBlockRequest.Read(Hello(knows: [(9, "later", 1)]))!).Knows, Is.Empty, "a later group");

            Assert.That(ServerBlockRequest.Read(Press(1, 1, "a", "", "b", Handed(ServerBlockLimits.Handed))), Is.Not.Null);
            Assert.That(ServerBlockRequest.Read(Press(1, 1, "a", "", "b", Handed(ServerBlockLimits.Handed + 1))), Is.Null);
            Assert.That(ServerBlockRequest.Read(Press(1, 1, "a", "", "b", ("t", new string('x', ServerBlockLimits.HandedText)))), Is.Not.Null);
            Assert.That(ServerBlockRequest.Read(Press(1, 1, "a", "", "b", ("t", new string('x', ServerBlockLimits.HandedText + 1)))), Is.Null);
            Assert.That(ServerBlockRequest.Read(Press(1, 1, "a", "", "b", ("t", "a\nb"))), Is.Null, "a control character");
            Assert.That(ServerBlockRequest.Read(Press(1, 1, "a", "", "b", ("t", 1L), ("t", 2L))), Is.Null, "a value twice");
            Assert.That(ServerBlockRequest.Read(Press(0, 1, "a", "", "b")), Is.Null, "no panel");
            Assert.That(ServerBlockRequest.Read(new byte[ServerBlockLimits.Press + 1]), Is.Null);
            Assert.That(ServerBlockRequest.Read([.. Asked(0, 1), 0]), Is.Null);
            Assert.That(ServerBlockRequest.Read(Asked(3, 1)), Is.Null);
            for (byte kind = 1; kind <= 5; kind++) {
                Assert.That(ServerBlockRequest.Read([kind, 1, 0, 0, 0]), Is.Null, $"kind {kind} is the server's");
            }
            Assert.That(ServerBlockRequest.Read([]), Is.Null);
        });
    }

    [Test]
    public void AMillionBadMessages_AreDroppedQuicklyAndCheaply() {
        int read = 0;
        HostileBytes.Cost cost = HostileBytes.Try(Real, 1_000_000, message => read += ServerBlockRequest.Read(message) == null ? 0 : 1, ServerBlockLimits.Hello + 100);
        TestContext.Out.WriteLine($"{cost}, {read} read as a message");

        Assert.Multiple(() => {
            Assert.That(read, Is.GreaterThan(1000), "some changed bytes still are a message");
            Assert.That(cost.Longest, Is.LessThan(TimeSpan.FromMilliseconds(50)));
            Assert.That(cost.MostBytes, Is.LessThan(256 << 10));
        });
    }
}
