using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.ServerBlocks;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Core;

namespace Maple2.Server.Tests.Game;

// The whole way of the blocks: a client's bytes in, the server's bytes out; and that nobody else's bytes change.
[NonParallelizable]
public class ServerBlockSessionTests {
    private static readonly ExtensionSet Agreed = ExtensionSet.Of(ServerExtension.ServerBlocks);
    private readonly List<ServerBlockPress> pressed = [];
    private ServerBlockPanel? panel;

    [SetUp]
    public void SetUp() {
        pressed.Clear();
        panel = null;
    }

    private void Feature(GameSession session, ServerBlockManager blocks) {
        blocks.Word("boss", new JsonObject { ["hp"] = 5 });
        panel = blocks.Show(new JsonObject {
            ["where"] = "hud", ["parts"] = new JsonArray(new JsonObject { ["part"] = "text", ["id"] = "line", ["text"] = "Hi",
                ["buttons"] = new JsonArray(new JsonObject { ["id"] = "use", ["text"] = "Use" }) }),
        }, pressed: pressed.Add);
        blocks.Entered += () => blocks.Put(1, new JsonObject { ["show"] = new JsonArray("world"), ["at"] = new JsonArray(1, 2, 3) });
    }

    private void With(Action run) {
        ServerBlockFeatures.Register(Feature);
        try {
            run();
        } finally {
            ServerBlockFeatures.Unregister(Feature);
        }
        Assert.That(ServerBlockFeatures.Any, Is.False);
    }

    private static TestGameSession Live(ExtensionSet agreed) {
        var test = new TestGameSession();
        test.Start();
        typeof(Session).GetProperty(nameof(Session.Extensions))!.SetValue(test.Session, agreed);
        test.Session.State = SessionState.Connected;
        test.TakeSent();
        return test;
    }

    private static ByteReader Extension(params byte[] request) => TestGameSession.Packet(writer => {
        writer.WriteByte((byte) ExtensionCommand.ServerBlocks);
        writer.WriteBytes(request);
    });

    private static byte[] Hello(int version = 1) => ServerBlockPacketTests.Hello(knows: [(0, "text", version), (1, "hud", 1), (1, "mark.world", 1), (3, "boss", 1)]);

