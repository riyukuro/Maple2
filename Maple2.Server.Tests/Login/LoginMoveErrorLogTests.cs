using System;
using System.Collections.Generic;
using System.Linq;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Server.Login.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Service;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Login;

// A login to the game refused with s_move_err_default ("An unknown error has occurred", code 255) leaves one log line
// of level Warning or above with the character's id; the way back to the login server, whose character is not known
// there, names the account.
[NonParallelizable] // Log.Logger is process wide
public class LoginMoveErrorLogTests {
    private sealed class Sink : ILogEventSink {
        public readonly List<LogEvent> Events = [];
        public void Emit(LogEvent logEvent) {
            lock (Events) {
                Events.Add(logEvent);
            }
        }
    }

    private ILogger before = null!;
    private Sink log = null!;
    private TestLoginSession test = null!;
    private CharacterManagementHandler handler = null!;
    private LoginSession session = null!;

    [SetUp]
    public void SetUp() {
        before = Log.Logger;
        log = new Sink();
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(log).CreateLogger(); // before the handlers, which take it when made
        test = new TestLoginSession();
        var words = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        handler = new CharacterManagementHandler {
            World = test.World, GameStorage = test.Storage, BanWordStorage = new BanWordStorage(words),
            ItemMetadata = null!, TableMetadata = test.Rows.TableMetadata, ServerTableMetadata = test.Rows.ServerTableMetadata,
        };
        session = test.Start();
        log.Events.Clear();
    }

    [TearDown]
    public void TearDown() {
        session.Dispose();
        Log.Logger = before;
    }

    private void Select(long characterId) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(characterId);
            writer.WriteShort(0);
        }));
    }

    private void AssertLogged(string property, long id, string text) {
        LogEvent[] lines = log.Events.Where(line => line.Level >= LogEventLevel.Warning).ToArray();
        Assert.That(lines, Has.Length.EqualTo(1), string.Join("\n", lines.Select(line => line.RenderMessage())));
        Assert.Multiple(() => {
            Assert.That(lines[0].Properties.GetValueOrDefault(property)?.ToString(), Is.EqualTo(id.ToString()), lines[0].RenderMessage());
            Assert.That(lines[0].RenderMessage(), Does.Contain(text));
        });
    }

    [Test]
    public void AnUnknownCharacter() {
        Select(test.CharacterId + 1000);

        AssertLogged("CharacterId", test.CharacterId + 1000, "has no character");
    }

    [Test]
    public void ACharacterInDeleteWait() {
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.UpdateDelete(test.AccountId, test.CharacterId, DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds()), Is.True);
        }

        Select(test.CharacterId);

        AssertLogged("CharacterId", test.CharacterId, "waiting for deletion");
    }

    [Test]
    public void ABadChannelAddress() {
        test.World.MigrateOutAddress = "";

        Select(test.CharacterId);

        AssertLogged("CharacterId", test.CharacterId, "address");
    }

    [Test]
    public void ARefusalOfTheWorld() {
        test.World.MigrateOutError = new RpcException(new Status(StatusCode.Internal, "Broken"));

        Select(test.CharacterId);

        AssertLogged("CharacterId", test.CharacterId, "refused");
    }

    [Test]
    public void TheWayBackToTheLoginServer() {
        var owner = new TestLoginSession();
        LoginSession fresh = owner.Start(init: false);
        log.Events.Clear();

        new ResponseKeyHandler { World = new RefusingWorld() }.Handle(fresh, TestGameSession.Packet(writer => {
            writer.WriteLong(test.AccountId);
            writer.WriteLong(1234);
            writer.WriteBytes(Guid.NewGuid().ToByteArray());
        }));

        AssertLogged("AccountId", test.AccountId, "no such token");
        // The same answer as for a token that ran out: the client does not learn that this one is live.
        Assert.That(owner.TakeSent().Select(Convert.ToHexString), Has.Some.EqualTo(Convert.ToHexString(
            Maple2.Server.Core.Packets.MigrationPacket.MoveResult(Maple2.Model.Error.MigrationError.s_move_err_ExpireEnterTime).ToArray())));
        fresh.Dispose();
    }

    private sealed class RefusingWorld : Maple2.Server.World.Service.World.WorldClient {
        public override MigrateInResponse MigrateIn(MigrateInRequest request, CallOptions options) =>
            throw new RpcException(new Status(StatusCode.PermissionDenied, "no such token"));
    }
}
