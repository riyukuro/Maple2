using System;
using System.Collections.Generic;
using System.Linq;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Global.Service;
using Maple2.Server.Login.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Login;
using Maple2.Tools;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;

namespace Maple2.Server.Tests.Global;

// The login request of the global client's launcher platform (its 0x140dae5d0). Run with CLIENT_VERSION=12 in the
// environment.
[NonParallelizable] // Target and TestAccounts are process wide
public class LauncherLoginTests {
    private static readonly byte[] MachineId = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];

    private sealed class FakeGlobal : GlobalClient {
        public readonly List<LoginRequest> Requests = [];

        public override LoginResponse Login(LoginRequest request, CallOptions options) {
            Requests.Add(request);
            return new LoginResponse { Code = LoginResponse.Types.Code.ErrorPassword };
        }
    }

    [OneTimeSetUp]
    public void OneTimeSetUp() {
        if (!ClientVersion.IsGms2) Assert.Ignore("CLIENT_VERSION=12 needed");
    }

    private bool testAccounts;

    [SetUp]
    public void SetUp() => testAccounts = TestAccounts.Enabled;

    [TearDown]
    public void TearDown() {
        TestAccounts.Enabled = testAccounts;
        Target.PasswordLogin = true;
    }

    private static byte[] Launcher(string text, byte type = 2, long bypass = 0, string language = "EN") {
        var writer = new ByteWriter();
        writer.WriteByte(type);
        writer.WriteLong(bypass);
        writer.WriteString(text);
        writer.WriteShort(3);
        writer.WriteInt(0x0100007F);
        writer.WriteBytes(MachineId);
        writer.WriteInt(0x11223344);
        writer.WriteInt(0x55667788);
        writer.WriteString(language);
        writer.WriteByte(1);
        return writer.ToArray();
    }

    private static byte[] Typed(string user, string password, bool tail) {
        var writer = new ByteWriter();
        writer.WriteByte(1);
        writer.WriteUnicodeString(user);
        writer.WriteUnicodeString(password);
        writer.WriteShort(7);
        writer.WriteBytes(MachineId);
        if (tail) {
            writer.WriteInt(9);
            writer.WriteInt(3);
            writer.WriteString("EN");
        }
        return writer.ToArray();
    }

    private static ResponseLoginData Read(byte[] bytes) {
        var reader = new ByteReader(bytes, 0);
        ResponseLoginData data = ResponseLoginData.Read(reader);
        Assert.That(reader.Position, Is.EqualTo(bytes.Length));
        return data;
    }

    [TestCase("someone", 0L, "EN")]
    [TestCase("a", 0x1122334455667788L, "DE")]
    [TestCase("", 0L, "EN")]
    [TestCase("someone", 0L, "")]
    public void TheLauncherForm_NamesTheAccount(string name, long bypass, string language) {
        Assert.That(Read(Launcher(name, 2, bypass, language)),
            Is.EqualTo(new ResponseLoginData(2, name, "", 3, new Guid(MachineId), 0x11223344, 0x55667788, language)));
    }

    [Test]
    public void TheLauncherForm_WithALoginTicket() {
        Assert.That(Read(Launcher("m2t.abcDEF-_0123")),
            Is.EqualTo(new ResponseLoginData(2, "", "", 3, new Guid(MachineId), 0x11223344, 0x55667788, "EN", "m2t.abcDEF-_0123")));
    }

    [TestCase("someone", "secret")]
    [TestCase("a", "b")]
    [TestCase("", "")]
    public void ATypedLogin_WithAndWithoutItsTail(string user, string password) {
        Assert.Multiple(() => {
            Assert.That(Read(Typed(user, password, true)), Is.EqualTo(new ResponseLoginData(1, user, password, 7, new Guid(MachineId), 9, 3, "EN")));
            Assert.That(Read(Typed(user, password, false)), Is.EqualTo(new ResponseLoginData(1, user, password, 7, new Guid(MachineId), 0, 0, "")));
        });
    }

    // What the client is told, and what the account server was asked.
    private static (byte Code, List<LoginRequest> Asked) Login(byte[] body) {
        var test = new TestLoginSession();
        var global = new FakeGlobal();
        LoginSession session = test.Start(init: false);
        try {
            TestLoginSession.SetField(session, "name", "127.0.0.1:1");
            new LoginHandler { Global = global, World = test.World }.Handle(session, new BoundedPacketReader(new ByteReader(body, 0), body.Length));
            return (test.TakeSent().Single()[2], global.Requests);
        } finally {
            session.Dispose();
        }
    }

    [TestCase("", false)]
    [TestCase("", true)]
    [TestCase("   ", true)]
    public void NoName_IsNoAccount_OnATestServerEither(string name, bool testServer) {
        TestAccounts.Enabled = testServer;
        foreach (byte[] body in new[] { Launcher(name), Typed(name, "secret", true) }) {
            (byte code, List<LoginRequest> asked) = Login(body);
            Assert.That((code, asked.Count), Is.EqualTo(((byte) LoginResponse.Types.Code.ErrorId, 0)));
        }
    }

    [Test]
    public void AName_IsAskedForWithoutAPassword_ATicketAsATicket() {
        (_, List<LoginRequest> name) = Login(Launcher("someone"));
        (_, List<LoginRequest> ticket) = Login(Launcher("m2t.abc"));
        Assert.Multiple(() => {
            Assert.That((name.Single().Username, name.Single().Password, name.Single().Ticket), Is.EqualTo(("someone", "", "")));
            Assert.That((ticket.Single().Username, ticket.Single().Ticket), Is.EqualTo(("", "m2t.abc")));
        });
    }

    // The publisher's own ticket is far longer than a name. PASSWORD_LOGIN=false takes login tickets only.
    [Test]
    public void AForeignTicket_AndANameWhereOnlyTicketsGo_AreRefused() {
        (byte foreign, List<LoginRequest> asked) = Login(Launcher(new string('x', ResponseLoginData.MaxLauncherName + 1)));
        Target.PasswordLogin = false;
        (byte named, List<LoginRequest> askedNamed) = Login(Launcher("someone"));
        Assert.Multiple(() => {
            Assert.That((foreign, asked.Count), Is.EqualTo(((byte) LoginResponse.Types.Code.ErrorPassport, 0)));
            Assert.That((named, askedNamed.Count), Is.EqualTo(((byte) LoginResponse.Types.Code.ErrorPassport, 0)));
        });
    }
}
