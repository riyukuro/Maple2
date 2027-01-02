using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Core.Rates;
using Maple2.Server.Login.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Login;

namespace Maple2.Server.Tests.Core;

using File = System.IO.File; // in here, before the namespace Maple2.File

// What the server tells a client's server list: which file can be shown, who is offered it, and what an ask gets.
[NonParallelizable] // the info is process wide
public class ServerInfoTests {
    private const string Invite = "https://discord.gg/harbortown";

    private string folder = "";

    [SetUp]
    public void SetUp() => folder = Directory.CreateTempSubdirectory("server-info-").FullName;

    [TearDown]
    public void TearDown() {
        ServerInfo.Current = null;
        Target.ServerExtensions = true;
        Directory.Delete(folder, true);
    }

    private static byte[] Chunk(string type, byte[] data) {
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
        data.CopyTo(chunk, 8);
        return chunk;
    }

    private static byte[] Png(int wide = 640, int high = 320, int size = 100, bool pixels = true, bool end = true) {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, wide);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), high);
        byte[] data = Enumerable.Range(0, size).Select(i => (byte) (i * 7)).ToArray();
        return [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Chunk("IHDR", header), .. pixels ? Chunk("IDAT", data) : [], .. end ? Chunk("IEND", []) : []];
    }

    private ServerInfo? Read(string json, byte[]? picture, out string? problem) {
        string path = Path.Combine(folder, "info.json");
        File.WriteAllText(path, json);
        if (picture != null) {
            File.WriteAllBytes(Path.Combine(folder, "town.png"), picture);
        }
        return ServerInfo.Read(path, out problem);
    }

    private ServerInfo Info(string json, byte[]? picture = null) {
        ServerInfo? info = Read(json, picture, out string? problem);
        Assert.That(problem, Is.Null);
        return info!;
    }

    private ServerInfo Full(byte[]? picture = null) => Info($$"""
        {"text": " A small server for friends. ", "picture": "town.png", "discord": "{{Invite}}", "website": "https://www.example.com/a?b=c#d", "players": true, "most": 200}
        """, picture ?? Png());

    [TestCase(null)]
    [TestCase("  ")]
    public void WithoutAFile_NothingIsOffered(string? none) {
        Assert.That(ServerInfo.Read(none, out string? problem), Is.Null);
        Assert.That(problem, Is.Null);
    }

    [Test]
    public void TheFile_IsReadOnce() {
        byte[] picture = Png();
        ServerInfo info = Full(picture);
        File.WriteAllBytes(Path.Combine(folder, "town.png"), [1]);

        Assert.Multiple(() => {
            Assert.That(info.Text, Is.EqualTo("A small server for friends."));
            Assert.That(info.Discord, Is.EqualTo(Invite));
            Assert.That(info.Website, Is.EqualTo("https://www.example.com/a?b=c#d"));
            Assert.That(info.ShowsPlayers, Is.True);
            Assert.That(info.Most, Is.EqualTo(200));
            Assert.That(info.Picture, Is.EqualTo(picture));
            Assert.That(info.PictureHash, Is.EqualTo(SHA256.HashData(picture)));
            Assert.That(Info("{}").ShowsPlayers, Is.True, "the number is shown unless the file says no");
            Assert.That(Info("""{"players": false, "most": 5}""").Most, Is.Null);
            Assert.That(Info("{\"text\": \"\uC791\uC740 \uB9C8\uC744 \U0001F30A caf\u00E9\"}").Text, Is.EqualTo("\uC791\uC740 \uB9C8\uC744 \U0001F30A caf\u00E9"));
        });
    }

    [TestCase("")]
    [TestCase("[]")]
    [TestCase("""{"txt": "a"}""")]
    [TestCase("""{"text": 5}""")]
    [TestCase("""{"text": "a\nb"}""")]
    [TestCase("""{"text": "a\u202Eb"}""")]
    [TestCase("""{"text": "a\u200Bb"}""")]
    [TestCase("""{"text": "a\u0301\u0301\u0301\u0301\u0301"}""")]
    [TestCase("""{"players": "yes"}""")]
    [TestCase("""{"rates": "yes"}""")]
    [TestCase("""{"most": 0}""")]
    [TestCase("""{"most": 1.5}""")]
    [TestCase("""{"most": 100000}""")]
    [TestCase("""{"text": "\u3164 \u2800"}""")]
    [TestCase("""{"picture": "none.png"}""")]
    [TestCase("""{"discord": "discord.gg/harbortown"}""")]
    [TestCase("""{"discord": "http://discord.gg/harbortown"}""")]
    [TestCase("""{"discord": "https://www.example.com/harbortown"}""")]
    [TestCase("""{"discord": "https://discord.gg.example.com/harbortown"}""")]
    [TestCase("""{"discord": "https://notdiscord.com/harbortown"}""")]
    [TestCase("""{"discord": "https://pages.discord.com/harbortown"}""")]
    [TestCase("""{"discord": "https://discord.gg:8443/harbortown"}""")]
    [TestCase("""{"website": "https://"}""")]
    [TestCase("""{"website": "https://localhost/"}""")]
    [TestCase("""{"website": "https://10.0.0.1/"}""")]
    [TestCase("""{"website": "https://0x7f.1/"}""")]
    [TestCase("""{"website": "https://home.local/"}""")]
    [TestCase("""{"website": "https://my.localhost/"}""")]
    [TestCase("""{"website": "https://www..example.com/"}""")]
    [TestCase("""{"website": "https://www.example.com./"}""")]
    [TestCase("""{"website": "https://www.example.com@other.example/"}""")]
    [TestCase("""{"website": "https://www.example.com%2eother.example/"}""")]
    [TestCase("""{"website": "https://www.example.com\\other"}""")]
    [TestCase("""{"website": "https://www.exаmple.com/"}""")]
    [TestCase("""{"website": "https://www.example.com/a b"}""")]
    [TestCase("""{"website": "javascript:alert(1)"}""")]
    public void AFileTheClientWouldNotShow_IsAProblem(string json) {
        Assert.That(Read(json, null, out string? problem), Is.Null);
        Assert.That(problem, Does.StartWith("SERVER_INFO: "));
        Assert.That(problem, Does.Not.Contain("\n"));
    }

    [Test]
    public void TheLimits_AreTheClients() {
        string address = "https://www.example.com/";
        Assert.Multiple(() => {
            Assert.That(Info($$"""{"text": "{{new string('a', 160)}}"}""").Text, Has.Length.EqualTo(160));
            Assert.That(Read($$"""{"text": "{{new string('a', 161)}}"}""", null, out _), Is.Null);
            Assert.That(Info($$"""{"website": "{{address.PadRight(200, 'a')}}"}""").Website, Has.Length.EqualTo(200));
            Assert.That(Read($$"""{"website": "{{address.PadRight(201, 'a')}}"}""", null, out _), Is.Null);
            Assert.That(Read($$"""{"website": "{{address.PadRight(199, 'a')}}|"}""", null, out _), Is.Null, "the client writes three characters for the last one");
            Assert.That(Info("{\"most\": 99999}").Most, Is.EqualTo(99999));
            Assert.That(Info("{\"website\": \"https://example.com:8443/a\"}").Website, Is.EqualTo("https://example.com:8443/a"));
            Assert.That(Info("{\"discord\": \"https://discord.com/invite/harbortown\"}").Discord, Is.EqualTo("https://discord.com/invite/harbortown"));
            Assert.That(Info("{\"text\": \"  \"}").Text, Is.Empty, "no text");
        });
    }

    private static IEnumerable<TestCaseData> Pictures() {
        int rest = Png(size: 0).Length;
        yield return new TestCaseData(Png(1024, 512), true).SetArgDisplayNames("the largest size");
        yield return new TestCaseData(Png(1025, 512), false).SetArgDisplayNames("too wide");
        yield return new TestCaseData(Png(1024, 513), false).SetArgDisplayNames("too high");
        yield return new TestCaseData(Png(0, 10), false).SetArgDisplayNames("no width");
        yield return new TestCaseData(Png(-1, 10), false).SetArgDisplayNames("a width past 2^31");
        yield return new TestCaseData(Png(size: (512 << 10) - rest), true).SetArgDisplayNames("the most bytes");
        yield return new TestCaseData(Png(size: (512 << 10) - rest + 1), false).SetArgDisplayNames("a byte too many");
        yield return new TestCaseData(Png(pixels: false), false).SetArgDisplayNames("no pixels");
        yield return new TestCaseData(Png(end: false), false).SetArgDisplayNames("no end");
        yield return new TestCaseData(Png()[..^20], false).SetArgDisplayNames("cut off");
        yield return new TestCaseData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, false).SetArgDisplayNames("a JPEG");
        yield return new TestCaseData(Array.Empty<byte>(), false).SetArgDisplayNames("empty");
    }

    [TestCaseSource(nameof(Pictures))]
    public void APicture_IsAPngOfALimitedSize(byte[] picture, bool taken) {
        ServerInfo? info = Read("""{"picture": "town.png"}""", picture, out string? problem);

        Assert.That(info?.Picture, Is.EqualTo(taken ? picture : null));
        Assert.That(problem, taken ? Is.Null : Does.Contain("town.png"));
    }

    // Every client gets the hello. The original one reads its first 19 bytes, which stay as they are; behind them the offer
    // has one byte more, with the bit. A game server never offers it.
    [Test]
    public void TheHello_ChangesOnlyWithAFile() {
        LoginSession login = new TestLoginSession().Start();
        byte[] off = login.WriteHello().ToArray(), game = new TestGameSession().Start().WriteHello().ToArray();
        ServerInfo.Current = Full();
        byte[] on = login.WriteHello().ToArray();

        Assert.Multiple(() => {
            Assert.That(off[25], Is.EqualTo(2), "the bits of a server without the file fit in two bytes");
            Assert.That(on, Is.EqualTo((byte[]) [.. off[..25], 3, .. off[26..], 1 << (int) ServerExtension.ServerInfo % 8]));
            Assert.That(new TestGameSession().Start().WriteHello().ToArray(), Is.EqualTo(game));
        });
        Target.ServerExtensions = false;
        Assert.That(login.WriteHello().ToArray(), Is.EqualTo(off[..19]), "no extension, no offer");
    }

    private static (TestLoginSession Test, LoginSession Session) Connect(params ServerExtension[] asked) {
        var test = new TestLoginSession();
        LoginSession session = test.Start(init: false);
        TestLoginSession.SetField(session, "name", "203.0.113.5:1");
        session.WriteHello();
        new ResponseVersionHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteInt((int) Session.VERSION);
            writer.WriteShort(47);
            writer.WriteShort(0);
            if (asked.Length > 0) {
                ExtensionBlock.Write(writer, ExtensionSet.Of(asked));
            }
        }));
        return (test, session);
    }

    private static ByteReader Ask(params byte[] rest) => TestGameSession.Packet(writer => {
        writer.WriteByte((byte) ExtensionCommand.ServerInfo);
        writer.WriteBytes(rest);
    });

    private static Dictionary<byte, byte[]> Fields(byte[] packet) {
        var reader = new ByteReader(packet, 0);
        Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.Extension));
        Assert.That(reader.ReadByte(), Is.EqualTo(16));
        Assert.That(reader.ReadByte(), Is.Zero);
        Assert.That(reader.ReadByte(), Is.EqualTo(1));
        var fields = new Dictionary<byte, byte[]>();
        for (int count = reader.Read<ushort>(); count > 0; count--) {
            fields.Add(reader.ReadByte(), reader.ReadBytes(reader.Read<ushort>()));
        }
        Assert.That(reader.Available, Is.Zero);
        return fields;
    }

    // What the connection is told after its version is the login request alone, with the file and without it: nothing of the
    // info goes out before it is asked for, and an ask of a client without the bit gets nothing.
    [Test]
    public void AClientThatDoesNotAsk_GetsWhatItGotBefore() {
        string[] Sent(bool asks, params ServerExtension[] asked) {
            (TestLoginSession test, LoginSession session) = Connect(asked);
            if (asks) {
                new ExtensionHandler().Handle(session, Ask(0));
                new ExtensionHandler().Handle(session, Ask(1));
            }
            string[] sent = test.TakeSent().Select(Convert.ToHexString).ToArray();
            session.Dispose();
            return sent;
        }
        string[] before = Sent(false);
        Assert.That(Sent(true, ServerExtension.ServerInfo), Is.EqualTo(before), "no file");

        ServerInfo.Current = Full();
        Assert.Multiple(() => {
            Assert.That(before.Last(), Is.EqualTo(Convert.ToHexString(RequestPacket.Login().ToArray())));
            Assert.That(Sent(false), Is.EqualTo(before));
            Assert.That(Sent(false, ServerExtension.ServerInfo), Is.EqualTo(before));
            Assert.That(Sent(true), Is.EqualTo(before));
            Assert.That(Sent(true, ServerExtension.ChannelLoad), Is.EqualTo(before));
        });
    }

    [Test]
    public void AnAsk_GetsWhatTheFileSays_AndThePlayersOnline_Once() {
        ServerInfo info = Full();
        ServerInfo.Current = info;
        (TestLoginSession test, LoginSession session) = Connect(ServerExtension.ServerInfo);
        test.World.Online = 30;
        test.World.Players = 37;
        test.TakeSent();
        var handler = new ExtensionHandler();

        handler.Handle(session, Ask(0));
        handler.Handle(session, Ask(0));

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent, Has.Count.EqualTo(1));
        Dictionary<byte, byte[]> fields = Fields(sent[0]);
        Assert.Multiple(() => {
            Assert.That(fields.Keys, Is.EqualTo(new byte[] { 1, 2, 3, 4, 5, 6 }));
            Assert.That(BitConverter.ToInt32(fields[1]), Is.EqualTo(37));
            Assert.That(BitConverter.ToInt32(fields[2]), Is.EqualTo(200));
            Assert.That(Encoding.UTF8.GetString(fields[3]), Is.EqualTo(info.Text));
            Assert.That(Encoding.UTF8.GetString(fields[4]), Is.EqualTo(Invite));
            Assert.That(Encoding.UTF8.GetString(fields[5]), Is.EqualTo(info.Website));
            Assert.That(fields[6], Is.EqualTo((byte[]) [.. info.PictureHash, .. BitConverter.GetBytes(info.Picture.Length)]));
            Assert.That(test.Errors, Is.Empty);
        });
        session.Dispose();
    }

    [Test]
    public void WhatTheServerDoesNotSay_IsLeftOut() {
        Dictionary<byte, byte[]> Told(string json, Action<TestLoginSession.LoginWorld>? world = null) {
            ServerInfo.Current = Info(json);
            (TestLoginSession test, LoginSession session) = Connect(ServerExtension.ServerInfo);
            test.World.Online = 30;
            world?.Invoke(test.World);
            test.TakeSent();
            new ExtensionHandler().Handle(session, Ask(0));
            Dictionary<byte, byte[]> fields = Fields(test.TakeSent().Single());
            new ExtensionHandler().Handle(session, Ask(1));
            Assert.That(test.TakeSent(), Is.Empty, "no picture");
            session.Dispose();
            return fields;
        }

        Assert.Multiple(() => {
            Assert.That(BitConverter.ToInt32(Told("{}")[1]), Is.EqualTo(30), "a World that does not count everyone");
            Assert.That(Told("""{"players": false, "most": 9}"""), Is.Empty);
            Assert.That(Told("""{"text": "a"}""", world => world.ChannelsError = new RpcException(new Status(StatusCode.Unavailable, ""))).Keys, Is.EqualTo(new byte[] { 3 }));
        });
    }

    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);

    private static IEnumerable<TestCaseData> RatesTold() {
        var raised = new RateSet(200, 150, 300, 100);
        var weekend = new RateEvent(raised, Now.AddHours(-1), Now.AddSeconds(90));
        static TestCaseData Case(string name, RatePlan? plan, RateSet? told, int? left, string json = "{}") =>
            new TestCaseData(plan, told, left, json).SetArgDisplayNames(name);
        yield return Case("never set", null, null, null);
        yield return Case("all at 1x", RatePlan.One, null, null);
        yield return Case("lasting", new RatePlan(raised, null), raised, null);
        yield return Case("an event that runs", new RatePlan(RateSet.One, weekend), raised, 90);
        yield return Case("an event still to come", new RatePlan(RateSet.One, weekend with { Start = Now.AddSeconds(1) }), null, null);
        yield return Case("an event that is over", new RatePlan(RateSet.One, weekend with { End = Now }), null, null);
        yield return Case("1x during an event", new RatePlan(raised, new RateEvent(RateSet.One, Now, Now.AddDays(1))), null, null);
        yield return Case("players hidden", new RatePlan(raised, null), raised, null, """{"players": false}""");
        yield return Case("rates hidden", new RatePlan(raised, null), null, null, """{"rates": false}""");
    }

    // Fields 7 and 8 stand behind what a client knew before them, which stays as it was, byte by byte.
    [TestCaseSource(nameof(RatesTold))]
    public void TheRates_AreToldWhileTheyAreNot1x(RatePlan? plan, RateSet? told, int? left, string json) {
        byte[] Answer(RatesState? state) {
            ServerInfo.Current = Info(json);
            (TestLoginSession test, LoginSession session) = Connect(ServerExtension.ServerInfo);
            test.World.Players = 37;
            test.World.Rates = state;
            test.TakeSent();
            new ExtensionHandler().Handle(session, Ask(0));
            session.Dispose();
            return test.TakeSent().Single();
        }
        byte[] before = Answer(null), answer = Answer(plan == null ? null : RatesWire.State(plan, Now));

        byte[] rates = told is { } set ? [7, 16, 0, .. new[] { set.KillExp, set.QuestExp, set.Meso, set.Drop }.SelectMany(BitConverter.GetBytes)] : [];
        byte[] running = left is { } seconds ? [8, 4, 0, .. BitConverter.GetBytes(seconds)] : [];
        var count = (byte) (before[5] + (rates.Length > 0 ? 1 : 0) + (running.Length > 0 ? 1 : 0));
        Assert.That(answer, Is.EqualTo((byte[]) [.. before[..5], count, .. before[6..], .. rates, .. running]));
    }

    [TestCase(1)]
    [TestCase(ExtensionPacket.PicturePiece - 100)]
    [TestCase(100_000)]
    public void ThePicture_ComesInPieces_Once(int size) {
        byte[] picture = Png(size: size);
        ServerInfo.Current = Full(picture);
        (TestLoginSession test, LoginSession session) = Connect(ServerExtension.ServerInfo);
        test.TakeSent();
        var handler = new ExtensionHandler();

        handler.Handle(session, Ask(1));
        List<byte[]> sent = test.TakeSent();
        handler.Handle(session, Ask(1));

        Assert.That(test.TakeSent(), Is.Empty);
        var read = new List<byte>();
        foreach (byte[] packet in sent) {
            var reader = new ByteReader(packet, 0);
            Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.Extension));
            Assert.That(reader.ReadByte(), Is.EqualTo(16));
            Assert.That(reader.ReadByte(), Is.EqualTo(1));
            Assert.That(reader.ReadInt(), Is.EqualTo(read.Count));
            int count = reader.Read<ushort>();
            Assert.That(count, Is.InRange(1, ExtensionPacket.PicturePiece));
            read.AddRange(reader.ReadBytes(count));
            Assert.That(reader.Available, Is.Zero);
        }
        Assert.That(read, Is.EqualTo(picture));
        session.Dispose();
    }

    [Test]
    public void AnAskOfAnotherShape_GetsNothing() {
        ServerInfo.Current = Full();
        (TestLoginSession test, LoginSession session) = Connect(ServerExtension.ServerInfo);
        test.TakeSent();

        foreach (byte[] rest in new byte[][] { [], [2], [255], [0, 0], [1, 0, 0, 0, 0] }) {
            Assert.DoesNotThrow(() => new ExtensionHandler().Handle(session, Ask(rest)));
            Assert.That(test.TakeSent(), Is.Empty);
        }
        session.Dispose();
    }

    // Many askers at once are one question to the World, and one address gets so many answers in a minute.
    [TestCase(0, ExtensionHandler.InfoLimit)]
    [TestCase(1, ExtensionHandler.PictureLimit)]
    public void Askers_ShareTheWorldsAnswer_AndHaveALimit(byte kind, int limit) {
        ServerInfo.Current = Full();
        var handler = new ExtensionHandler();
        int asked = 0;
        bool Answered(string address) {
            (TestLoginSession test, LoginSession session) = Connect(ServerExtension.ServerInfo);
            TestLoginSession.SetField(session, "name", address);
            test.TakeSent();
            handler.Handle(session, Ask(kind));
            asked += test.World.ChannelsAsked;
            bool answered = test.TakeSent().Count > 0;
            session.Dispose();
            return answered;
        }

        for (int i = 0; i < limit; i++) {
            Assert.That(Answered($"203.0.113.5:{1000 + i}"), Is.True);
        }
        Assert.Multiple(() => {
            Assert.That(Answered("203.0.113.5:9"), Is.False);
            Assert.That(Answered("203.0.113.6:9"), Is.True, "another address");
            Assert.That(asked, Is.EqualTo(kind == 0 ? 1 : 0));
        });
    }
}
