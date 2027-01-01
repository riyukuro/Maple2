using System;
using System.Reflection;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// A game server socket takes only the login's ops (the version answer, the key or reconnect, the heartbeat and time
// syncs) until its login has made the player; every other op is dropped, and a field handler without a field never
// runs. A second key on a socket in game is cut.
public class PreLoginPacketTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class Inline : PacketHandler<GameSession> {
        private readonly RecvOp op;
        public int Handled;
        public Inline(RecvOp op) => this.op = op;
        public override RecvOp OpCode => op;
        public override void Handle(GameSession session, IByteReader packet) => Handled++;
    }

    private sealed class FieldRecorder : FieldPacketHandler {
        public override RecvOp OpCode => RecvOp.RequestQuit;
        public int Handled;
        public override void Handle(GameSession session, IByteReader packet) => Handled++;
    }

    // A socket that connected and has not logged in: no account, no player, no field.
    internal static GameSession NotLoggedIn(TestGameSession test) {
        GameSession session = test.Start();
        typeof(GameSession).GetField("preMigrationSaved", Any)!.SetValue(session, false);
        typeof(Session).GetProperty(nameof(Session.AccountId), Any)!.SetValue(session, 0L);
        typeof(GameSession).GetField("<Player>k__BackingField", Any)!.SetValue(session, null);
        session.Field = null;
        return session;
    }

    private static ByteReader Op(RecvOp op) => TestGameSession.Packet(writer => writer.WriteShort((short) op));

    [Test]
    public void BeforeLogin_GameOpsDropped_LoginOpsTaken() {
        var test = new TestGameSession();
        GameSession session = NotLoggedIn(test);
        var meso = new Inline(RecvOp.MesoMarket);
        var banword = new Inline(RecvOp.DynamicBanword);
        var heartbeat = new Inline(RecvOp.ResponseHeartbeat);
        var version = new Inline(RecvOp.ResponseVersion);
        var quit = new FieldRecorder();
        var router = new PacketRouter<GameSession>(new PacketHandler<GameSession>[] { meso, banword, heartbeat, version, quit });

        foreach (RecvOp op in new[] { RecvOp.MesoMarket, RecvOp.DynamicBanword, RecvOp.RequestQuit, RecvOp.ResponseHeartbeat, RecvOp.ResponseVersion }) {
            router.OnPacket(session, Op(op));
        }
        Assert.Multiple(() => {
            Assert.That(meso.Handled, Is.Zero);
            Assert.That(banword.Handled, Is.Zero);
            Assert.That(quit.Handled, Is.Zero);
            Assert.That(heartbeat.Handled, Is.EqualTo(1));
            Assert.That(version.Handled, Is.EqualTo(1));
        });
    }

    [Test]
    public void LoggedIn_GameOpsTaken() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        typeof(GameSession).GetField("preMigrationSaved", Any)!.SetValue(session, false);
        var meso = new Inline(RecvOp.MesoMarket);
        var router = new PacketRouter<GameSession>(new PacketHandler<GameSession>[] { meso });
        router.OnPacket(session, Op(RecvOp.MesoMarket));
        Assert.That(meso.Handled, Is.EqualTo(1));
    }

    [Test]
    public void FieldHandler_WithoutAField_NotRunInline() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        session.Field = null;
        var quit = new FieldRecorder();
        Assert.That(quit.TryHandleDeferred(session, Op(RecvOp.RequestQuit)), Is.True);
        Assert.That(quit.Handled, Is.Zero);
    }

    [Test]
    public void SecondKey_OnASocketInGame_CutBeforeTheWorldIsAsked() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        // No World client: a key that reached the login would throw.
        var handler = new ResponseKeyHandler { World = null! };
        ByteReader packet = TestGameSession.Packet(writer => {
            writer.WriteLong(test.AccountId);
            writer.WriteLong(1);
            writer.Write(Guid.NewGuid());
        });
        Assert.DoesNotThrow(() => handler.Handle(session, packet));
    }
}
