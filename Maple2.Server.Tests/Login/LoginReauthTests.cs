using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Server.Core.Network;
using Maple2.Server.Global.Service;
using Maple2.Server.Login;
using Maple2.Server.Login.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;

namespace Maple2.Server.Tests.Login;

// The client logs in once per connection (ResponseLogin, or ResponseKey on a move). A second login on a socket that
// already held an account moved the socket to the other account and left the first account's table entry naming it;
// once the socket closed, every later login of the first account got AlreadyLogin until the login server restarted.
public class LoginReauthTests {
    private sealed class FakeGlobal(long accountId) : GlobalClient {
        public override LoginResponse Login(LoginRequest request, CallOptions options) {
            return new LoginResponse { Code = LoginResponse.Types.Code.Ok, AccountId = accountId };
        }
    }

    private const long First = 7;
    private const long Second = 8;

    private TestLoginSession test = null!;
    private LoginServer server = null!;
    private LoginSession session = null!;

    [SetUp]
    public void SetUp() {
        test = new TestLoginSession();
        session = test.Start(init: false);
        server = session.Server;
        TestLoginSession.SetField(session, "name", "127.0.0.1:1");
        session.Init(First, System.Guid.NewGuid());
    }

    [TearDown]
    public void TearDown() {
        session.Dispose();
    }

    private void LoginAs(long accountId) {
        new LoginHandler { Global = new FakeGlobal(accountId), World = test.World }.Handle(session, TestGameSession.Packet(writer => {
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

    private void MoveKeyAs(long accountId) {
        new ResponseKeyHandler { World = test.World }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteLong(accountId);
            writer.WriteLong(1);
            writer.WriteBytes(new byte[16]);
        }));
    }

    private void AssertCutAndReleased() {
        session.Dispose();
        Assert.Multiple(() => {
            Assert.That(session.State, Is.EqualTo(SessionState.Disconnected));
            Assert.That(session.AccountId, Is.EqualTo(First));
            Assert.That(server.GetSession(First, out _), Is.False);
            Assert.That(server.GetSession(Second, out _), Is.False);
        });
    }

    [Test]
    public void SecondLoginOnOneSocket_CutsIt_AndReleasesTheFirstAccount() {
        LoginAs(Second);

        AssertCutAndReleased();
    }

    [Test]
    public void MoveKeyOnALoggedInSocket_CutsIt_AndReleasesTheFirstAccount() {
        MoveKeyAs(Second);

        AssertCutAndReleased();
    }

    // A move key for the same account is refused too: the socket already holds it.
    [Test]
    public void SameAccountAgainOnOneSocket_Cut() {
        MoveKeyAs(First);

        Assert.That(session.State, Is.EqualTo(SessionState.Disconnected));
        Assert.That(test.World.Arrivals, Is.Empty);
    }

    // Init of another account (any caller) moves the table entry with it.
    [Test]
    public void InitOfAnotherAccount_MovesTheEntry() {
        session.Init(Second, System.Guid.NewGuid());

        Assert.Multiple(() => {
            Assert.That(server.GetSession(First, out _), Is.False);
            Assert.That(server.GetSession(Second, out LoginSession? found) ? found : null, Is.SameAs(session));
        });
    }

    // An entry left naming a closed socket does not lock the account out: the lookup drops it.
    [Test]
    public void EntryOfAClosedSocket_NotFound() {
        var stale = test.Start(init: false);
        TestLoginSession.SetField(stale, nameof(LoginSession.Server), server);
        TestLoginSession.SetField(stale, "<AccountId>k__BackingField", Second);
        server.OnConnected(stale);
        TestLoginSession.SetField(stale, "<AccountId>k__BackingField", 0L);
        stale.Dispose();

        Assert.That(server.GetSession(Second, out _), Is.False);
    }
}
