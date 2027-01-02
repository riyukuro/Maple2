using System;
using System.Linq;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Global.Service;
using Maple2.Server.Login.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;

namespace Maple2.Server.Tests.Login;

// A login of the account ends the move tokens of the client it replaces. Before, a token that client held stayed
// live: it entered a game session after the kick (which looks only at sessions the World already has) and the new
// login's select then found nothing loaded yet to end, so both played.
public class LoginEndsTokensTests {
    private sealed class FakeGlobal(long accountId) : GlobalClient {
        public override LoginResponse Login(LoginRequest request, CallOptions options) {
            return new LoginResponse { Code = LoginResponse.Types.Code.Ok, AccountId = accountId };
        }
    }

    private TestLoginSession test = null!;
    private LoginHandler handler = null!;
    private LoginSession session = null!;

    [SetUp]
    public void SetUp() {
        test = new TestLoginSession();
        handler = new LoginHandler { Global = new FakeGlobal(test.AccountId), World = test.World };
        session = test.Start(init: false);
        TestLoginSession.SetField(session, "name", "127.0.0.1:1");
    }

    [TearDown]
    public void TearDown() {
        session.Dispose();
    }

    private void Login(byte command) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.WriteUnicodeString("user");
            writer.WriteUnicodeString("pass");
            writer.WriteShort(0);
            writer.WriteBytes(new byte[16]);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteString("");
        }));
    }

    [Test]
    public void ALogin_EndsTheAccountsTokens() {
        Login(2);

        Assert.That(test.World.EndedTokens, Is.EqualTo(new[] { test.AccountId }));
        Assert.That(test.TakeSentOps(), Does.Contain(SendOp.CharacterList));
    }

    // The login's upload address carries a token of its own, the one stored for the account.
    [Test]
    public void ALogin_SendsAnUploadAddressWithItsToken() {
        Login(2);

        byte[] sent = test.TakeSent().Single(packet => BitConverter.ToUInt16(packet) == (ushort) SendOp.Ugc);
        var reader = new ByteReader(sent);
        reader.ReadShort();
        reader.ReadByte();
        string token = reader.ReadUnicodeString().Split('/')[^2];
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.IsUploadToken(test.AccountId, token), Is.True);
    }

    // The account is in game: the login kicks it, and the tokens end before the kick.
    [Test]
    public void ALoginThatKicks_EndsTheAccountsTokensToo() {
        test.World.Account = new() { AccountId = test.AccountId, CharacterId = test.CharacterId, Channel = 1 };

        Login(2);

        Assert.Multiple(() => {
            Assert.That(test.World.EndedTokens, Is.EqualTo(new[] { test.AccountId }));
            Assert.That(test.World.Disconnects.Select(request => request.CharacterId), Is.EqualTo(new[] { test.CharacterId }));
        });
    }

    // The kicked session was only held for a client that is gone: nobody was playing, so the login goes on at once.
    // One that was played is answered that the account is in game, and so is one the World could not end.
    [TestCase(true, true, true)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    public void ALoginThatEndsAHeldSession_GoesOn(bool succeeds, bool held, bool goesOn) {
        test.World.Account = new() { AccountId = test.AccountId, CharacterId = test.CharacterId, Channel = 1 };
        test.World.DisconnectSucceeds = succeeds;
        test.World.DisconnectedHeld = held;

        Login(2);

        Assert.That(test.World.Disconnects, Has.Count.EqualTo(1));
        Assert.That(test.TakeSentOps().Contains(SendOp.CharacterList), Is.EqualTo(goesOn));
    }

    // Two logins at the same moment, and the other one was quicker: in the game by the time this one asks. It went there
    // after this connection was opened, so this one goes on once that session has closed. One that was in the game before
    // is told as above, and so is one whose session is still closing.
    [TestCase(-1000, true, true)]
    [TestCase(0, true, true)]
    [TestCase(0, false, false)]
    [TestCase(60000, true, false)]
    public void ALoginBesideOneThatWasQuicker_GoesOn(int openedAfterMs, bool ended, bool goesOn) {
        test.World.Account = new() { AccountId = test.AccountId, CharacterId = test.CharacterId, Channel = 1 };
        test.World.DisconnectedEnded = ended;
        TestLoginSession.SetField(session, nameof(LoginSession.OpenedMs), Environment.TickCount64 + openedAfterMs);
        session.Server.EnteredGame(test.AccountId);

        Login(2);

        Assert.That(test.World.Disconnects, Has.Count.EqualTo(1));
        Assert.That(test.TakeSentOps().Contains(SendOp.CharacterList), Is.EqualTo(goesOn));
    }

    // A token the other login was given until it was closed ends too.
    [Test]
    public void TheOtherListIsClosed_BeforeTheTokensEnd() {
        var other = new TestLoginSession();
        LoginSession existing = other.Start(init: false);
        TestLoginSession.SetField(existing, "name", "127.0.0.1:2");
        TestLoginSession.SetField(existing, "<AccountId>k__BackingField", test.AccountId);
        session.Server.OnConnected(existing);
        bool closed = false;
        test.World.OnEndTokens = () => closed = existing.Closed;

        Login(2);

        Assert.That(closed, Is.True);
        existing.Dispose();
    }
}
