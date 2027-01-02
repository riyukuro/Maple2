using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using Google.Protobuf;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using Maple2.Tools.Scheduler;
using CoreSession = Maple2.Server.Core.Network.Session;
using ExtensionSet = Maple2.Server.Core.Network.ExtensionSet;

namespace Maple2.Server.Tests.Game;

// A channel's side of the planned restart: our client is told by the extension's command, any other by the notices it
// has; at the time everybody is sent away; a client that agreed gets one note for its own account.
public class RestartTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession test = null!;
#pragma warning disable NUnit1032 // made without its constructor: nothing to dispose
    private GameSession session = null!;
#pragma warning restore NUnit1032
    private GameServer server = null!;
    private readonly byte[] planId = RandomNumberGenerator.GetBytes(16);
    private readonly byte[] clientKey = RandomNumberGenerator.GetBytes(64);

    private static bool Kr => Target.LOCALE == "KR";

    // A character that plays, as in SessionCloseSaveTests.
    private void Play(bool agreed) {
        test = new TestGameSession();
        session = test.Start();
        server = (GameServer) typeof(GameSession).GetField("server", Any)!.GetValue(session)!;
        var sessions = new ConcurrentDictionary<long, GameSession>();
        sessions[session.CharacterId] = session;
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, sessions);
        typeof(GameServer).GetField("mutex", Any)!.SetValue(server, new object());
        typeof(GameServer).GetField("connectingSessions", Any)!.SetValue(server, new HashSet<GameSession>());
        session.GroupChats = new ConcurrentDictionary<int, GroupChatManager>();
        session.Clubs = new ConcurrentDictionary<long, ClubManager>();
        Set(nameof(GameSession.ItemLockStaging), new long[18]);
        Set(nameof(GameSession.DismantleStaging), new (long Uid, int Amount)[100]);
        Set(nameof(GameSession.Scheduler), new EventQueue(Serilog.Log.Logger));
        session.Party = (PartyManager) RuntimeHelpers.GetUninitializedObject(typeof(PartyManager));
        Set("gameDisposeState", 0);
        Set("preMigrationSaved", false);
        Set("entered", true);
        session.Player.AdminPermissions = AdminPermissions.None;
        session.State = SessionState.Connected;
        typeof(CoreSession).GetProperty(nameof(CoreSession.Extensions))!.SetValue(session, agreed ? ExtensionSet.Of(ServerExtension.ServerRestart) : ExtensionSet.Empty);
        test.TakeSent();
    }

    private void Set(string field, object value) => typeof(GameSession).GetField(field, Any)!.SetValue(session, value);

    private RestartState State(int minutes, bool now = false, string reason = "Update") => new() {
        PlanId = ByteString.CopyFrom(planId),
        Due = DateTimeOffset.UtcNow.AddMinutes(minutes).ToUnixTimeMilliseconds(),
        DownSeconds = 600,
        Reason = reason,
        Now = now,
        SpreadSeconds = 20,
    };

    private static List<SendOp> Ops(IEnumerable<byte[]> packets) => packets.Select(TestGameSession.Op).ToList();

    private bool SentAway() {
        return SpinWait.SpinUntil(() => session.Closed, 10_000) && session.WaitDisposed(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void OurClient_IsToldByTheCommand_AndByNoNotice() {
        Play(agreed: true);
        server.SetRestart(State(30));
        byte[] sent = test.TakeSent().Single();

        var reader = new ByteReader(sent, 0);
        Assert.Multiple(() => {
            Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.Extension));
            Assert.That(reader.Read<ExtensionCommand>(), Is.EqualTo(ExtensionCommand.ServerRestart));
            Assert.That(reader.ReadByte(), Is.Zero);
            Assert.That(reader.ReadBytes(16), Is.EqualTo(planId));
            Assert.That(reader.ReadInt(), Is.InRange(29 * 60_000, 30 * 60_000));
            Assert.That((reader.ReadInt(), reader.ReadInt(), reader.ReadUnicodeString()), Is.EqualTo((600, 20, "Update")));
            Assert.That(reader.Available, Is.Zero);
        });
        server.SetRestart(new RestartState());
        Assert.That(Convert.ToHexString(test.TakeSent().Single()), Is.EqualTo("007E0E01"));
    }

    [Test]
    public void TheOriginalClient_KeepsItsNotices() {
        Play(agreed: false);
        SendOp[] expected = Kr ? [SendOp.ShutdownNotice, SendOp.Notice] : [SendOp.Notice];

        server.SetRestart(State(30));
        Assert.That(Ops(test.TakeSent()), Is.EqualTo(expected));
        server.SetRestart(new RestartState());
        List<byte[]> ended = test.TakeSent();
        Assert.That(Ops(ended), Is.EqualTo(expected));
        if (Kr) {
            Assert.That(ended[0], Is.EqualTo(Maple2.Server.Game.Packets.ShutdownNoticePacket.Time(0).ToArray()));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void WithoutARestart_NothingIsSent(bool agreed) {
        Play(agreed);
        server.SetRestart(new RestartState());
        server.RestartAtEntry(session);
        Assert.That(test.TakeSent(), Is.Empty);
        Assert.That(server.TellsShutdownAtEntry(session, 0), Is.False);
    }

    // The World repeats the plan to a channel it lost and found; a moved one is told.
    [Test]
    public void TheSamePlanAgain_IsNotToldAgain() {
        Play(agreed: true);
        RestartState plan = State(30);
        server.SetRestart(plan);
        test.TakeSent();
        server.SetRestart(plan.Clone());
        Assert.That(test.TakeSent(), Is.Empty);
        server.SetRestart(State(60));
        Assert.That(test.TakeSent(), Has.Count.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void APlayerWhoEnters_IsToldOnce(bool agreed) {
        Play(agreed);
        server.SetRestart(State(30));
        test.TakeSent();

        Assert.That(server.TellsShutdownAtEntry(session, DateTimeOffset.UtcNow.ToUnixTimeSeconds()), Is.EqualTo(Kr && !agreed));
        server.RestartAtEntry(session);
        List<SendOp> sent = Ops(test.TakeSent());
        Assert.That(sent, Does.Contain(agreed ? SendOp.Extension : SendOp.Notice));
        Assert.That(sent.Contains(SendOp.Extension), Is.EqualTo(agreed));
    }

    // A time the owner gave with the older command still reaches our client at its entry.
    [Test]
    public void AnotherShutdownTime_IsStillToldAtEntry() {
        Play(agreed: true);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        server.ShutdownTime = now + 600;
        Assert.That(server.TellsShutdownAtEntry(session, now), Is.EqualTo(Kr));
        server.SetRestart(State(30));
        server.ShutdownTime = now + 900;
        Assert.That(server.TellsShutdownAtEntry(session, now), Is.EqualTo(Kr));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AtItsTime_EverybodyIsSentAway(bool agreed) {
        Play(agreed);
        bool stopped = false;
        server.StopProcess = () => stopped = true;
        server.SetRestart(State(0, now: true));

        Assert.That(SentAway(), Is.True);
        Assert.That(stopped, Is.False, "the owner stops it");
        List<byte[]> sent = test.TakeSent();
        string down = "007E0E02" + Convert.ToHexString(planId) + "58020000" + "14000000";
        Assert.That(sent.Select(Convert.ToHexString).Count(packet => packet == down), Is.EqualTo(agreed ? 1 : 0));
        Assert.That(Ops(sent).Contains(SendOp.Extension), Is.EqualTo(agreed));
        Assert.That(Ops(sent), Does.Contain(SendOp.Notice));
        if (agreed) {
            Assert.That(Ops(sent).IndexOf(SendOp.Extension), Is.LessThan(Ops(sent).IndexOf(SendOp.Notice)), "the client knows why before it is sent away");
        }
    }

    [Test]
    public void AServerThatIsToStop_StopsAfterThePlayers() {
        Play(agreed: true);
        bool? closedFirst = null;
        server.StopProcess = () => closedFirst = session.Closed;
        RestartState state = State(0, now: true);
        state.Stop = true;
        server.SetRestart(state);
        Assert.That(SpinWait.SpinUntil(() => closedFirst != null, 15_000), Is.True);
        Assert.That(closedFirst, Is.True);
    }

    [Test]
    public void WhoEntersWhileItIsDown_IsSentAway_ButStaffStay() {
        Play(agreed: true);
        typeof(GameServer).GetField("restart", Any)!.SetValue(server, State(0, now: true));
        session.Player.AdminPermissions = AdminPermissions.GameMaster;
        server.RestartAtEntry(session);
        Assert.That((session.Closed, test.TakeSent().Count), Is.EqualTo((false, 0)));

        session.Player.AdminPermissions = AdminPermissions.None;
        server.RestartAtEntry(session);
        Assert.That(SentAway(), Is.True);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Has.Some.StartsWith("007E0E02"));
    }

    // The World says it again to a channel it lost and found while the server is down: the staff who got in stay, until
    // the channel is to stop.
    [Test]
    public void DownNowSaidAgain_SendsNobodyAway_ButAStopDoes() {
        Play(agreed: true);
        RestartState state = State(0, now: true);
        typeof(GameServer).GetField("restart", Any)!.SetValue(server, state);
        server.SetRestart(state.Clone());
        Assert.That(SpinWait.SpinUntil(() => session.Closed, 300), Is.False);
        Assert.That(test.TakeSent(), Is.Empty);

        bool stopped = false;
        server.StopProcess = () => stopped = true;
        state = state.Clone();
        state.Stop = true;
        server.SetRestart(state);
        Assert.That(SentAway(), Is.True);
        Assert.That(SpinWait.SpinUntil(() => stopped, 15_000), Is.True);
    }

    // The owner stops the process a little early: our client still learns that this is the restart.
    [TestCase(5, 1)]
    [TestCase(30, 0)]
    public void AStopNearTheTime_CountsAsTheRestart(int minutes, int told) {
        Play(agreed: true);
        server.SetRestart(State(minutes));
        test.TakeSent();
        typeof(GameServer).GetMethod("StopForRestart", Any)!.Invoke(server, null);
        Assert.That(test.TakeSent(), Has.Count.EqualTo(told));
    }

    private void Ask(byte kind = 0, byte[]? plan = null, byte[]? key = null, byte[]? more = null) =>
        new Maple2.Server.Game.PacketHandlers.ExtensionHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.Write<ExtensionCommand>(ExtensionCommand.ServerRestart);
            writer.WriteByte(kind);
            writer.WriteBytes(plan ?? planId);
            writer.WriteBytes(key ?? clientKey);
            writer.WriteBytes(more ?? []);
        }));

    private readonly byte[] note = RandomNumberGenerator.GetBytes(ReturnProof.NOTE_SIZE);
    private readonly byte[] serverKey = RandomNumberGenerator.GetBytes(64);

    private ReturnNoteResponse Note(ReturnNoteRequest request) => new() { Note = ByteString.CopyFrom(note), ServerKey = ByteString.CopyFrom(serverKey) };

    [Test]
    public void ANote_IsForTheSessionsOwnAccount_AndGivenOnce() {
        Play(agreed: true);
        test.World.NoteAnswer = Note;
        server.SetRestart(State(30));
        test.TakeSent();

        Ask();
        Ask();

        ReturnNoteRequest request = test.World.NoteRequests.Single();
        Assert.Multiple(() => {
            Assert.That(request.AccountId, Is.EqualTo(session.AccountId));
            Assert.That(request.PlanId.ToByteArray(), Is.EqualTo(planId));
            Assert.That(request.ClientKey.ToByteArray(), Is.EqualTo(clientKey));
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
                "007E0E03" + Convert.ToHexString(planId) + Convert.ToHexString(serverKey) + Convert.ToHexString(note),
            }));
        });
    }

    [Test]
    public void NoNote_WithoutTheRestart_TheExtensionOrTheEntry() {
        Play(agreed: true);
        test.World.NoteAnswer = Note;
        Ask();
        server.SetRestart(State(30));
        Ask(kind: 1);
        Ask(plan: new byte[16]);
        Ask(key: new byte[63]);
        Ask(more: [0]);
        Set("entered", false);
        Ask();
        Set("entered", true);
        typeof(GameServer).GetField("restart", Any)!.SetValue(server, State(0, now: true));
        Ask();
        Assert.That(test.World.NoteRequests, Is.Empty);

        Play(agreed: false);
        test.World.NoteAnswer = Note;
        server.SetRestart(State(30));
        Ask();
        Assert.That(test.World.NoteRequests, Is.Empty);
    }

    // A World that did not answer is asked again, but not at once.
    [Test]
    public void AWorldThatDoesNotAnswer_IsAskedAgainLater() {
        Play(agreed: true);
        server.SetRestart(State(30));
        test.TakeSent();
        Ask();
        test.World.NoteAnswer = Note;
        Ask();
        Assert.That(test.World.NoteRequests, Has.Count.EqualTo(1));
        Set("nextNoteAsk", 0L);
        Ask();
        Assert.That(test.World.NoteRequests, Has.Count.EqualTo(2));
        Assert.That(test.TakeSent(), Has.Count.EqualTo(1));
    }

    [Test]
    public void TheCommand_IsTheAdminsOwn_AndSaysWhatStands() {
        Play(agreed: true);
        Assert.That(new RestartCommand(session).RequiredPermission, Is.EqualTo(AdminPermissions.Admin));
        Assert.That(RestartCommand.Describe(null), Is.EqualTo("No restart is announced."));
        Assert.That(RestartCommand.Describe(new RestartState()), Is.EqualTo("No restart is announced."));
        Assert.That(RestartCommand.Describe(State(30)), Does.StartWith("Restart at ").And.EndsWith("down for about 10 min: Update"));
        Assert.That(RestartCommand.Describe(State(0, now: true)), Does.StartWith("The server is down"));
    }

    [TestCase("30 New maps", 1, 30, 10, "New maps")]
    [TestCase("30 New maps -d 45", 1, 30, 45, "New maps")]
    [TestCase("5", 1, 5, 10, "Maintenance")]
    [TestCase("cancel", 0, 0, 0, "")]
    [TestCase("status", 2, 0, 0, "")]
    public void TheCommand_AsksTheWorld(string line, int action, int minutes, int down, string reason) {
        Play(agreed: true);
        System.CommandLine.CommandExtensions.Invoke(new RestartCommand(session), line.Split(' '), new System.CommandLine.IO.TestConsole());
        AdminRequest request = test.World.AdminRequests.Single();
        Assert.That(request.RequesterId, Is.EqualTo(session.CharacterId));
        Assert.That((request.Restart.Action, request.Restart.Minutes, request.Restart.DownMinutes, request.Restart.Reason), Is.EqualTo((action, minutes, down, reason)));
    }

    [TestCase(60_000, "1 min")]
    [TestCase(61_000, "2 min")]
    [TestCase(0, "0 min")]
    public void TheWords_RoundTheMinutesUp(int left, string text) {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeMilliseconds(1_000_000_000);
        var plan = new RestartState { Due = now.ToUnixTimeMilliseconds() + left, Reason = "Update" };
        Assert.That(RestartRules.Text(plan, now), Is.EqualTo($"Server restart in {text}: Update"));
        Assert.That(RestartRules.MillisecondsLeft(plan, now.AddHours(1)), Is.Zero);
    }
}
