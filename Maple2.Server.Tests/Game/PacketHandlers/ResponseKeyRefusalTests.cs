using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The entry to a game server (ResponseKey) that the server refuses after the world let it in: the character does not
// load, say. The refusal was answered twice, by EnterServer and again by the handler, so the client showed its move
// error box twice before the connection closed.
[NonParallelizable] // Log.Logger is process wide
public class ResponseKeyRefusalTests {
    private TestGameSession test = null!;
    private GameSession session = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        session = test.Start();
        // The server's session tables EnterServer adds the session to (ResetSaveTests).
        object server = typeof(GameSession).GetField("server", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(session)!;
        Type gameServer = typeof(Maple2.Server.Game.GameServer);
        gameServer.GetField("mutex", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(server, new object());
        gameServer.GetField("connectingSessions", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(server, new HashSet<GameSession>());
        gameServer.GetField("sessions", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(server, new System.Collections.Concurrent.ConcurrentDictionary<long, GameSession>());
        // The key comes on a new socket, which holds no account yet (a second key on a logged-in one is cut).
        typeof(Maple2.Server.Core.Network.Session).GetProperty(nameof(Maple2.Server.Core.Network.Session.AccountId), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(session, 0L);
    }

    [TearDown]
    public void TearDown() {
        session.Dispose();
    }

    private bool Ended => (int) typeof(Maple2.Server.Core.Network.Session).GetField("disconnecting", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(session)! == 1;

    [Test]
    public void ARefusedEntry_IsAnsweredOnce() {
        // A character the world names that is not stored: the load fails.
        test.World.MigrateInAnswer = new MigrateInResponse { CharacterId = test.CharacterId + 1000, Channel = 1, MapId = 2000023 };
        test.TakeSent();

        new ResponseKeyHandler { World = test.World }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteLong(test.AccountId);
            writer.WriteLong(77);
            writer.WriteBytes(Guid.NewGuid().ToByteArray());
        }));

        bool ended = Ended; // read before TakeSent, which opens the session again
        Assert.Multiple(() => {
            Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.MoveResult }));
            Assert.That(ended, Is.True);
        });
    }

    // A World that hangs at the entry: the client's own text for it, once, and the close.
    [TestCase(StatusCode.DeadlineExceeded)]
    [TestCase(StatusCode.Unavailable)]
    public void AWorldThatDoesNotAnswer_IsNamed(StatusCode status) {
        test.World.MigrateInFault = new RpcException(new Status(status, "hangs"));
        test.TakeSent();
        new ResponseKeyHandler { World = test.World }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteLong(test.AccountId);
            writer.WriteLong(77);
            writer.WriteBytes(Guid.NewGuid().ToByteArray());
        }));
        bool ended = Ended;
        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
                Convert.ToHexString(Maple2.Server.Core.Packets.MigrationPacket.MoveResult(Maple2.Model.Error.MigrationError.s_move_err_no_server).ToArray()),
            }));
            Assert.That(ended, Is.True);
        });
    }

    private void Key(ResponseKeyHandler handler, long accountId, ulong token, Guid machine) {
        // Each try of the client is a new socket, which holds no account yet.
        typeof(Maple2.Server.Core.Network.Session).GetProperty(nameof(Maple2.Server.Core.Network.Session.AccountId), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(session, 0L);
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteLong(accountId);
            writer.Write<ulong>(token);
            writer.Write<Guid>(machine);
        }));
    }

    private static string Hex(Maple2.PacketLib.Tools.ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    // The original client connects again on its own with the same token (five times, 10 s apart). The first try used
    // the token up, so the second one read "Invalid token" instead of the reason.
    [Test]
    public void TheClientsNextTry_GetsTheSameAnswer_AndOnlyItsOwn() {
        Guid machine = Guid.NewGuid();
        var handler = new ResponseKeyHandler { World = test.World };
        test.World.MigrateInAnswer = new MigrateInResponse { CharacterId = test.CharacterId + 1000, Channel = 1, MapId = 2000023 };
        test.TakeSent();
        Key(handler, test.AccountId, 77, machine);
        string[] first = test.TakeSent().Select(Convert.ToHexString).ToArray();

        // The World's word on a used token from now on.
        test.World.MigrateInFault = new RpcException(new Status(StatusCode.Unauthenticated, "used token"));
        Key(handler, test.AccountId, 77, machine);
        bool ended = Ended;
        string[] second = test.TakeSent().Select(Convert.ToHexString).ToArray();
        int asked = test.World.MigrateIns.Count;
        Key(handler, test.AccountId + 1, 77, machine);
        string[] otherAccount = test.TakeSent().Select(Convert.ToHexString).ToArray();
        Key(handler, test.AccountId, 77, Guid.NewGuid());
        string[] otherMachine = test.TakeSent().Select(Convert.ToHexString).ToArray();
        Key(handler, test.AccountId, 78, machine);
        string[] otherToken = test.TakeSent().Select(Convert.ToHexString).ToArray();

        string late = Hex(Maple2.Server.Core.Packets.MigrationPacket.MoveResult(Maple2.Model.Error.MigrationError.s_move_err_ExpireEnterTime));
        Assert.Multiple(() => {
            Assert.That(first, Has.Length.EqualTo(1));
            Assert.That(second, Is.EqualTo(first));
            Assert.That(ended, Is.True);
            Assert.That(asked, Is.EqualTo(1), "a used token is not asked for again");
            Assert.That(otherAccount, Is.EqualTo(new[] { late }));
            Assert.That(otherMachine, Is.EqualTo(new[] { late }));
            Assert.That(otherToken, Is.EqualTo(new[] { late }));
            Assert.That(test.World.MigrateIns, Has.Count.EqualTo(4));
        });
    }

    // No field at all (a server without its navmesh files): a player who picked the character reads whom to tell, once
    // and back in the login screen (the notice that disconnects: after a plain one the client tries again, shows it each
    // time and ends itself); a move between servers, whose scene drops a notice, keeps the client's own box.
    [TestCase(true)]
    [TestCase(false)]
    public void NoFieldToEnter_IsSaidInWords_InTheCharacterSelect(bool select) {
        test.TakeSent();
        bool entered = session.RefuseEntry(Maple2.Model.Error.MigrationError.s_move_err_default, "no field", select,
            Maple2.Server.Game.Util.EntryNotices.NoField(52000065));

        string expected = select
            ? Hex(Maple2.Server.Core.Packets.NoticePacket.Disconnect(new Maple2.Model.Game.InterfaceText(Maple2.Server.Game.Util.EntryNotices.NoField(52000065))))
            : Hex(Maple2.Server.Core.Packets.MigrationPacket.MoveResult(Maple2.Model.Error.MigrationError.s_move_err_default));
        Assert.Multiple(() => {
            Assert.That(entered, Is.False);
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { expected }));
            Assert.That(session.EntryRefusal?.Reason, Is.EqualTo("no field"));
            Assert.That(Hex(session.EntryRefusal!.Value.Answer), Is.EqualTo(expected), "what the client's next tries get");
        });
    }

    [Test]
    public void ARefusedEntry_IsForgotten_AfterTheClientsTries() {
        var refused = new Maple2.Server.Game.Util.RefusedEntries(TimeSpan.FromSeconds(120));
        Guid machine = Guid.NewGuid();
        DateTime start = DateTime.UnixEpoch;
        refused.Add(77, 1, machine, new Maple2.PacketLib.Tools.ByteWriter(), "no field", start);

        Assert.Multiple(() => {
            Assert.That(refused.TryGet(77, 1, machine, start.AddSeconds(110), out _, out string reason), Is.True);
            Assert.That(reason, Is.EqualTo("no field"));
            Assert.That(refused.TryGet(77, 1, machine, start.AddSeconds(120), out _, out _), Is.False);
        });
        refused.Add(78, 1, machine, new Maple2.PacketLib.Tools.ByteWriter(), "no field", start.AddSeconds(120));
        Assert.That(refused.Count, Is.EqualTo(1));
    }

    // An account has one refused entry, its newest: a player who enters again and again does not fill the memory.
    [Test]
    public void ARefusedEntry_ReplacesTheAccountsOlderOne() {
        var refused = new Maple2.Server.Game.Util.RefusedEntries(TimeSpan.FromSeconds(120));
        Guid machine = Guid.NewGuid();
        DateTime now = DateTime.UnixEpoch;
        refused.Add(70, 2, machine, new Maple2.PacketLib.Tools.ByteWriter(), "another account", now);
        for (ulong token = 100; token < 200; token++) {
            refused.Add(token, 1, machine, new Maple2.PacketLib.Tools.ByteWriter(), $"token {token}", now);
        }

        Assert.Multiple(() => {
            Assert.That(refused.Count, Is.EqualTo(2));
            Assert.That(refused.TryGet(199, 1, machine, now, out _, out string reason), Is.True);
            Assert.That(reason, Is.EqualTo("token 199"));
            Assert.That(refused.TryGet(70, 2, machine, now, out _, out _), Is.True);
        });
    }

    private ResponseKeyHandler LoggedHandler(List<Serilog.Events.LogEvent> lines) {
        Serilog.ILogger before = Serilog.Log.Logger;
        try {
            Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger(); // the handler takes it when made
            return new ResponseKeyHandler { World = test.World };
        } finally {
            Serilog.Log.Logger = before;
        }
    }

    // Tokens are free to make up: a client that sends them in a loop does not fill the log.
    [Test]
    public void MadeUpTokens_DoNotFloodTheLog() {
        var lines = new List<Serilog.Events.LogEvent>();
        ResponseKeyHandler handler = LoggedHandler(lines);
        test.World.MigrateInFault = new RpcException(new Status(StatusCode.Unauthenticated, "unknown token"));
        for (ulong token = 1; token <= 100; token++) {
            Key(handler, test.AccountId, token, Guid.NewGuid());
        }

        // A minute that ends inside the loop starts a second set of lines.
        Assert.That(lines, Has.Count.InRange(1, 2 * Maple2.Server.Core.Network.RefusalLogLimiter.Lines));
        Assert.That(lines.Select(line => line.RenderMessage()), Has.None.Contains("LOGIN USER"));
    }

    // An entry the session refuses is logged by the session, with its reason; the handler adds no second line.
    [Test]
    public void AnEntryTheSessionRefused_GetsNoSecondLineFromTheHandler() {
        var lines = new List<Serilog.Events.LogEvent>();
        ResponseKeyHandler handler = LoggedHandler(lines);
        test.World.MigrateInAnswer = new MigrateInResponse { CharacterId = test.CharacterId + 1000, Channel = 1, MapId = 2000023 };
        // The session's own lines go to the same list.
        typeof(Maple2.Server.Core.Network.Session).GetField("Logger", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!
            .SetValue(session, new Serilog.LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger());
        Key(handler, test.AccountId, 77, Guid.NewGuid());

        string[] warnings = lines.Where(line => line.Level >= Serilog.Events.LogEventLevel.Warning).Select(line => line.RenderMessage()).ToArray();
        Assert.That(warnings, Has.Length.EqualTo(1), string.Join("\n", warnings));
        Assert.That(warnings[0], Does.StartWith("Failed to load player"));
    }

    // The World's no to a token is a normal refusal: one line with its case, no stack trace, no token. The client gets one
    // answer for all: another one for a live token of someone else told whoever sent it that the token is live.
    [TestCase(StatusCode.Unauthenticated)]
    [TestCase(StatusCode.PermissionDenied)]
    [TestCase(StatusCode.FailedPrecondition)]
    public void ARefusedToken_IsOneLineWithItsCase(StatusCode status) {
        var lines = new List<Serilog.Events.LogEvent>();
        ResponseKeyHandler handler = LoggedHandler(lines);
        test.World.MigrateInFault = new RpcException(new Status(status, "the case"));
        test.TakeSent();
        Key(handler, test.AccountId, 7788990011, Guid.NewGuid());

        Serilog.Events.LogEvent[] warnings = lines.Where(line => line.Level >= Serilog.Events.LogEventLevel.Warning).ToArray();
        Assert.Multiple(() => {
            Assert.That(warnings, Has.Length.EqualTo(1));
            Assert.That(warnings[0].Exception, Is.Null);
            Assert.That(warnings[0].RenderMessage(), Does.Contain("the case"));
            Assert.That(lines.Select(line => line.RenderMessage()), Has.None.Contains("7788990011"));
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
                Hex(Maple2.Server.Core.Packets.MigrationPacket.MoveResult(Maple2.Model.Error.MigrationError.s_move_err_ExpireEnterTime)),
            }));
        });
    }

    private sealed class Lines(List<Serilog.Events.LogEvent> lines) : Serilog.Core.ILogEventSink {
        public void Emit(Serilog.Events.LogEvent logEvent) {
            lock (lines) {
                lines.Add(logEvent);
            }
        }
    }

    // A returner (40 days away, KR 180005's 30) whose gift rows the database refuses: the load's transaction is
    // rolled back and the entry refused (GameSession.EnterServer), so neither the gift's mail nor its time is kept
    // and the load is not let in without them.
    [Test]
    public void ReturnerGiftNotStored_RefusesTheEntry() {
        using (var context = new Ms2Context(test.Options)) {
            Maple2.Database.Model.Character row = context.Character.Single(character => character.Id == test.CharacterId);
            context.Entry(row).Property(character => character.LastModified).CurrentValue = DateTime.UtcNow.AddDays(-40);
            context.SaveChanges();
        }
        test.Register(TestGameSession.Metadata(20303031));
        test.AddEvent(180005, GameEventType.ReturnUserYearRound, new ReturnUserYearRound(170531001, new RewardItem(20303031, 1, 1), 30, 90));
        object stats = typeof(TestGameSession).GetField("stats", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(test)!;
        typeof(GameSession).GetProperty(nameof(GameSession.ItemStatsCalc))!.SetValue(session, stats);
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.AccountEventValue>().Any(entry => entry.State == EntityState.Added);
        test.World.MigrateInAnswer = new MigrateInResponse { CharacterId = test.CharacterId, Channel = 1, MapId = 2000023 };
        test.TakeSent();

        new ResponseKeyHandler { World = test.World }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteLong(test.AccountId);
            writer.WriteLong(77);
            writer.WriteBytes(Guid.NewGuid().ToByteArray());
        }));

        bool ended = Ended;
        test.FailSave = null;
        Assert.Multiple(() => {
            Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.MoveResult }));
            Assert.That(ended, Is.True);
            Assert.That(test.Errors, Has.Some.Contains("Returner gift"));
        });
        // The in-memory store keeps no transaction, so the mail made before the refused time stays there; the gift
        // time (the write refused) is not stored.
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.GetAccountEventValues(test.AccountId), Is.Empty);
    }
}
