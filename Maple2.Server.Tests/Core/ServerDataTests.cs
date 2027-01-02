using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Global.Service;
using Maple2.Server.Login.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Login;
using Maple2.Server.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using GameExtensionHandler = Maple2.Server.Game.PacketHandlers.ExtensionHandler;
using GameVersionHandler = Maple2.Server.Game.PacketHandlers.ResponseVersionHandler;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;
using LoginExtensionHandler = Maple2.Server.Login.PacketHandlers.ExtensionHandler;

namespace Maple2.Server.Tests.Core;

using File = System.IO.File; // in here, before the namespace Maple2.File

// The server's own data: which folder can be offered, who gets the offer, who is refused without the pack, and what the web
// server gives out of the folder.
[NonParallelizable] // the pack is process wide
public class ServerDataTests {
    private static readonly Uri Web = new("http://203.0.113.9:4000");
    private static readonly byte[] First = Encoding.ASCII.GetBytes("the first file");
    private static readonly byte[] Second = Encoding.ASCII.GetBytes("and the second");

    private string folder = "";

    [SetUp]
    public void SetUp() => folder = Directory.CreateTempSubdirectory("server-data-").FullName;

    [TearDown]
    public void TearDown() {
        ServerData.Current = null;
        Target.ServerExtensions = true;
        Directory.Delete(folder, true);
    }

