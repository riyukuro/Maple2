using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.IO;
using System.Linq;
using System.Reflection;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Core.Rates;
using Maple2.Server.Game;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using CoreSession = Maple2.Server.Core.Network.Session;
using ExtensionSet = Maple2.Server.Core.Network.ExtensionSet;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Tests.Game;

// A channel's side of the server's rates: our client is told by the extension's command, any other by a notice when they
// change; a request and the command go to the World's one call.
public class ServerRatesTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // A World that answers as it is told to.
    private sealed class AnsweringWorld(Func<AdminRequest, AdminResponse> answer) : WorldClient {
        public override AdminResponse Admin(AdminRequest request, CallOptions options) => answer(request);
    }

    private TestGameSession test = null!;
#pragma warning disable NUnit1032 // made without its constructor: nothing to dispose
    private GameSession session = null!;
#pragma warning restore NUnit1032
    private GameServer server = null!;

    private void Play(bool agreed, AdminPermissions permissions = AdminPermissions.None) {
        test = new TestGameSession();
        session = test.Start();
        server = (GameServer) typeof(GameSession).GetField("server", Any)!.GetValue(session)!;
        var sessions = new ConcurrentDictionary<long, GameSession>();
        sessions[session.CharacterId] = session;
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, sessions);
        typeof(GameServer).GetField("mutex", Any)!.SetValue(server, new object());
        typeof(GameServer).GetField("connectingSessions", Any)!.SetValue(server, new HashSet<GameSession>());
        session.Player.AdminPermissions = permissions;
        typeof(CoreSession).GetProperty(nameof(CoreSession.Extensions))!.SetValue(session, agreed ? ExtensionSet.Of(ServerExtension.ServerRates) : ExtensionSet.Empty);
        test.TakeSent();
    }

    private void Answer(Func<AdminRequest, AdminResponse> answer) =>
        typeof(GameSession).GetProperty(nameof(GameSession.World))!.SetValue(session, new AnsweringWorld(answer));

    private static RatesState Lasting(int killExp, int questExp, int meso, int drop, DateTimeOffset? now = null) =>
        RatesWire.State(new RatePlan(new RateSet(killExp, questExp, meso, drop), null), now ?? DateTimeOffset.UtcNow);

    private static RatesState Weekend(DateTimeOffset now, DateTimeOffset start, DateTimeOffset end) =>
        RatesWire.State(new RatePlan(RateSet.One, new RateEvent(new RateSet(200, 100, 150, 100), start, end)), now);

    private static ByteReader Read(byte[] sent, byte kind) {
        var reader = new ByteReader(sent, 0);
        Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.Extension));
        Assert.That(reader.Read<ExtensionCommand>(), Is.EqualTo(ExtensionCommand.ServerRates));
        Assert.That(reader.ReadByte(), Is.EqualTo(kind));
        return reader;
    }

    private static RateSet Rates(ByteReader reader) => new(reader.ReadInt(), reader.ReadInt(), reader.ReadInt(), reader.ReadInt());

    private static string Notice(byte[] sent) {
        var reader = new ByteReader(sent, 0);
        Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.Notice));
        return System.Text.Encoding.Unicode.GetString(sent);
    }

    #region what the players are told
    [Test]
    public void OurClient_IsToldByTheCommand() {
        Play(agreed: true);
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        server.SetRates(Weekend(now, now.AddHours(-1), now.AddHours(1)));

        ByteReader reader = Read(test.TakeSent().Single(), 0);
        Assert.Multiple(() => {
            Assert.That(reader.ReadBool(), Is.False, "may change them");
            Assert.That(Rates(reader), Is.EqualTo(RateSet.One));
            Assert.That(reader.ReadBool(), Is.True, "an event");
            Assert.That(Rates(reader), Is.EqualTo(new RateSet(200, 100, 150, 100)));
            Assert.That(reader.ReadLong(), Is.EqualTo(now.ToUnixTimeSeconds()));
            Assert.That(reader.ReadLong(), Is.EqualTo(now.AddHours(-1).ToUnixTimeSeconds()));
            Assert.That(reader.ReadLong(), Is.EqualTo(now.AddHours(1).ToUnixTimeSeconds()));
            Assert.That(Rates(reader), Is.EqualTo(new RateSet(200, 100, 150, 100)), "now");
            Assert.That(reader.Available, Is.Zero);
        });
    }

    [Test]
    public void OurClient_IsToldOfAPlannedEventToo() {
        Play(agreed: true, AdminPermissions.Admin);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        server.SetRates(Weekend(now, now.AddHours(1), now.AddHours(2)));

        ByteReader reader = Read(test.TakeSent().Single(), 0);
        Assert.That(reader.ReadBool(), Is.True, "may change them");
        reader.Skip(16 + 1 + 16 + 24);
        Assert.That(Rates(reader), Is.EqualTo(RateSet.One), "now");
        Assert.That(session.Rates, Is.EqualTo(RateSet.One));
    }

    [Test]
    public void TheOriginalClient_GetsANoticeWhenTheRatesTurn() {
        Play(agreed: false);
        server.SetRates(Lasting(200, 100, 150, 100));
        string raised = Notice(test.TakeSent().Single());
        server.SetRates(Lasting(100, 100, 100, 100));
        string normal = Notice(test.TakeSent().Single());

        Assert.That(raised, Does.Contain("Server rates: monster exp 2x, mesos 1.5x."));
        Assert.That(normal, Does.Contain("Server rates are back to normal (1x)."));
    }

    // Planned, begun, over: one notice at each of the last two.
    [Test]
    public void TheOriginalClient_IsNotToldOfAPlan_ButOfItsStartAndEnd() {
        Play(agreed: false);
        DateTimeOffset start = DateTimeOffset.UtcNow.AddHours(1);
        DateTimeOffset end = start.AddHours(1);

        server.SetRates(Weekend(start.AddHours(-1), start, end));
        Assert.That(test.TakeSent(), Is.Empty);
        server.SetRates(Weekend(start, start, end));
        Assert.That(Notice(test.TakeSent().Single()), Does.Contain("monster exp 2x, mesos 1.5x until "));
        server.SetRates(Weekend(end, start, end));
        Assert.That(Notice(test.TakeSent().Single()), Does.Contain("back to normal"));
    }

    // The World says the rates to a channel it lost and found, and to one that starts.
    [TestCase(true)]
    [TestCase(false)]
    public void TheSameRatesAgain_SayNothing(bool agreed) {
        Play(agreed);
        server.SetRates(Lasting(100, 100, 100, 100));
        Assert.That(test.TakeSent(), Is.Empty, "never changed");

        server.SetRates(Lasting(200, 100, 100, 100));
        Assert.That(test.TakeSent(), Has.Count.EqualTo(1));
        server.SetRates(Lasting(200, 100, 100, 100));
        Assert.That(test.TakeSent(), Is.Empty, "told already");
    }

    [Test]
    public void AtTheEntry_TheOriginalClientIsOnlyToldWhenTheyAreNotOne() {
        Play(agreed: false);
        server.RatesAtEntry(session);
        Assert.That(test.TakeSent(), Is.Empty);

        server.SetRates(Lasting(100, 300, 100, 100));
        test.TakeSent();
        server.RatesAtEntry(session);
        Assert.That(Notice(test.TakeSent().Single()), Does.Contain("Server rates: quest exp 3x."));
    }

    [Test]
    public void AtTheEntry_OurClientIsAlwaysTold() {
        Play(agreed: true);
        server.RatesAtEntry(session);

        ByteReader reader = Read(test.TakeSent().Single(), 0);
        Assert.Multiple(() => {
            Assert.That(reader.ReadBool(), Is.False);
            Assert.That(Rates(reader), Is.EqualTo(RateSet.One));
            Assert.That(reader.ReadBool(), Is.False);
            Assert.That(reader.ReadLong(), Is.EqualTo(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Within(5));
            Assert.That((reader.ReadLong(), reader.ReadLong()), Is.EqualTo((0L, 0L)));
            Assert.That(Rates(reader), Is.EqualTo(RateSet.One));
            Assert.That(reader.Available, Is.Zero);
        });
    }

    // The World's clock counts, a channel on another machine may be hours off.
    [Test]
    public void AnEvent_RunsByTheWorldsClock() {
        Play(agreed: true);
        DateTimeOffset world = DateTimeOffset.UtcNow.AddHours(5);

        server.SetRates(Weekend(world, world.AddMinutes(-1), world.AddMinutes(30)));
        Assert.That(session.Rates.KillExp, Is.EqualTo(200));
        server.SetRates(Weekend(world, world.AddMinutes(-60), world.AddMinutes(-30)));
        Assert.That(session.Rates.KillExp, Is.EqualTo(100));
    }

    // The quest windows' rates: the original client has no other word of the server's; ours raises them itself.
    [TestCase(true, 1)]
    [TestCase(false, 3)]
    public void TheQuestWindowsRates(bool agreed, int times) {
        Play(agreed);
        server.SetRates(Lasting(100, 300, 200, 100));
        test.TakeSent();
        new GlobalFactorHandler().Handle(session, TestGameSession.Packet(_ => { }));

        GlobalFactorTable table = session.ServerTableMetadata.GlobalFactorTable;
        byte[] sent = test.TakeSent().Single();
        Assert.Multiple(() => {
            Assert.That(sent, Is.EqualTo(GlobalFactorPacket.Rates(table, agreed ? RateSet.One : new RateSet(100, 300, 200, 100)).ToArray()));
            Assert.That(BitConverter.ToSingle(sent, 3), Is.EqualTo(table.ExpRate(5, 1) * times));
        });
    }
    #endregion

    #region a request of the window
    private static ByteReader Request(byte action, RateSet rates, long start = 0, long end = 0, byte kind = 0, int cut = 0) {
        byte[] bytes;
        using (var writer = new ByteWriter()) {
            writer.Write<ExtensionCommand>(ExtensionCommand.ServerRates);
            writer.WriteByte(kind);
            writer.WriteByte(action);
            writer.WriteInt(rates.KillExp);
            writer.WriteInt(rates.QuestExp);
            writer.WriteInt(rates.Meso);
            writer.WriteInt(rates.Drop);
            writer.WriteLong(start);
            writer.WriteLong(end);
            bytes = writer.ToArray();
        }
        return new ByteReader(bytes[..^cut], 0);
    }

    [Test]
    public void AnAdminsRequest_GoesToTheWorld_AndIsAnswered() {
        Play(agreed: true, AdminPermissions.Admin);
        AdminRequest? asked = null;
        Answer(request => {
            asked = request;
            return new AdminResponse { Message = "Done.", Rates = Lasting(200, 100, 100, 100) };
        });
        new ExtensionHandler().Handle(session, Request(2, new RateSet(200, 0, 0, 0), start: 11, end: 22));

        Assert.Multiple(() => {
            Assert.That(asked!.RequesterId, Is.EqualTo(session.CharacterId));
            Assert.That(asked.Rates, Is.EqualTo(new AdminRequest.Types.Rates {
                Action = 2, Numbers = new RateNumbers { KillExp = 200 }, Start = 11, End = 22,
            }));
        });
        ByteReader reader = Read(test.TakeSent().Single(), 2);
        Assert.That((reader.ReadBool(), reader.ReadUnicodeString(), reader.ReadBool()), Is.EqualTo((true, "Done.", true)));
        Assert.That(Rates(reader), Is.EqualTo(new RateSet(200, 100, 100, 100)));
    }

    [Test]
    public void ARefusal_IsAnsweredWithTheRatesAsTheyAre() {
        Play(agreed: true, AdminPermissions.Admin);
        server.SetRates(Lasting(300, 100, 100, 100));
        test.TakeSent();
        Answer(_ => new AdminResponse { Error = 1, Message = "No." });
        new ExtensionHandler().Handle(session, Request(1, new RateSet(99999, 0, 0, 0)));

        ByteReader reader = Read(test.TakeSent().Single(), 2);
        Assert.That((reader.ReadBool(), reader.ReadUnicodeString(), reader.ReadBool()), Is.EqualTo((false, "No.", true)));
        Assert.That(Rates(reader).KillExp, Is.EqualTo(300));
    }

    // A line for each channel that was not told: the client takes one line of a fixed length, and drops any other answer.
    [Test]
    public void AnAnswerOfManyLines_IsOneLineTheClientTakes() {
        Play(agreed: true, AdminPermissions.Admin);
        Answer(_ => new AdminResponse { Message = string.Concat(Enumerable.Range(1, 20).Select(channel => $"Channel {channel} was not told.\n")) });
        new ExtensionHandler().Handle(session, Request(1, new RateSet(200, 0, 0, 0)));

        ByteReader reader = Read(test.TakeSent().Single(), 2);
        Assert.That(reader.ReadBool(), Is.True);
        string message = reader.ReadUnicodeString();
        Assert.That(message, Does.StartWith("Channel 1 was not told. Channel 2 was not told."));
        Assert.That(message.Any(char.IsControl), Is.False);
        Assert.That(message, Has.Length.EqualTo(ServerRatesPacket.MAX_MESSAGE));
    }

    [Test]
    public void AWorldThatIsAway_IsAnAnswerToo() {
        Play(agreed: true, AdminPermissions.Admin);
        Answer(_ => throw new RpcException(new Status(StatusCode.Unavailable, "down")));
        new ExtensionHandler().Handle(session, Request(1, new RateSet(200, 0, 0, 0)));

        ByteReader reader = Read(test.TakeSent().Single(), 2);
        Assert.That((reader.ReadBool(), reader.ReadUnicodeString()), Is.EqualTo((false, "The World server did not answer.")));
        Assert.That(session.Rates, Is.EqualTo(RateSet.One));
    }

    // No right, no agreement, a length or a kind that is none: nothing is asked and nothing is said.
    [Test]
    public void ARequestThatMayNotBe_IsDropped() {
        var wanted = new RateSet(200, 200, 200, 200);
        foreach (AdminPermissions permissions in Enum.GetValues<AdminPermissions>().Where(right => !right.HasFlag(AdminPermissions.Admin))) {
            Play(agreed: true, permissions);
            new ExtensionHandler().Handle(session, Request(1, wanted));
            Nothing($"with the right {permissions}");
        }

        Play(agreed: true, AdminPermissions.Admin);
        new ExtensionHandler().Handle(session, Request(1, wanted, cut: 1));
        new ExtensionHandler().Handle(session, Request(1, wanted, cut: ServerRatesRequest.SIZE - 1));
        new ExtensionHandler().Handle(session, Request(1, wanted, kind: 1));
        Nothing("malformed");

        Play(agreed: false, AdminPermissions.Admin);
        new ExtensionHandler().Handle(session, Request(1, wanted));
        Nothing("without the extension");

        void Nothing(string why) {
            Assert.That(test.World.AdminRequests, Is.Empty, why);
            Assert.That(test.TakeSent(), Is.Empty, why);
        }
    }

    // The right is looked at each time: taken away in the game it is gone at the next request.
    [Test]
    public void ARightThatWasTaken_IsGoneAtOnce() {
        Play(agreed: true, AdminPermissions.Admin);
        int asked = 0;
        Answer(_ => {
            asked++;
            return new AdminResponse { Message = "Done." };
        });
        new ExtensionHandler().Handle(session, Request(1, new RateSet(200, 0, 0, 0)));
        session.Player.AdminPermissions = AdminPermissions.None;
        new ExtensionHandler().Handle(session, Request(1, new RateSet(300, 0, 0, 0)));

        Assert.That(asked, Is.EqualTo(1));
        Assert.That(test.TakeSent(), Has.Count.EqualTo(1));
    }

    // Each request is a call to the World, or a line in the log: a client that sends them without an end gets few of either.
    [TestCase(AdminPermissions.Admin)]
    [TestCase(AdminPermissions.None)]
    public void RequestsWithoutAnEnd_AreDropped(AdminPermissions permissions) {
        Play(agreed: true, permissions);
        int asked = 0;
        Answer(_ => {
            asked++;
            return new AdminResponse { Message = "Done." };
        });
        for (int i = 0; i < 1000; i++) {
            new ExtensionHandler().Handle(session, Request(1, new RateSet(200, 0, 0, 0)));
        }
        Assert.That(asked, permissions == AdminPermissions.None ? Is.Zero : Is.InRange(5, 100));

        // Those without the right counted too.
        asked = 0;
        session.Player.AdminPermissions = AdminPermissions.Admin;
        for (int i = 0; i < 5; i++) {
            new ExtensionHandler().Handle(session, Request(1, new RateSet(200, 0, 0, 0)));
        }
        Assert.That(asked, Is.LessThan(5));
    }
    #endregion

    #region the command
    private (string Said, int Code) Command(params string[] words) {
        var console = new TestConsole();
        int code = new RatesCommand(session).Invoke(words, console);
        return (console.Out.ToString()!, code);
    }

    [Test]
    public void TheCommand_IsTheAdmins() {
        Play(agreed: false);
        Assert.That(new RatesCommand(session).RequiredPermission, Is.EqualTo(AdminPermissions.Admin));
    }

    private static IEnumerable<TestCaseData> Lines() {
        yield return new TestCaseData(new[] { "set", "--all", "2" }, 1, new RateSet(200, 200, 200, 200));
        yield return new TestCaseData(new[] { "set", "-a", "2", "-d", "1" }, 1, new RateSet(200, 200, 200, 100));
        yield return new TestCaseData(new[] { "set", "--kill", "1.5x" }, 1, new RateSet(150, 0, 0, 0));
        yield return new TestCaseData(new[] { "event", "-q", "3", "-m", "0.5", "--hours", "2" }, 2, new RateSet(0, 300, 50, 0));
        yield return new TestCaseData(new[] { "event", "off" }, 3, new RateSet(0, 0, 0, 0));
        yield return new TestCaseData(new[] { "off" }, 4, new RateSet(0, 0, 0, 0));
        yield return new TestCaseData(Array.Empty<string>(), 0, new RateSet(0, 0, 0, 0));
    }

    [TestCaseSource(nameof(Lines))]
    public void ALine_IsOneRequest(string[] words, int action, RateSet rates) {
        Play(agreed: false, AdminPermissions.Admin);
        AdminRequest.Types.Rates? asked = null;
        Answer(request => {
            asked = request.Rates;
            return new AdminResponse { Message = "Done.", Rates = Lasting(200, 100, 100, 100) };
        });
        (string said, int code) = Command(words);

        Assert.Multiple(() => {
            Assert.That(code, Is.Zero, said);
            Assert.That(asked!.Action, Is.EqualTo(action));
            Assert.That(RatesWire.Set(asked.Numbers), Is.EqualTo(rates));
            Assert.That(asked.Start, Is.Zero);
            Assert.That(asked.End == 0, Is.EqualTo(action != 2));
            Assert.That(said, Does.Contain("Done.").And.Contain("Lasting: monster exp 2x, quest exp 1x, mesos 1x, drops 1x"));
            Assert.That(test.TakeSent(), Is.Empty, "the original client has no window");
        });
    }

    [TestCase("set")]
    [TestCase("set --all two")]
    [TestCase("set --all 1.005")]
    [TestCase("set --all -2")]
    [TestCase("set --all 0")]
    [TestCase("event --all 2")]
    [TestCase("event --all 2 --hours 1 --end 12:00")]
    [TestCase("event --all 2 --hours -1")]
    [TestCase("event --all 2 --end noon")]
    public void ALineThatIsWrong_AsksNothing(string line) {
        Play(agreed: false, AdminPermissions.Admin);
        (string _, int code) = Command(line.Split(' '));

        Assert.That(code, Is.Not.Zero);
        Assert.That(test.World.AdminRequests, Is.Empty);
    }

    [Test]
    public void TheCommandAlone_OpensOurWindow() {
        Play(agreed: true, AdminPermissions.Admin);
        Answer(_ => new AdminResponse { Rates = Lasting(200, 100, 100, 100) });
        Command();

        ByteReader reader = Read(test.TakeSent().Single(), 1);
        Assert.That(reader.ReadBool(), Is.True);
        Assert.That(Rates(reader).KillExp, Is.EqualTo(200));
    }

    [Test]
    public void ARefusedOrLostRequest_Fails() {
        Play(agreed: true, AdminPermissions.Admin);
        Answer(_ => new AdminResponse { Error = 1, Message = "Too much." });
        Assert.That(Command("set", "--all", "500"), Is.EqualTo(($"Too much.{Environment.NewLine}", 1)));
        Answer(_ => throw new RpcException(new Status(StatusCode.Unavailable, "down")));
        Assert.That(Command("off").Code, Is.EqualTo(1));
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // The times of an event as they are typed, in the server's local time.
    [Test]
    public void AnEventsTimes() {
        var day = new DateTimeOffset(new DateTime(2026, 12, 5, 18, 30, 0, DateTimeKind.Local));
        long At(int date, int hour, int minute) => new DateTimeOffset(new DateTime(2026, 12, date, hour, minute, 0, DateTimeKind.Local)).ToUnixTimeSeconds();
        (bool, long, long) Read(string? start, string? end, double hours) =>
            (RatesCommand.Times(start, end, hours, day, out long from, out long until, out _), from, until);

        Assert.Multiple(() => {
            Assert.That(Read(null, null, 1.5), Is.EqualTo((true, 0L, At(5, 20, 0))));
            Assert.That(Read(null, "20:00", 0), Is.EqualTo((true, 0L, At(5, 20, 0))));
            Assert.That(Read("18:00", "06:00", 0), Is.EqualTo((true, At(6, 18, 0), At(7, 6, 0))), "an hour that is over is tomorrow's");
            Assert.That(Read("2026-12-11 18:00", "2026-12-13 23:00", 0), Is.EqualTo((true, At(11, 18, 0), At(13, 23, 0))));
            Assert.That(Read("2026-12-11 18:00", null, 24), Is.EqualTo((true, At(11, 18, 0), At(12, 18, 0))));
            Assert.That(Read("2026-13-11 18:00", null, 24).Item1, Is.False);
            Assert.That(Read(null, null, double.NaN).Item1, Is.False);
            Assert.That(Read(null, null, 1e300).Item1, Is.False);
        });
    }
    #endregion
}
