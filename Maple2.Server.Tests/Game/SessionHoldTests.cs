using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Model.Enum;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Manager.Items;
using Maple2.Model.Game.Dungeon;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game.PacketHandlers;
using Maple2.Server.World.Service;
using Maple2.Tools.Scheduler;
using Microsoft.EntityFrameworkCore;
using CoreSession = Maple2.Server.Core.Network.Session;

namespace Maple2.Server.Tests.Game;

// What a lost connection does to a character that plays (extension SessionResume): it stays in the field and is saved
// as at a loss today, and only its own client gets it back. The connection's side is Core/SessionResumeTests.
[NonParallelizable]
public class SessionHoldTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Window = 1 << 20;

    private TimeSpan hold;
    private readonly List<GameSession> open = [];

    [SetUp]
    public void HoldTime() {
        hold = Target.SessionHold;
        Target.SessionHold = TimeSpan.FromSeconds(60);
    }

    [TearDown]
    public void Restore() {
        Target.SessionHold = hold;
        foreach (GameSession session in open) {
            Core<Timer?>(session, "holdTimer")?.Dispose();
        }
        open.Clear();
    }

    private static T Core<T>(GameSession session, string field) => (T) typeof(CoreSession).GetField(field, Any)!.GetValue(session)!;
    private static void SetCore(GameSession session, string field, object? value) => typeof(CoreSession).GetField(field, Any)!.SetValue(session, value);
    private static void SetGame(GameSession session, string field, object? value) => typeof(GameSession).GetField(field, Any)!.SetValue(session, value);

    private static void Agree(GameSession session, params ServerExtension[] extensions) =>
        typeof(CoreSession).GetProperty(nameof(CoreSession.Extensions))!.SetValue(session, ExtensionSet.Of(extensions));

    // A character that plays on a server of its own, with the resume agreed on or not.
    private (TestGameSession Test, GameServer Server) Online(bool agreed = true) => Online(SyncNumberTests.Start(), agreed);

    private (TestGameSession Test, GameServer Server) Online(TestGameSession test, bool agreed = true) {
        GameSession session = test.Session;
        open.Add(session);
        test.SavingConfig(session);
        test.World.PlayerConfigs = [];
        var server = (GameServer) typeof(GameSession).GetField("server", Any)!.GetValue(session)!;
        var sessions = new ConcurrentDictionary<long, GameSession>();
        sessions[session.CharacterId] = session;
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, sessions);
        typeof(GameServer).GetField("mutex", Any)!.SetValue(server, new object());
        typeof(GameServer).GetField("connectingSessions", Any)!.SetValue(server, new HashSet<GameSession>());
        session.GroupChats = new ConcurrentDictionary<int, GroupChatManager>();
        session.Clubs = new ConcurrentDictionary<long, ClubManager>();
        SetGame(session, nameof(GameSession.ItemLockStaging), new long[18]);
        SetGame(session, nameof(GameSession.Scheduler), new EventQueue(Serilog.Log.Logger));
        session.Party = (PartyManager) RuntimeHelpers.GetUninitializedObject(typeof(PartyManager));
        session.Ride = new RideManager(session);
        SetGame(session, nameof(GameSession.DismantleStaging), new (long Uid, int Amount)[100]);
        FieldInfo metadata = typeof(FieldManager).GetField(nameof(FieldManager.Metadata), Any)!;
        metadata.SetValue(session.Field, session.Field!.Metadata with { EntranceBuffs = [] });
        SetGame(session, "gameDisposeState", 0);
        SetGame(session, "preMigrationSaved", false);
        SetGame(session, "entered", true);
        SetGame(session, "resumeProof", WithClient());
        typeof(GameSession).GetProperty(nameof(GameSession.MachineId))!.SetValue(session, Guid.NewGuid());
        session.State = SessionState.Connected;
        if (agreed) {
            Agree(session, ServerExtension.SessionResume);
            SetCore(session, "pings", new Queue<int>());
            SetCore(session, "pingMs", Environment.TickCount64);
            SetCore(session, "window", new ResumeWindow(Window));
        }
        test.TakeSent();
        return (test, server);
    }

    // The end of the connection's packets, without a word of the client.
    private static void Lose(GameSession session) => typeof(CoreSession).GetMethod("LinkEnded", Any)!.Invoke(session, [true]);

    // As Lose, for a loss that is held.
    private static void Hold(TestGameSession test) {
        Lose(test.Session);
        Assert.That(test.Errors, Is.Empty);
        Assert.That(test.Session.Held && !test.Session.Closed, Is.True, "not held");
    }

    private static bool Ended(GameSession session) => session.WaitDisposed(TimeSpan.FromSeconds(5));

    // A second player in the same field, who sees what is broadcast there.
    private static TestGameSession Watcher(GameSession of) {
        TestGameSession other = SyncNumberTests.Start();
        var players = (IDictionary<int, FieldPlayer>) typeof(FieldManager).GetProperty(nameof(FieldManager.Players), Any)!.GetValue(of.Field)!;
        players[900001] = other.Session.Player;
        return other;
    }

    // A new connection to the same server that has not logged in.
    private GameSession Connection(GameServer server, params ServerExtension[] extensions) {
        var session = (GameSession) RuntimeHelpers.GetUninitializedObject(typeof(GameSession));
        GC.SuppressFinalize(session);
        SetGame(session, "server", server);
        SetGame(session, "gameDisposeState", 2);
        SetCore(session, "Logger", Serilog.Log.Logger);
        SetCore(session, "riv", BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)));
        SetCore(session, "siv", BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)));
        SetCore(session, "sendQueue", new BlockingCollection<(byte[] packet, int length)>());
        SetCore(session, "lastSentPackets", new ConcurrentDictionary<SendOp, byte[]>());
        session.State = SessionState.ChangeMap;
        Agree(session, extensions);
        return session;
    }

    private static List<byte[]> Sent(GameSession connection) {
        var sent = new List<byte[]>();
        while (Core<BlockingCollection<(byte[] packet, int length)>>(connection, "sendQueue").TryTake(out (byte[] packet, int length) entry)) {
            sent.Add(entry.packet[..entry.length]);
        }
        return sent;
    }

    private static ResumeProof WithClient() {
        var proof = new ResumeProof();
        proof.PublicKey();
        using ECDiffieHellman client = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        Assert.That(proof.Take(ResumeProof.Write(client.ExportParameters(false).Q)), Is.True);
        return proof;
    }

    // The code the session's client makes for its request on a new connection.
    private static byte[] Code(GameSession of, GameSession on) {
        object proof = typeof(GameSession).GetField("resumeProof", Any)!.GetValue(of)!;
        var secret = (byte[]) typeof(ResumeProof).GetField("secret", Any)!.GetValue(proof)!;
        return ResumeProof.Code(secret, Core<uint>(on, "riv"), Core<uint>(on, "siv"), of.AccountId, of.CharacterId, 0);
    }

    // As the client writes it (CReconnectionManagerCli::SendReconnectRequest), its code behind.
    private static ByteReader Request(GameSession of, byte[] code, long account = 0, long character = 0, Guid? machine = null) =>
        TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteLong(account == 0 ? of.AccountId : account);
            writer.WriteLong(character == 0 ? of.CharacterId : character);
            writer.WriteInt(1);
            writer.WriteInt(0);
            writer.WriteUnicodeString(string.Join("-", (machine ?? of.MachineId).ToByteArray().Select(value => value.ToString("X2"))));
            writer.WriteInt(1);
            writer.WriteString("127.0.0.1");
            writer.WriteInt(20002);
            writer.WriteBytes(code);
        });

    [Test]
    public void ALostConnection_LeavesTheCharacterInTheField() {
        (TestGameSession test, GameServer server) = Online();
        FieldManager field = test.Session.Field!;

        Hold(test);

        Assert.That(test.Session.Held, Is.True);
        Assert.That(test.Session.Field, Is.SameAs(field));
        Assert.That(server.GetSession(test.CharacterId, out GameSession? found) && found == test.Session, Is.True);
        Assert.That(test.Session.Player.Value.Character.Channel, Is.Not.EqualTo(-1), "told as offline");
        var channel = new ChannelService(server, null!, test.Storage, null!, null!, null!);
        Assert.That(channel.Heartbeat(new HeartbeatRequest { CharacterId = test.CharacterId }, null!).Result.Success, Is.True);
    }

    [Test]
    public void WithoutTheExtension_ALostConnectionEndsTheSession() {
        (TestGameSession test, GameServer server) = Online(agreed: false);

        Lose(test.Session);

        Assert.That(Ended(test.Session), Is.True);
        Assert.That(test.Session.Held, Is.False);
        Assert.That(server.GetSessionOrClosing(test.CharacterId, out _), Is.False);
    }

    [TestCase("said that it leaves")]
    [TestCase("moves to another server")]
    [TestCase("never came in")]
    [TestCase("no hold time")]
    public void AnEndThatIsNoLoss_IsNotHeld(string why) {
        (TestGameSession test, _) = Online();
        switch (why) {
            case "said that it leaves": test.Session.Leaves = true; break;
            case "moves to another server": SetGame(test.Session, "preMigrationSaved", true); break;
            case "never came in": SetGame(test.Session, "entered", false); break;
            default: Target.SessionHold = TimeSpan.Zero; break;
        }

        Lose(test.Session);

        Assert.That(Ended(test.Session), Is.True);
        Assert.That(test.Session.Held, Is.False);
    }

    // The save of the loss, so a server that stops during the hold loses nothing; the end of the hold saves what
    // changed since, and pays nothing twice.
    [Test]
    public void TheLossSaves_AndTheEndOfTheHoldSavesAgain() {
        (TestGameSession test, _) = Online();
        test.Session.Currency.Meso = 1234;

        Hold(test);
        Assert.That(test.StoredMeso(), Is.EqualTo(1234), "not saved at the loss");

        test.Session.Currency.Meso += 100; // a reward during the hold
        test.Session.Field = null; // the test's field is not made to be left
        test.Session.Disconnect();
        Assert.That(Ended(test.Session), Is.True);
        Assert.That(test.StoredMeso(), Is.EqualTo(1334));
    }

    [Test]
    public void ALossWhoseSaveFails_IsNotHeld() {
        (TestGameSession test, _) = Online();
        test.FailSave = _ => true;

        Lose(test.Session);

        Assert.That(Ended(test.Session), Is.True);
        Assert.That(test.Session.Held && !test.Session.Closed, Is.False);
    }

    // The World kicks the session an account still has before its login goes on (ChannelService.Disconnect).
    [Test]
    public void ALoginDuringTheHold_IsAnsweredAfterTheHoldEndedAndSaved() {
        (TestGameSession test, GameServer server) = Online();
        Hold(test);
        test.Session.Currency.Meso = 777;
        test.Session.Field = null; // the test's field is not made to be left

        var channel = new ChannelService(server, null!, test.Storage, null!, null!, null!);
        Task<DisconnectResponse> kick = channel.Disconnect(new DisconnectRequest { CharacterId = test.CharacterId }, null!);

        Assert.That(kick.Wait(5000), Is.True);
        Assert.That(kick.Result.Success, Is.True);
        Assert.That(kick.Result.Held, Is.True, "the login is told that nobody was playing");
        Assert.That(test.StoredMeso(), Is.EqualTo(777));
        Assert.That(server.GetSessionOrClosing(test.CharacterId, out _), Is.False);
    }

    [Test]
    public void ALoginOverAClientThatPlays_IsNotToldOfAHold() {
        (TestGameSession test, GameServer server) = Online();
        test.Session.Field = null; // the test's field is not made to be left

        var channel = new ChannelService(server, null!, test.Storage, null!, null!, null!);
        Task<DisconnectResponse> kick = channel.Disconnect(new DisconnectRequest { CharacterId = test.CharacterId }, null!);

        Assert.That(kick.Wait(5000), Is.True);
        Assert.That(kick.Result.Success, Is.True);
        Assert.That(kick.Result.Held, Is.False);
    }

    // A resume that comes after such a login finds nothing.
    [Test]
    public void AResumeAfterALogin_IsRefused() {
        (TestGameSession test, GameServer server) = Online();
        Hold(test);
        test.Session.Disconnect();
        Assert.That(Ended(test.Session), Is.True);

        GameSession next = Connection(server, ServerExtension.SessionResume);
        new ReconnectHandler().Handle(next, Request(test.Session, Code(test.Session, next)));
        Assert.That(Sent(next).Select(Convert.ToHexString), Is.EqualTo(new[] { Refused() }));
    }

    private static string Refused() => Convert.ToHexString(Maple2.Server.Game.Packets.ReconnectPacket.Refuse().ToArray());

    [Test]
    public void TheClientGetsItsSessionBack() {
        (TestGameSession test, GameServer server) = Online();
        Hold(test);
        test.TakeSent();
        FieldManager? field = test.Session.Field;

        GameSession next = Connection(server, ServerExtension.SessionResume);
        new ReconnectHandler().Handle(next, Request(test.Session, Code(test.Session, next)));

        Assert.That(test.Session.Held, Is.False);
        Assert.That(test.Session.Field, Is.SameAs(field));
        List<byte[]> sent = Sent(next);
        Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { (SendOp) 0x08, SendOp.Reconnect }));

        test.Session.Send(Maple2.Server.Game.Packets.ReconnectPacket.Success());
        Assert.That(Sent(next), Has.Count.EqualTo(1), "the session's packets do not go to its new connection");
    }

    [TestCase("code")]
    [TestCase("no code")]
    [TestCase("account")]
    [TestCase("character")]
    [TestCase("machine")]
    [TestCase("extensions")]
    public void AnotherClientsRequest_IsRefusedWithoutAReason_AndTheHoldGoesOn(string wrong) {
        (TestGameSession test, GameServer server) = Online();
        Hold(test);

        GameSession next = Connection(server, wrong == "extensions" ? [ServerExtension.SessionResume, ServerExtension.RemoteMotion] : [ServerExtension.SessionResume]);
        new ReconnectHandler().Handle(next, wrong switch {
            "code" => Request(test.Session, new byte[ResumeProof.SIZE]),
            "no code" => Request(test.Session, []),
            "account" => Request(test.Session, Code(test.Session, next), account: test.AccountId + 1),
            "character" => Request(test.Session, Code(test.Session, next), character: test.CharacterId + 1),
            "machine" => Request(test.Session, Code(test.Session, next), machine: Guid.NewGuid()),
            _ => Request(test.Session, Code(test.Session, next)),
        });

        Assert.That(Sent(next).Select(Convert.ToHexString), Is.EqualTo(new[] { Refused() }));
        Assert.That(test.Session.Held, Is.True);

        // Its own client still gets it.
        GameSession own = Connection(server, ServerExtension.SessionResume);
        new ReconnectHandler().Handle(own, Request(test.Session, Code(test.Session, own)));
        Assert.That(test.Session.Held, Is.False);
    }

    // The server has not seen the end of the old connection yet (a phone that changed its network).
    [Test]
    public void AResumeBeforeTheServerSawTheLoss_TakesTheSessionOffItsOldConnection() {
        (TestGameSession test, GameServer server) = Online();
        test.Session.Currency.Meso = 55;

        GameSession next = Connection(server, ServerExtension.SessionResume);
        new ReconnectHandler().Handle(next, Request(test.Session, Code(test.Session, next)));

        Assert.That(test.Session.Held, Is.False);
        Assert.That(Sent(next).Select(TestGameSession.Op), Does.Contain(SendOp.Reconnect));
        Assert.That(test.StoredMeso(), Is.EqualTo(55), "the loss is not saved");
        Assert.That(test.Session.Closed, Is.False);
    }

    [Test]
    public void ALossCancelsTheTrade_AndEverythingIsBack() {
        var giver = new TestGameSession();
        var taker = new TestGameSession(giver.Options);
        foreach (TestGameSession side in new[] { giver, taker }) {
            side.SetServerTable(side.ServerTableMetadata.ConstantsTable with { TradeMinMeso = 100, TradeMaxMeso = 1000000, TradeRequestDuration = 30 });
            side.Start();
        }
        Online(giver);
        giver.Session.Currency.Meso = 5000;
        var trade = new TradeManager(giver.Session, taker.Session);
        giver.Session.Trade = trade;
        taker.Session.Trade = trade;
        trade.Acknowledge(taker.Session);
        trade.Accept(taker.Session);
        new TradeHandler().Handle(giver.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(10);
            writer.WriteLong(1000);
        }));
        Assert.That(giver.Session.Currency.Meso, Is.EqualTo(4000));
        taker.TakeSent();

        Hold(giver);

        Assert.That(giver.Session.Held, Is.True);
        Assert.That(giver.Session.Trade, Is.Null);
        Assert.That(taker.Session.Trade, Is.Null);
        Assert.That(giver.Session.Currency.Meso, Is.EqualTo(5000));
        Assert.That(giver.StoredMeso(), Is.EqualTo(5000), "saved with the offer still out");
        Assert.That(taker.TakeSentOps(), Does.Contain(SendOp.Trade));
    }

    // The others' clients play on what they saw last.
    [Test]
    public void AWalkingPlayer_StandsForTheOthers() {
        (TestGameSession test, _) = Online();
        TestGameSession watcher = Watcher(test.Session);
        test.Session.Player.OnStateSync(new StateSync { State = ActorState.Walk, SubState = ActorSubState.Walk_Running, Position = new Vector3(10, 200, 300), Speed = new Vector3(5, 0, 0) });
        watcher.TakeSent();

        Hold(test);

        byte[] seen = watcher.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.UserSync);
        Assert.That(test.Session.Player.LastSync!.State, Is.EqualTo(ActorState.Idle));
        Assert.That(test.Session.Player.Position, Is.EqualTo(new Vector3(10, 200, 300)));
        Assert.That(seen, Is.Not.Empty);
    }

    [Test]
    public void AMapChange_IsHeldToo_AndShowsNobodyAPose() {
        (TestGameSession test, GameServer server) = Online();
        TestGameSession watcher = Watcher(test.Session);
        test.Session.Player.OnStateSync(new StateSync { State = ActorState.Walk, Position = new Vector3(10, 200, 300) });
        watcher.TakeSent();
        test.Session.State = SessionState.ChangeMap;

        Hold(test);
        Assert.That(watcher.TakeSentOps(), Is.Empty);
        Assert.That(test.Session.Held, Is.True);

        GameSession next = Connection(server, ServerExtension.SessionResume);
        new ReconnectHandler().Handle(next, Request(test.Session, Code(test.Session, next)));
        Assert.That(test.Session.Held, Is.False);
        Assert.That(test.Session.State, Is.EqualTo(SessionState.ChangeMap), "the client still has to answer the field it is loading");
    }

    [Test]
    public void AHeldPlayer_IsAskedForNoTrade() {
        var asker = new TestGameSession();
        var held = new TestGameSession(asker.Options);
        asker.Start();
        held.Start();
        Online(held);
        var players = (IDictionary<int, FieldPlayer>) typeof(FieldManager).GetProperty(nameof(FieldManager.Players), Any)!.GetValue(asker.Session.Field)!;
        players[held.Session.Player.ObjectId] = held.Session.Player;
        Hold(held);
        held.TakeSent();
        asker.TakeSent();

        new TradeHandler().Handle(asker.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(held.CharacterId);
        }));

        Assert.That(held.Session.Trade, Is.Null);
        Assert.That(asker.Session.Trade, Is.Null);
        Assert.That(asker.TakeSentOps(), Is.EqualTo(new[] { SendOp.Trade }));
    }

    // The original client on this server: it is offered the resume and answers with its own ResponseVersion, which ends
    // at the region. It gets the packets it got before, on its entry and while it plays, and its loss ends the session.
    // The same connection with a client that asks for the resume shows what is left out.
    [TestCase(false)]
    [TestCase(true)]
    public void TheOriginalClient_IsSentNothingNew_AndIsNotHeld(bool asks) {
        (TestGameSession test, GameServer server) = Online(agreed: false);
        GameSession session = test.Session;
        typeof(CoreSession).GetProperty(nameof(CoreSession.ExtensionsOffered))!.SetValue(session,
            typeof(GameSession).GetProperty("Offer", Any)!.GetValue(session));
        Assert.That(session.ExtensionsOffered.Has(ServerExtension.SessionResume), Is.True, "not offered");

        new ResponseVersionHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteInt((int) CoreSession.VERSION);
            writer.WriteShort(47);
            writer.WriteShort(0);
            if (asks) {
                ExtensionBlock.Write(writer, ExtensionSet.Of(ServerExtension.SessionResume));
            }
        }));
        typeof(GameSession).GetMethod("SendResumeOptions", Any)!.Invoke(session, null);
        for (int i = 0; i < 2000; i++) {
            session.Send(NoticePacket.Message("moves"));
        }

        Assert.That(session.Extensions.Has(ServerExtension.SessionResume), Is.EqualTo(asks));
        SendOp[] added = test.TakeSent().Select(TestGameSession.Op).Where(op => op != SendOp.Notice).Distinct().ToArray();
        if (asks) {
            Assert.That(added, Is.SupersetOf(new[] { SendOp.RequestKey, SendOp.Gvg, SendOp.Reconnect, SendOp.Extension }));
            return;
        }
        Assert.That(added, Is.EqualTo(new[] { SendOp.RequestKey }));
        Lose(session);
        Assert.That((session.Held, Ended(session)), Is.EqualTo((false, true)));
    }

    // The three packets the client's reconnect needs, at the end of the entry, and nothing without the extension.
    [TestCase(true)]
    [TestCase(false)]
    public void TheEntryTurnsTheClientsReconnectOn_WithTheExtensionAlone(bool agreed) {
        (TestGameSession test, _) = Online(agreed);

        typeof(GameSession).GetMethod("SendResumeOptions", Any)!.Invoke(test.Session, null);

        List<byte[]> sent = test.TakeSent();
        if (!agreed) {
            Assert.That(sent, Is.Empty);
            return;
        }
        Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.Gvg, SendOp.Reconnect, SendOp.Extension }));
        int[] options = Enumerable.Range(0, 13).Select(i => BitConverter.ToInt32(sent[0], 2 + i * 4)).ToArray();
        Assert.That(options[..3], Is.EqualTo(new[] { 1, 43, 1 }));
        Assert.That(options[4], Is.EqualTo(60), "the client gives up with the server");
        Assert.That(sent[0], Has.Length.EqualTo(2 + 13 * 4));
        Assert.That((sent[1][2], BitConverter.ToInt32(sent[1], 3)), Is.EqualTo(((byte) 0, 1)), "a context the client reconnects with");
        Assert.That(sent[2], Has.Length.EqualTo(3 + ResumeProof.KEY_SIZE));
    }

    [TestCase(ActorState.Walk, ActorState.Idle)]
    [TestCase(ActorState.PcSkill, ActorState.Idle)]
    [TestCase(ActorState.Ladder, ActorState.Ladder)]
    [TestCase(ActorState.Swim, ActorState.Swim)]
    public void TheHeldPose_StandsStill(ActorState last, ActorState shown) {
        var place = new Vector3(1, 2, 3);
        StateSync? pose = HeldPose.Of(new StateSync { State = last, Position = place, Speed = new Vector3(9, 9, 9), Rotation = 90 }, Vector3.Zero);
        Assert.That(pose!.State, Is.EqualTo(shown));
        Assert.That(pose.Position, Is.EqualTo(place));
        Assert.That(pose.Speed, Is.EqualTo(Vector3.Zero));
        Assert.That(pose.Rotation, Is.EqualTo(90));
    }

    [Test]
    public void TheHeldPose_OfAJump_IsOnTheGroundBelow() {
        var ground = new Vector3(100, 100, 0);
        Assert.That(HeldPose.Of(new StateSync { State = ActorState.Jump, Position = new Vector3(100, 100, 180) }, ground)!.Position, Is.EqualTo(ground));
        // A ground far away is not under the player.
        Assert.That(HeldPose.Of(new StateSync { State = ActorState.Fall, Position = new Vector3(100, 100, 1800) }, ground)!.Position, Is.EqualTo(new Vector3(100, 100, 1800)));
    }

    [TestCase(ActorState.Sit)]
    [TestCase(ActorState.Dead)]
    [TestCase(ActorState.Emotion)]
    public void TheHeldPose_LeavesARestingStateAsItIs(ActorState last) {
        Assert.That(HeldPose.Of(new StateSync { State = last }, Vector3.Zero), Is.Null);
    }

    // With no hold time the server does not even offer the extension.
    [TestCase(0, false)]
    [TestCase(60, true)]
    public void TheHoldTime_DecidesTheOffer(int seconds, bool offered) {
        Target.SessionHold = TimeSpan.FromSeconds(seconds);
        GameSession session = new TestGameSession().Start();
        session.WriteHello();
        Assert.That(session.ExtensionsOffered.Has(ServerExtension.SessionResume), Is.EqualTo(offered));
    }

    // GameServer.StopAsync closes every session it has, a held one too.
    [Test]
    public void TheServersStop_EndsTheHold_AndSaves() {
        (TestGameSession test, GameServer server) = Online();
        Hold(test);
        Assert.That(server.GetSession(test.CharacterId, out GameSession? found) && found == test.Session, Is.True);
        test.Session.Currency.Meso = 999;
        test.Session.Field = null; // the test's field is not made to be left

        test.Session.Dispose();

        Assert.That(test.StoredMeso(), Is.EqualTo(999));
        Assert.That(server.GetSessionOrClosing(test.CharacterId, out _), Is.False);
    }

    [Test]
    public void TheHoldEnds_WithItsTime_AndSaves() {
        (TestGameSession test, GameServer server) = Online();
        Target.SessionHold = TimeSpan.FromSeconds(1);
        Hold(test);
        test.Session.Currency.Meso = 888;
        test.Session.Field = null; // the test's field is not made to be left

        Assert.That(SpinWait.SpinUntil(() => test.Session.Closed, 5000) && Ended(test.Session), Is.True);
        Assert.That(test.StoredMeso(), Is.EqualTo(888));

        GameSession next = Connection(server, ServerExtension.SessionResume);
        new ReconnectHandler().Handle(next, Request(test.Session, Code(test.Session, next)));
        Assert.That(Sent(next).Select(Convert.ToHexString), Is.EqualTo(new[] { Refused() }));
    }

    // While the daily reset is being stored no save goes through: the loss ends the session as without the extension.
    [Test]
    public void ALossDuringTheDailyReset_IsNotHeld() {
        TimeSpan wait = GameSession.ResetWait;
        GameSession.ResetWait = TimeSpan.FromMilliseconds(100);
        try {
            (TestGameSession test, _) = Online();
            test.FailSave = _ => throw new ResetRunningException("a reset is being stored");

            Lose(test.Session);

            Assert.That(Ended(test.Session), Is.True);
            Assert.That(test.Session.Held && !test.Session.Closed, Is.False);
        } finally {
            GameSession.ResetWait = wait;
        }
    }

    // Pulling the plug saves nobody: the character is hit as before and can die.
    [Test]
    public void AHeldPlayer_TakesDamage_AndDies() {
        (TestGameSession test, _) = Online();
        FieldPlayer player = test.Session.Player;
        Stat health = player.Stats.Values[BasicAttribute.Health];
        (health.Total, health.Current) = (100, 100);
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(player, new RegenClock());
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(player, new HealthSyncClock());
        Hold(test);

        player.ConsumeHp(30);
        Assert.That(health.Current, Is.EqualTo(70));
        Assert.That(FieldPlayer.TakesDamage(player.IsDead, test.Session.Field!.FieldTick,
            (long) typeof(FieldPlayer).GetField("invincibleUntil", Any)!.GetValue(player)!), Is.True);
        player.ConsumeHp(1000);
        Assert.That(health.Current, Is.Zero);
        Assert.That(test.Session.Held && !test.Session.Closed, Is.True);
    }

    // The client comes back to the window it had open, with what the server knows of it.
    [Test]
    public void WhatThePlayerHadOpen_StaysOpen() {
        (TestGameSession test, _) = Online();
        GameSession session = test.Session;
        var storage = new StorageManager(session);
        session.Storage = storage;
        ShopManager shop = session.Shop;
        PartyManager party = session.Party;
        test.World.PlayerUpdates.Clear();

        Hold(test);

        Assert.Multiple(() => {
            Assert.That(session.Storage, Is.SameAs(storage));
            Assert.That(session.Shop, Is.SameAs(shop));
            Assert.That(session.Party, Is.SameAs(party));
            Assert.That(test.World.PlayerUpdates, Is.Empty, "the party and the friends are told of nothing");
        });
    }

    [Test]
    public void ARider_StaysOnTheMount() {
        (TestGameSession test, _) = Online();
        TestGameSession watcher = Watcher(test.Session);
        RideHitBoxTests.Mount(test, RideHitBoxTests.Ride(new Maple2.Model.Metadata.RideMetadataCollision(100f, 100f, 100f, false)), test.Session.Player.ObjectId);
        Ride? ride = test.Session.Ride.Ride;
        test.Session.Player.OnStateSync(new StateSync { State = ActorState.Ride, Position = new Vector3(10, 200, 300), Speed = new Vector3(5, 0, 0) });
        watcher.TakeSent();

        Hold(test);

        Assert.That(test.Session.Ride.Ride, Is.SameAs(ride).And.Not.Null);
        Assert.That(watcher.TakeSentOps(), Has.None.EqualTo(SendOp.ResponseRide));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AHouseAndADungeon_GoOn(bool house) {
        TestGameSession test = SyncNumberTests.Start();
        if (house) {
            test.EnterHome();
        } else {
            test.EnterDungeon(TestGameSession.DungeonRoom(23000001, 2000001));
        }
        Online(test);
        FieldManager? field = test.Session.Field;
        DungeonUserRecord? record = test.Session.Dungeon.UserRecord;

        Hold(test);

        Assert.That(test.Session.Field, Is.SameAs(field));
        Assert.That(test.Session.Dungeon.UserRecord, Is.SameAs(record));
        Assert.That(house || test.Session.Dungeon.Lobby == field, Is.True);
    }

    // What a login after a stop of the server gets back is with the World at the loss, once.
    [Test]
    public void TheLoss_GivesTheWorldTheBuffsAndCooldowns() {
        (TestGameSession test, _) = Online();
        Hold(test);
        PlayerConfigRequest save = test.World.PlayerConfigs!.Single();
        Assert.That(save.PlayerConfigCase, Is.EqualTo(PlayerConfigRequest.PlayerConfigOneofCase.Save));
        Assert.That(save.RequesterId, Is.EqualTo(test.CharacterId));
    }

    // Until the client has said whether it logs in or resumes, the connection sends nothing it would count.
    [TestCase(true, 0, true)]
    [TestCase(true, 5, false)]
    [TestCase(false, 0, false)]
    public void BeforeTheLogin_AClientOfTheExtensionIsSentNothing(bool agreed, long account, bool waits) {
        (_, GameServer server) = Online();
        GameSession next = agreed ? Connection(server, ServerExtension.SessionResume) : Connection(server);
        typeof(GameSession).GetProperty(nameof(GameSession.AccountId), Any)!.SetValue(next, account);
        Assert.That(typeof(GameSession).GetProperty("BeforeLogin", Any)!.GetValue(next), Is.EqualTo(waits));
    }

    // Somebody who read the whole of an earlier resume sends its request again: over the session held a second time, and
    // while its client plays on.
    [TestCase(true)]
    [TestCase(false)]
    public void ACopiedRequest_IsRefusedOnAnotherConnection(bool heldAgain) {
        (TestGameSession test, GameServer server) = Online();
        Hold(test);
        GameSession first = Connection(server, ServerExtension.SessionResume);
        byte[] code = Code(test.Session, first);
        new ReconnectHandler().Handle(first, Request(test.Session, code));
        Assert.That(test.Session.Held, Is.False);
        if (heldAgain) {
            typeof(CoreSession).GetMethod("LinkEnded", Any)!.Invoke(first, [true]);
            Assert.That(test.Session.Held, Is.True);
        }

        GameSession copy = Connection(server, ServerExtension.SessionResume);
        new ReconnectHandler().Handle(copy, Request(test.Session, code));

        Assert.That(Sent(copy).Select(Convert.ToHexString), Is.EqualTo(new[] { Refused() }));
        Assert.That(test.Session.Held, Is.EqualTo(heldAgain));
    }

    // However many wrong requests come from an address, the player there is still taken back.
    [Test]
    public void WrongRequests_DoNotShutTheClientOut() {
        (TestGameSession test, GameServer server) = Online();
        Hold(test);
        var handler = new ReconnectHandler();
        for (int i = 0; i < Target.LoginTriesPerAddress + 1; i++) {
            handler.Handle(Connection(server, ServerExtension.SessionResume), Request(test.Session, new byte[ResumeProof.SIZE]));
        }
        Assert.That(test.Session.Held, Is.True);

        GameSession next = Connection(server, ServerExtension.SessionResume);
        handler.Handle(next, Request(test.Session, Code(test.Session, next)));
        Assert.That(test.Session.Held, Is.False);
    }

    // A client that never sent its key could not come back: its loss ends the session at once.
    [Test]
    public void WithoutTheClientsKey_ALossIsNotHeld() {
        (TestGameSession test, _) = Online();
        var proof = new ResumeProof();
        SetGame(test.Session, "resumeProof", proof);
        proof.PublicKey();

        Lose(test.Session);

        Assert.That((Ended(test.Session), test.Session.Held), Is.EqualTo((true, false)));
    }

    // Command 5 of the client: its key (64 bytes), or no body for a close on purpose. Any other body is neither.
    [TestCase(64, true, false)]
    [TestCase(0, false, true)]
    [TestCase(1, false, false)]
    [TestCase(32, false, false)]
    [TestCase(65, false, false)]
    public void TheClientsKeyAndItsLeave_AreToldApart(int length, bool ready, bool leaves) {
        (TestGameSession test, _) = Online();
        var proof = new ResumeProof();
        SetGame(test.Session, "resumeProof", proof);
        proof.PublicKey();
        using ECDiffieHellman client = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] key = ResumeProof.Write(client.ExportParameters(false).Q);

        new ExtensionHandler().Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteBytes([.. key, 0], 0, length);
        }));

        Assert.That((proof.Ready, test.Session.Leaves), Is.EqualTo((ready, leaves)));
    }
}