    private static string Name(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string FileRow(byte[] bytes, long? size = null) => $$"""{"path":"Model/a.nif","size":{{size ?? bytes.Length}},"sha256":"{{Name(bytes)}}"}""";

    private static string ListText(string name = "More maps", bool needed = true, string format = "1", string data = """{"region":"KMS","version":2525}""", string? files = null) =>
        $$"""{"format":{{format}},"id":"more","name":"{{name}}","revision":3,"base":{{data}},"needed":{{(needed ? "true" : "false")}},"requires":[],"files":[{{files ?? FileRow(First) + "," + FileRow(Second)}}],"assets":[]}""";

    private byte[] Build(string list, bool mark = false) {
        byte[] bytes = [.. mark ? Encoding.UTF8.Preamble : [], .. Encoding.UTF8.GetBytes(list)];
        File.WriteAllBytes(Path.Combine(folder, "list.json"), bytes);
        Directory.CreateDirectory(Path.Combine(folder, "files"));
        foreach (byte[] file in new[] { First, Second }) {
            File.WriteAllBytes(Path.Combine(folder, "files", Name(file)), file);
        }
        return bytes;
    }

    private ServerData Pack(bool needed = true, string? url = "https://data.example.test/pack", string? onWeb = null) {
        Build(ListText(needed: needed));
        ServerData? data = ServerData.Read(folder, url, onWeb, Web, false, out string? problem);
        Assert.That(problem, Is.Null);
        return data!;
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("  ")]
    public void WithoutAFolder_NothingIsOffered(string? none) {
        ServerData? data = ServerData.Read(none, "https://data.example.test", "true", Web, false, out string? problem);

        Assert.That(data, Is.Null);
        Assert.That(problem, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TheOffer_IsWhatTheListSays(bool mark) {
        byte[] list = Build(ListText(files: $"{FileRow(First)},{FileRow(Second)},{FileRow(First)}"), mark);

        ServerData data = ServerData.Read(folder, " https://data.example.test/pack ", "", Web, false, out string? problem)!;

        Assert.That(problem, Is.Null);
        Assert.Multiple(() => {
            Assert.That(data.Hash, Is.EqualTo(SHA256.HashData(list)), "the bytes as they are");
            Assert.That(data.Name, Is.EqualTo("More maps"));
            Assert.That(data.Address, Is.EqualTo("https://data.example.test/pack"));
            Assert.That(data.Needed, Is.True);
            Assert.That(data.Size, Is.EqualTo(First.Length + Second.Length), "a file named twice counts once");
            Assert.That(data.Served, Is.False);
            Assert.That(data.Is(SHA256.HashData(list)), Is.True);
            Assert.That(data.Is(new byte[32]), Is.False);
            Assert.That(data.Is(null), Is.False);
        });
    }

    private static string WithArchives(string rows) => ListText().Replace("\"assets\":[]", $"\"assets\":[],\"archives\":[{rows}]");
    private static string Part(byte[] bytes, long? size = null) => $$"""{"size":{{size ?? bytes.Length}},"sha256":"{{Name(bytes)}}"}""";

    // The client compares the offer's size with the list's: without these it would take the list for a larger one than was offered.
    [Test]
    public void WholeArchives_CountInTheOffer_AndAreGivenOut() {
        byte[] third = Encoding.ASCII.GetBytes("a whole archive"), index = Encoding.ASCII.GetBytes("its index"), sound = Encoding.ASCII.GetBytes("a sound bank");
        Build(WithArchives($$"""{"path":"Resource/Image","data":{{Part(third)}},"index":{{Part(index)}},"optional":true},{"path":"Sound/a.fsb","file":{{Part(sound)}}},{"path":"Xml","data":{{Part(First)}},"index":{{Part(index)}}}"""));
        foreach (byte[] file in new[] { third, index }) {
            File.WriteAllBytes(Path.Combine(folder, "files", Name(file)), file);
        }
        Assert.That(ServerData.Read(folder, null, "true", Web, false, out string? problem), Is.Null);
        Assert.That(problem, Does.Contain(Name(sound)), "missing in the folder");
        File.WriteAllBytes(Path.Combine(folder, "files", Name(sound)), sound);

        ServerData data = ServerData.Read(folder, null, "true", Web, false, out problem)!;
        Assert.That(problem, Is.Null);
        Assert.That(data.Size, Is.EqualTo(First.Length + Second.Length + third.Length + index.Length + sound.Length), "each once");
        ServerData.Current = data;
        var web = new ServerDataController();
        foreach (byte[] file in new[] { third, index, sound }) {
            Assert.That(Body(web.Get(Name(file))), Is.EqualTo(file));
        }
        Assert.That(((FileStreamHttpResult) web.Get(Name(sound))).EnableRangeProcessing, Is.True, "a client goes on after a broken line");
    }

    [Test]
    public void TheWebServersAddress_IsTaken_WhenItGivesThePackOut() {
        Assert.Multiple(() => {
            Assert.That(Pack(url: null, onWeb: "true").Address, Is.EqualTo("http://203.0.113.9:4000/server-data"));
            Assert.That(Pack(url: "https://maple.example.test/server-data", onWeb: "true").Address, Is.EqualTo("https://maple.example.test/server-data"));
            Assert.That(Pack(onWeb: "true").Served, Is.True);
        });
    }

    [Test]
    public void AGlobalServer_TakesAGlobalPack() {
        Build(ListText(data: """{"region":"GMS2","version":12}"""));

        Assert.That(ServerData.Read(folder, null, "true", Web, true, out _), Is.Not.Null);
        Assert.That(ServerData.Read(folder, null, "true", Web, false, out string? problem), Is.Null);
        Assert.That(problem, Does.Contain("GMS2 12"));
    }

    [TestCase(null, null, "DATA_PACK_URL")]
    [TestCase(null, "false", "DATA_PACK_URL")]
    [TestCase(null, "yes", "DATA_PACK_WEB")]
    [TestCase("data.example.test/pack", null, "DATA_PACK_URL")]
    [TestCase("ftp://data.example.test/pack", null, "DATA_PACK_URL")]
    [TestCase("https://user:word@data.example.test/pack", null, "DATA_PACK_URL")]
    [TestCase("https://data.example.test/pack?a=1", null, "DATA_PACK_URL")]
    [TestCase("https://data.example.test/pack#a", null, "DATA_PACK_URL")]
    public void AnAddressTheClientDoesNotTake_IsAProblem(string? url, string? onWeb, string named) {
        Build(ListText());

        Assert.That(ServerData.Read(folder, url, onWeb, Web, false, out string? problem), Is.Null);
        Assert.That(problem, Does.Contain(named));
    }

    private static IEnumerable<TestCaseData> BadLists() {
        yield return new TestCaseData("").SetArgDisplayNames("empty");
        yield return new TestCaseData("[]").SetArgDisplayNames("no object");
        yield return new TestCaseData("{}").SetArgDisplayNames("no fields");
        yield return new TestCaseData(ListText(format: "2")).SetArgDisplayNames("another format");
        yield return new TestCaseData(ListText(name: " ")).SetArgDisplayNames("no name");
        yield return new TestCaseData(ListText(name: new string('a', 101))).SetArgDisplayNames("long name");
        yield return new TestCaseData(ListText(name: "a\\nb")).SetArgDisplayNames("line break in the name");
        yield return new TestCaseData(ListText(name: "a\\u202Eb")).SetArgDisplayNames("turned name");
        yield return new TestCaseData(ListText(data: """{"region":"KMS","version":2524}""")).SetArgDisplayNames("another version");
        yield return new TestCaseData(ListText(files: FileRow(First, 0))).SetArgDisplayNames("no size");
        yield return new TestCaseData(ListText(files: FileRow(First) + "," + FileRow(First, 3))).SetArgDisplayNames("two sizes");
        yield return new TestCaseData(ListText(files: FileRow(First).Replace(Name(First), "../../list.json"))).SetArgDisplayNames("a path as hash");
        yield return new TestCaseData(ListText(files: FileRow(First).Replace(Name(First), Name(First).ToUpperInvariant()))).SetArgDisplayNames("capitals");
        yield return new TestCaseData(ListText(files: FileRow(First, long.MaxValue) + "," + FileRow(Second, long.MaxValue))).SetArgDisplayNames("sizes past the end");
        yield return new TestCaseData(WithArchives("1")).SetArgDisplayNames("an archive that is a number");
        yield return new TestCaseData(WithArchives($$"""{"path":"Xml","data":{{Part(First)}}}""")).SetArgDisplayNames("an archive without its index");
        yield return new TestCaseData(WithArchives($$"""{"path":"Xml","data":{{Part(First, 3)}},"index":{{Part(Second)}}}""")).SetArgDisplayNames("an archive with two sizes");
        yield return new TestCaseData(ListText().Replace("\"needed\":true", "\"needed\":1")).SetArgDisplayNames("needed is a number");
    }

    // The numbers of the client's ServerPackRules: it would refuse such a pack after the player has said yes.
    private static IEnumerable<TestCaseData> TooMuch() {
        const int most = 64 << 20;
        static string Rows(int count, long size) => string.Join(',', Enumerable.Range(0, count).Select(i => $$"""{"path":"Model/{{i}}.nif","size":{{size}},"sha256":"{{i:x64}}"}"""));
        static string Archives(int count, long data, long index) => "],\"archives\":[" + string.Join(',', Enumerable.Range(0, count).Select(i =>
            $$$"""{"path":"Resource/{{{i}}}","data":{"size":{{{data}}},"sha256":"{{{2 * i:x64}}}"},"index":{"size":{{{index}}},"sha256":"{{{2 * i + 1:x64}}}"}}"""));
        yield return new TestCaseData(Archives(1000, 1, 1), Archives(1001, 1, 1)).SetArgDisplayNames("whole archives");
        yield return new TestCaseData(Archives(1, 16L << 30, 1), Archives(1, (16L << 30) + 1, 1)).SetArgDisplayNames("one archive");
        yield return new TestCaseData(Archives(1, 1, 32 << 20), Archives(1, 1, (32 << 20) + 1)).SetArgDisplayNames("one index");
        yield return new TestCaseData(Archives(3, 16L << 30, 1), Archives(4, 16L << 30, 1)).SetArgDisplayNames("all archives");
        yield return new TestCaseData(Rows(20_000, 1), Rows(20_001, 1)).SetArgDisplayNames("files");
        yield return new TestCaseData(Rows(1, most), Rows(1, most + 1)).SetArgDisplayNames("one file");
        yield return new TestCaseData(Rows(16, most), Rows(16, most) + "," + Rows(1, most)).SetArgDisplayNames("all files, one of them named twice");
    }

    [TestCaseSource(nameof(TooMuch))]
    public void APackLargerThanTheClientTakes_IsAProblem(string fits, string tooMuch) {
        Build(ListText(files: fits));
        Assert.That(ServerData.Read(folder, "https://data.example.test/pack", null, Web, false, out string? problem), Is.Not.Null, problem);

        Build(ListText(files: tooMuch));
        Assert.That(ServerData.Read(folder, "https://data.example.test/pack", null, Web, false, out problem), Is.Null);
        Assert.That(problem, Does.StartWith("DATA_PACK: ").And.Contain("at most"));
    }

    [TestCaseSource(nameof(BadLists))]
    public void AListTheClientWouldNotTake_IsAProblem(string list) {
        Build(list);

        Assert.That(ServerData.Read(folder, "https://data.example.test/pack", null, Web, false, out string? problem), Is.Null);
        Assert.That(problem, Does.StartWith("DATA_PACK: "));
        Assert.That(problem, Does.Not.Contain("\n"));
    }

    [Test]
    public void AFolderWithoutAList_IsAProblem() {
        Assert.That(ServerData.Read(folder, "https://data.example.test/pack", null, Web, false, out string? problem), Is.Null);
        Assert.That(problem, Does.StartWith("DATA_PACK: "));
        Assert.That(ServerData.Read(Path.Combine(folder, "none"), "https://data.example.test/pack", null, Web, false, out problem), Is.Null);
        Assert.That(problem, Does.StartWith("DATA_PACK: "));
    }

    // The files may lie on another machine; this one needs them only to give them out itself.
    [TestCase(true)]
    [TestCase(false)]
    public void MissingFiles_AreAProblem_WhereTheWebServerGivesThemOut(bool gone) {
        Build(ListText());
        string file = Path.Combine(folder, "files", Name(Second));
        if (gone) {
            File.Delete(file);
        } else {
            File.WriteAllBytes(file, First[..3]);
        }

        Assert.That(ServerData.Read(folder, "https://data.example.test/pack", null, Web, false, out _), Is.Not.Null);
        Assert.That(ServerData.Read(folder, "https://data.example.test/pack", "true", Web, false, out string? problem), Is.Null);
        Assert.That(problem, Does.Contain(Name(Second)));
    }

    // Every client gets the hello. The original one reads its first 19 bytes; the offer's bit is behind them, and nothing else moves.
    [Test]
    public void TheHello_ChangesInOneBit_OnlyWithAPack() {
        LoginSession login = new TestLoginSession().Start();
        GameSession game = new TestGameSession().Start();
        byte[] loginOff = login.WriteHello().ToArray(), gameOff = game.WriteHello().ToArray();
        ServerData.Current = Pack();
        byte[] loginOn = login.WriteHello().ToArray(), gameOn = new TestGameSession().Start().WriteHello().ToArray();

        foreach ((byte[] off, byte[] on) in new[] { (loginOff, loginOn), (gameOff, gameOn) }) {
            int at = 19 + 8 + (int) ServerExtension.ServerData / 8;
            Assert.That(on, Has.Length.EqualTo(off.Length));
            Assert.That(Enumerable.Range(0, on.Length).Where(i => on[i] != off[i]), Is.EqualTo(new[] { at }));
            Assert.That(on[at] ^ off[at], Is.EqualTo(1 << (int) ServerExtension.ServerData % 8));
        }
        Target.ServerExtensions = false;
        Assert.That(login.WriteHello().ToArray(), Has.Length.EqualTo(19), "no extension, no offer");
    }

    private static ByteReader VersionAnswer(ServerExtension[] asked) => TestGameSession.Packet(writer => {
        writer.WriteInt((int) Session.VERSION);
        writer.WriteShort(47);
        writer.WriteShort(0);
        if (asked.Length > 0) {
            ExtensionBlock.Write(writer, ExtensionSet.Of(asked));
        }
    });

    private static List<string> LoginAfterVersion(params ServerExtension[] asked) {
        var test = new TestLoginSession();
        LoginSession session = test.Start(init: false);
        session.WriteHello();
        test.TakeSent();
        new ResponseVersionHandler().Handle(session, VersionAnswer(asked));
        List<string> sent = test.TakeSent().Select(Convert.ToHexString).ToList();
        session.Dispose();
        return sent;
    }

    private static List<string> GameAfterVersion(params ServerExtension[] asked) {
        var test = new TestGameSession();
        GameSession session = test.Start();
        session.WriteHello();
        var sent = new List<string>();
        test.OnSend = packet => sent.Add(Convert.ToHexString(packet));
        new GameVersionHandler().Handle(session, VersionAnswer(asked));
        return sent;
    }

    [Test]
    public void TheOffer_GoesOutBeforeTheLogin_ToAClientThatAskedForIt() {
        ServerData data = Pack();
        ServerData.Current = data;
        byte[] packet = ExtensionPacket.ServerData(data).ToArray();
        string offer = Convert.ToHexString(packet);
        string login = Convert.ToHexString(RequestPacket.Login().ToArray());
        string key = Convert.ToHexString(RequestPacket.Key().ToArray());

        Assert.Multiple(() => {
            Assert.That(LoginAfterVersion(ServerExtension.ServerData), Is.EqualTo(new[] { offer, login }));
            Assert.That(GameAfterVersion(ServerExtension.ServerData), Is.EqualTo(new[] { offer, key }));
            // The original client, and one of ours from before.
            Assert.That(LoginAfterVersion(), Is.EqualTo(new[] { login }));
            Assert.That(LoginAfterVersion(ServerExtension.ChannelLoad), Is.EqualTo(new[] { login }));
            Assert.That(GameAfterVersion(), Is.EqualTo(new[] { key }));
        });
        var reader = new ByteReader(packet, 0);
        Assert.Multiple(() => {
            Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.Extension));
            Assert.That(reader.ReadByte(), Is.EqualTo(11));
            Assert.That(reader.ReadByte(), Is.Zero);
            Assert.That(reader.ReadBytes(32), Is.EqualTo(data.Hash));
            Assert.That(reader.ReadByte(), Is.EqualTo(1));
            Assert.That(reader.ReadLong(), Is.EqualTo(data.Size));
            Assert.That(reader.ReadUnicodeString(), Is.EqualTo(data.Name));
            Assert.That(reader.ReadUnicodeString(), Is.EqualTo(data.Address));
            Assert.That(reader.Available, Is.Zero);
        });
    }

    [Test]
    public void WithoutAPack_AClientThatKnowsIt_GetsNothing() {
        Assert.That(LoginAfterVersion(ServerExtension.ServerData), Is.EqualTo(new[] { Convert.ToHexString(RequestPacket.Login().ToArray()) }));
        Assert.That(GameAfterVersion(ServerExtension.ServerData), Is.EqualTo(new[] { Convert.ToHexString(RequestPacket.Key().ToArray()) }));
    }

    private sealed class FakeGlobal : GlobalClient {
        public int Logins;

        public override LoginResponse Login(LoginRequest request, CallOptions options) {
            Logins++;
            return new LoginResponse { Code = LoginResponse.Types.Code.Ok, AccountId = 7 };
        }
    }

    private static ByteReader Laid(byte[] hash, byte kind = 1) => TestGameSession.Packet(writer => {
        writer.WriteByte((byte) ExtensionCommand.ServerData);
        writer.WriteByte(kind);
        writer.WriteBytes(hash);
    });

    // A client that says which pack it runs with and logs in by name, or comes back from a game server with its key.
    private static bool GetsIn(bool key, byte[]? laid, params ServerExtension[] asked) {
        var test = new TestLoginSession();
        LoginSession session = test.Start(init: false);
        TestLoginSession.SetField(session, "name", "127.0.0.1:1");
        session.WriteHello();
        new ResponseVersionHandler().Handle(session, VersionAnswer(asked));
        if (laid != null) {
            new LoginExtensionHandler().Handle(session, Laid(laid));
        }
        var global = new FakeGlobal();
        if (key) {
            new ResponseKeyHandler { World = test.World }.Handle(session, TestGameSession.Packet(writer => {
                writer.WriteLong(7);
                writer.WriteLong(1);
                writer.WriteBytes(new byte[16]);
            }));
        } else {
            new LoginHandler { Global = global, World = test.World }.Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(2);
                writer.WriteUnicodeString("user");
                writer.WriteUnicodeString("pass");
                writer.WriteShort(0);
                writer.WriteBytes(new byte[16]);
                writer.WriteInt(0);
                writer.WriteInt(0);
                writer.WriteString("");
            }));
        }
        bool asks = global.Logins + test.World.Arrivals.Count > 0;
        Assert.That(session.AccountId != 0, Is.EqualTo(asks));
        session.Dispose();
        return asks;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ANeededPack_HoldsOnlyAClientThatAskedForIt(bool key) {
        ServerData data = Pack();
        ServerData.Current = data;
        byte[] other = [.. data.Hash];
        other[31] ^= 1;

        Assert.Multiple(() => {
            Assert.That(GetsIn(key, data.Hash, ServerExtension.ServerData), Is.True, "with the pack");
            Assert.That(GetsIn(key, other, ServerExtension.ServerData), Is.False, "with another");
            Assert.That(GetsIn(key, new byte[32], ServerExtension.ServerData), Is.False, "with none");
            Assert.That(GetsIn(key, null, ServerExtension.ServerData), Is.False, "without a word");
            Assert.That(GetsIn(key, null), Is.True, "the original client");
            Assert.That(GetsIn(key, null, ServerExtension.ChannelLoad), Is.True, "a client from before");
            Assert.That(GetsIn(key, other), Is.True, "no extension, no answer");
        });
        ServerData.Current = Pack(needed: false);
        Assert.That(GetsIn(key, new byte[32], ServerExtension.ServerData), Is.True, "a pack nobody needs");
        ServerData.Current = null;
        Assert.That(GetsIn(key, null, ServerExtension.ServerData), Is.True, "no pack");
    }

    [Test]
    public void AnAnswerOfAnotherShape_IsNoAnswer() {
        ServerData.Current = Pack();
        LoginSession session = new TestLoginSession().Start(init: false);
        session.WriteHello();
        new ResponseVersionHandler().Handle(session, VersionAnswer([ServerExtension.ServerData]));

        foreach (ByteReader packet in new[] { Laid(ServerData.Current.Hash, 0), Laid(ServerData.Current.Hash[..31]), Laid([.. ServerData.Current.Hash, 0]) }) {
            Assert.DoesNotThrow(() => new LoginExtensionHandler().Handle(session, packet));
            Assert.That(session.DataLaid, Is.Null);
        }
        session.Dispose();
    }

    // The client sends its answer to a game server as well, before its key. It is dropped there, and no line says so.
    [Test]
    public void AGameServer_DropsTheAnswerWithoutALine() {
        ServerData.Current = Pack();
        var router = new PacketRouter<GameSession>(new PacketHandler<GameSession>[] { new GameExtensionHandler() });
        bool Logs(params ServerExtension[] asked) {
            GameSession session = PreLoginPacketTests.NotLoggedIn(new TestGameSession());
            session.WriteHello();
            new GameVersionHandler().Handle(session, VersionAnswer(asked));
            router.OnPacket(session, TestGameSession.Packet(writer => {
                writer.WriteShort((short) RecvOp.Extension);
                writer.WriteByte((byte) ExtensionCommand.ServerData);
                writer.WriteByte(1);
                writer.WriteBytes(new byte[32]);
            }));
            return !session.UnhandledOps.ShouldLog(RecvOp.Extension);
        }

        Assert.That(Logs(ServerExtension.ServerData), Is.False);
        Assert.That(Logs(), Is.True, "from a client that did not agree");
    }

    private static byte[]? Body(IResult result) {
        switch (result) {
            case FileContentHttpResult bytes:
                return bytes.FileContents.ToArray();
            case FileStreamHttpResult file:
                using (file.FileStream) {
                    var copy = new MemoryStream();
                    file.FileStream.CopyTo(copy);
                    return copy.ToArray();
                }
            default:
                Assert.That(result, Is.InstanceOf<NotFound>());
                return null;
        }
    }

    [Test]
    public void TheWebServer_GivesOutWhatTheListNames() {
        var web = new ServerDataController();
        Assert.That(Body(web.List()), Is.Null, "no pack");
        ServerData.Current = Pack();
        Assert.That(Body(web.List()), Is.Null, "it lies elsewhere");
        Assert.That(Body(web.Get(Name(First))), Is.Null);

        ServerData.Current = Pack(onWeb: "true");
        File.WriteAllText(Path.Combine(folder, "files", "note"), "not in the list");
        Assert.Multiple(() => {
            Assert.That(SHA256.HashData(Body(web.List())!), Is.EqualTo(ServerData.Current!.Hash));
            Assert.That(Body(web.Get(Name(First))), Is.EqualTo(First));
            Assert.That(Body(web.Get(Name(Second))), Is.EqualTo(Second));
            foreach (string name in new[] { "note", "..", "../list.json", "..\\list.json", "", Name(First).ToUpperInvariant(), Name([1]) }) {
                Assert.That(Body(web.Get(name)), Is.Null, name);
            }
        });
    }

    // An owner who copies a new build over the folder changes nothing for the players until the restart.
    [Test]
    public void TheFolder_MayChange_WhileTheServerRuns() {
        ServerData data = Pack(onWeb: "true");
        ServerData.Current = data;
        byte[] list = data.List.ToArray();
        File.WriteAllText(Path.Combine(folder, "list.json"), ListText(name: "Another"));
        File.WriteAllBytes(Path.Combine(folder, "files", Name(Second)), First[..3]);
        File.Delete(Path.Combine(folder, "files", Name(First)));
        var web = new ServerDataController();

        Assert.Multiple(() => {
            Assert.That(Body(web.List()), Is.EqualTo(list));
            Assert.That(Body(web.Get(Name(First))), Is.Null);
            Assert.That(Body(web.Get(Name(Second))), Is.Null, "another size");
            Assert.That(ServerData.Current!.Name, Is.EqualTo("More maps"));
        });
    }
}