    private static void Start(TestGameSession test) => typeof(GameSession).GetMethod("StartBlocks", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(test.Session, null);

    private static byte[] Kinds(IEnumerable<byte[]> sent) =>
        sent.Where(packet => TestGameSession.Op(packet) == SendOp.Extension && packet[2] == (byte) ExtensionCommand.ServerBlocks).Select(packet => packet[3]).ToArray();

    private static void Receive(TestGameSession test, params byte[] request) {
        var queue = new List<(FieldPacketHandler handler, GameSession session, ByteReader reader)>();
        typeof(FieldManager).GetField("queuedPackets", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Session.Field, queue);
        // False as well for a client without the extension: then the handler itself drops it.
        new ExtensionHandler().TryHandleDeferred(test.Session, Extension(request));
        foreach ((FieldPacketHandler handler, GameSession sender, ByteReader reader) in queue) {
            handler.Handle(sender, reader);
        }
    }

    [Test]
    public void TheOffer_GoesOutOnlyWhileAFeatureIsThere() {
        GameSession off = new TestGameSession().Start();
        byte[] helloOff = off.WriteHello().ToArray();
        With(() => {
            GameSession on = new TestGameSession().Start();
            byte[] helloOn = on.WriteHello().ToArray();
            Assert.Multiple(() => {
                Assert.That(off.ExtensionsOffered.Has(ServerExtension.ServerBlocks), Is.False);
                Assert.That(on.ExtensionsOffered, Is.EqualTo(off.ExtensionsOffered.Union(Agreed)));
                // The original client reads the first 19 bytes of the hello.
                Assert.That(helloOn.Take(19), Is.EqualTo(helloOff.Take(19)));
                Assert.That(Enumerable.Range(0, helloOn.Length).Where(i => helloOn[i] != helloOff[i]), Is.EqualTo(new[] { 19 + 8 + (int) ServerExtension.ServerBlocks / 8 }));
            });
        });
    }

    [Test]
    public void TheHello_IsTakenOnce_BeforeTheLogin_AndOnlyWhenAgreed() {
        GameSession unknown = Live(ExtensionSet.Implemented).Session, test = Live(Agreed).Session, late = Live(Agreed).Session;
        byte[] tooLong = [.. Hello(), .. new byte[ServerBlockLimits.Hello]];
        Assert.Multiple(() => {
            Assert.That(unknown.TakesEarly(RecvOp.Extension, Extension(Hello())), Is.False);
            Assert.That(test.TakesEarly(RecvOp.UserChat, Extension(Hello())), Is.False);
            Assert.That(test.TakesEarly(RecvOp.Extension, Extension(ServerBlockPacketTests.Press(1, 1, "a", "", "b"))), Is.False);
            Assert.That(test.TakesEarly(RecvOp.Extension, Extension()), Is.False);
            Assert.That(test.TakesEarly(RecvOp.Extension, Extension(Hello())), Is.True);
            Assert.That(test.TakesEarly(RecvOp.Extension, Extension(Hello())), Is.False, "once a connection");
            Assert.That(late.TakesEarly(RecvOp.Extension, Extension(tooLong)), Is.True, "read, and nothing");
        });
    }

    [Test]
    public void AClientThatSaidHello_GetsTheWordsBeforeTheField_AndTheMarksInIt() => With(() => {
        TestGameSession test = Live(Agreed);
        test.Session.TakesEarly(RecvOp.Extension, Extension(Hello()));
        Start(test);
        Assert.That(Kinds(test.TakeSent()), Is.EqualTo(new byte[] { 5, 1 }));

        test.EnterMap(TestGameSession.Map(2000023));
        test.TakeSent();
        test.Session.State = SessionState.ChangeMap;
        test.Session.UpdateBlocks();
        Assert.That(Kinds(test.TakeSent()), Is.Empty);
        Receive(test, ServerBlockPacketTests.Press(panel!.Number, 1, "line", "", "use"));
        Assert.That(pressed, Is.Empty, "no press while the field loads");

        test.Session.State = SessionState.Connected;
        test.Session.UpdateBlocks();
        Assert.That(Kinds(test.TakeSent()), Is.EqualTo(new byte[] { 4 }));
        Receive(test, ServerBlockPacketTests.Press(panel.Number, 1, "line", "", "use"));
        Receive(test, Hello());
        Assert.That(pressed, Has.Count.EqualTo(1));

        typeof(GameSession).GetMethod("OnResumed", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(test.Session, null);
        test.Session.UpdateBlocks();
        Assert.That(Kinds(test.TakeSent()), Is.Empty, "ten packets of marks a second at most");
        System.Threading.Thread.Sleep((int) ServerBlockLimits.MarksEveryMs + 20);
        test.Session.UpdateBlocks();
        Assert.That(Kinds(test.TakeSent()), Is.EqualTo(new byte[] { 4 }));
    });

    // A panel of the pack goes by its name only to a client that said it runs with the pack offered now.
    [TestCase(0, true)]
    [TestCase(1, false)]
    [TestCase(-1, false)]
    public void APanelOfThePack_IsNamedToAClientThatHasIt(int changed, bool named) {
        string folder = System.IO.Directory.CreateTempSubdirectory("server-blocks-").FullName;
        void Meter(GameSession session, ServerBlockManager blocks) =>
            blocks.ShowFromPack("meter", new JsonObject { ["where"] = "hud", ["parts"] = new JsonArray(new JsonObject { ["part"] = "text", ["text"] = "Hi" }) });
        ServerBlockFeatures.Register(Meter);
        try {
            byte[] file = [1, 2, 3];
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).ToLowerInvariant();
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(folder, "files"));
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(folder, "files", hash), file);
            System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "list.json"),
                $$"""{"format":1,"id":"more","name":"More","revision":1,"base":{"region":"KMS","version":2525},"needed":false,"requires":[],"files":[{"path":"Model/a.nif","size":3,"sha256":"{{hash}}"}],"assets":[]}""");
            ServerData.Current = ServerData.Read(folder, "https://data.example.test/pack", null, new Uri("http://203.0.113.9:4000"), false, out string? problem);
            Assert.That(problem, Is.Null);

            TestGameSession test = Live(ExtensionSet.Of(ServerExtension.ServerBlocks).Union(ExtensionSet.Of(ServerExtension.ServerData)));
            if (changed >= 0) {
                byte[] laid = [.. ServerData.Current!.Hash];
                laid[0] ^= (byte) changed;
                Assert.That(test.Session.TakesEarly(RecvOp.Extension, TestGameSession.Packet(writer => {
                    writer.WriteByte((byte) ExtensionCommand.ServerData);
                    writer.WriteByte(1);
                    writer.WriteBytes(laid);
                })), Is.True);
            }
            test.Session.TakesEarly(RecvOp.Extension, Extension(Hello()));
            Start(test);
            byte[] show = test.TakeSent().Single(packet => packet[2] == (byte) ExtensionCommand.ServerBlocks);
            Assert.That(show[13] == 2, Is.EqualTo(named), "2: a name of the pack, else a body, plain or packed");
        } finally {
            ServerBlockFeatures.Unregister(Meter);
            ServerData.Current = null;
            System.IO.Directory.Delete(folder, true);
        }
    }

    // Presses are counted by the server itself, windows and blocks together.
    [Test]
    public void MoreThanTenPressesASecond_AreDropped() => With(() => {
        TestGameSession test = Live(Agreed);
        test.Session.TakesEarly(RecvOp.Extension, Extension(Hello()));
        Start(test);
        test.EnterMap(TestGameSession.Map(2000023));
        long before = Environment.TickCount64;
        for (int i = 0; i < 200; i++) {
            Receive(test, ServerBlockPacketTests.Press(panel!.Number, 1, "line", "", "use"));
        }
        long allowed = GameSession.PressBurst + (Environment.TickCount64 - before) / GameSession.PressRefillMs + 1;
        Assert.That(pressed, Has.Count.InRange(GameSession.PressBurst, allowed));
        Assert.That(pressed, Has.Count.LessThan(200));
    });

    // Kinds of a later client, and the server's own sent back: nothing happens, and they take nothing from the presses.
    [Test]
    public void KindsThisServerDoesNotKnow_AreNothing() => With(() => {
        TestGameSession test = Live(Agreed);
        test.Session.TakesEarly(RecvOp.Extension, Extension(Hello()));
        Start(test);
        test.EnterMap(TestGameSession.Map(2000023));
        test.Session.UpdateBlocks();
        test.TakeSent();
        byte[] press = ServerBlockPacketTests.Press(panel!.Number, 1, "line", "", "use");
        foreach (byte kind in new byte[] { 1, 2, 3, 4, 5, 8, 9, 10, 99, 255 }) {
            byte[] asPress = [kind, .. press[1..]];
            Assert.That(ServerBlockRequest.Read(asPress), Is.Null);
            for (int i = 0; i < 20; i++) {
                Receive(test, asPress);
                Receive(test, kind);
                Receive(test, [kind, .. new byte[40_000]]);
            }
        }
        Assert.That((pressed.Count, test.TakeSent().Count(), test.Session.State), Is.EqualTo((0, 0, SessionState.Connected)));
        for (int i = 0; i < GameSession.PressBurst; i++) {
            Receive(test, press);
        }
        Assert.That(pressed, Has.Count.EqualTo(GameSession.PressBurst));
    });

    // Numbers are each connection's own: the number of a panel only another player has is nobody's here.
    [Test]
    public void AnotherPlayersPanel_TakesNoPress() {
        var heard = new List<(GameSession Of, uint Panel)>();
        GameSession? rich = null;
        void Two(GameSession session, ServerBlockManager blocks) {
            for (int i = 0; i < (session == rich ? 2 : 1); i++) {
                blocks.Show(new JsonObject {
                    ["where"] = "hud", ["parts"] = new JsonArray(new JsonObject { ["part"] = "text", ["id"] = "line", ["text"] = "Hi",
                        ["buttons"] = new JsonArray(new JsonObject { ["id"] = "use", ["text"] = "Use" }) }),
                }, pressed: press => heard.Add((session, press.Panel.Number)));
            }
        }
        ServerBlockFeatures.Register(Two);
        try {
            TestGameSession one = Live(Agreed), other = Live(Agreed);
            rich = one.Session;
            foreach (TestGameSession test in new[] { one, other }) {
                test.Session.TakesEarly(RecvOp.Extension, Extension(Hello()));
                Start(test);
                test.EnterMap(TestGameSession.Map(2000023));
                test.Session.UpdateBlocks();
            }
            Receive(one, ServerBlockPacketTests.Press(2, 1, "line", "", "use"));
            Receive(other, ServerBlockPacketTests.Press(2, 1, "line", "", "use"));
            Receive(other, ServerBlockPacketTests.Press(1, 1, "line", "", "use"));
            Assert.That(heard, Is.EqualTo(new[] { (one.Session, 2u), (other.Session, 1u) }));
        } finally {
            ServerBlockFeatures.Unregister(Two);
        }
    }

    // The same play with the original client, and with a client of ours that is older or does not know these blocks: on a
    // server with a feature it sends the same bytes as on a server without one.
    [Test]
    public void EverybodyElse_GetsTheSameBytes() {
        byte[][] Play(ExtensionSet agreed, byte[]? hello) {
            TestGameSession test = Live(agreed);
            if (hello != null) {
                test.Session.TakesEarly(RecvOp.Extension, Extension(hello));
            }
            Start(test);
            test.EnterMap(TestGameSession.Map(2000023));
            for (int i = 0; i < 3; i++) {
                test.Session.Currency.Meso += 1000;
                test.Session.ConditionUpdate(ConditionType.npc, codeLong: 21000001);
                test.Session.UpdateBlocks();
                Receive(test, ServerBlockPacketTests.Press(1, 1, "line", "", "use"));
                Receive(test, ServerBlockPacketTests.Asked(0, 1));
            }
            Assert.That(test.Session.Blocks, hello != null && !agreed.IsEmpty && ServerBlockFeatures.Any ? Is.Not.Null : Is.Null);
            return test.TakeSent().Select(TestGameSession.NoClock).ToArray();
        }

        (ExtensionSet, byte[]?)[] clients = [(ExtensionSet.Empty, null), (ExtensionSet.Implemented, null), (ExtensionSet.Empty, Hello()), (Agreed, null),
            (Agreed, ServerBlockPacketTests.Hello())];
        byte[][][] without = clients.Select(client => Play(client.Item1, client.Item2)).ToArray();
        With(() => Assert.Multiple(() => {
            for (int i = 0; i < clients.Length; i++) {
                Assert.That(Play(clients[i].Item1, clients[i].Item2), Is.EqualTo(without[i]), $"client {i}");
            }
        }));
        Assert.That(without[0], Is.Not.Empty);
        Assert.That(pressed, Is.Empty);
    }
}
