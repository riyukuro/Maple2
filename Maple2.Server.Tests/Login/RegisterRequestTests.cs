using System;
using System.Collections.Generic;
using System.Linq;
using Grpc.Core;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Global.Service;
using Maple2.Server.Login.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using Answer = Maple2.Server.Global.Service.RegisterResponse.Types.Answer;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;
using Rule = Maple2.Server.Global.Service.RegisterResponse.Types.Rule;

namespace Maple2.Server.Tests.Login;

// The login server's side of making an account (the Register extension): who is offered it, where the password may go,
// and what goes to the World and back.
[NonParallelizable] // Target settings are process wide
public class RegisterRequestTests {
    private const string TicketUrl = "https://login.example.test:4443/login/ticket";
    private const string RegisterUrl = "https://login.example.test:4443/login/register";
    private static readonly byte[] Machine = Enumerable.Range(1, 16).Select(i => (byte) i).ToArray();

    private sealed class FakeGlobal : GlobalClient {
        public RegisterResponse Response = new();
        public RpcException? Error;
        public readonly List<RegisterRequest> Requests = [];

        public override RegisterResponse Register(RegisterRequest request, CallOptions options) {
            Assert.That(options.Deadline, Is.Not.Null);
            Requests.Add(request);
            return Error != null ? throw Error : Response;
        }
    }

    [TearDown]
    public void TearDown() {
        Target.ServerExtensions = true;
        Target.LoginTicketUrl = "";
        Target.PasswordLogin = true;
        Target.Register = RegisterMode.Login;
    }

    private static bool Offers(Session session) {
        var reader = new ByteReader(session.WriteHello().ToArray(), 19);
        return ExtensionBlock.TryRead(reader, out ExtensionSet offer) && offer.Has(ServerExtension.Register);
    }

    [TestCase(RegisterMode.Login, true)]
    [TestCase(RegisterMode.Window, true)]
    [TestCase(RegisterMode.Off, false)]
    public void ALoginConnection_OffersIt_WhenTheServerTakesRequests(RegisterMode mode, bool offered) {
        Target.Register = mode;
        LoginSession login = new TestLoginSession().Start();
        GameSession game = new TestGameSession().Start();

        bool plain = Offers(login);
        bool onGame = Offers(game);
        Target.PasswordLogin = false;
        bool noLogin = Offers(login);
        Target.LoginTicketUrl = TicketUrl;
        bool ticketOnly = Offers(login);
        Target.ServerExtensions = false;
        bool noExtensions = Offers(login);

        Assert.Multiple(() => {
            Assert.That(plain, Is.EqualTo(offered));
            Assert.That(onGame, Is.False);
            Assert.That(noLogin, Is.False, "nobody could log in with the account");
            Assert.That(ticketOnly, Is.EqualTo(offered));
            Assert.That(noExtensions, Is.False);
        });
        login.Dispose();
        game.Dispose();
    }

    private static List<string> AfterVersion(params ServerExtension[] asked) {
        var test = new TestLoginSession();
        LoginSession session = test.Start(init: false);
        session.WriteHello();
        test.TakeSent();
        Version(session, asked);
        List<string> sent = test.TakeSent().Select(Convert.ToHexString).ToList();
        session.Dispose();
        return sent;
    }

    private static void Version(LoginSession session, ServerExtension[] asked) => new ResponseVersionHandler().Handle(session, TestGameSession.Packet(writer => {
        writer.WriteInt((int) Session.VERSION);
        writer.WriteShort(47);
        writer.WriteShort(0);
        if (asked.Length > 0) {
            ExtensionBlock.Write(writer, ExtensionSet.Of(asked));
        }
    }));

    // The address goes to a client that agreed on both, before RequestLogin; everyone else gets what they got before.
    [Test]
    public void OnlyAClientThatAskedForBoth_GetsTheAddress() {
        Target.LoginTicketUrl = TicketUrl;
        string login = Convert.ToHexString(RequestPacket.Login().ToArray());
        string ticket = Convert.ToHexString(ExtensionPacket.WebLogin(TicketUrl).ToArray());
        byte[] address = ExtensionPacket.RegisterAddress(RegisterUrl).ToArray();

        Assert.Multiple(() => {
            Assert.That(AfterVersion(), Is.EqualTo(new[] { login }), "the original client");
            Assert.That(AfterVersion(ServerExtension.ChannelLoad, ServerExtension.WebLogin), Is.EqualTo(new[] { ticket, login }), "a client from before");
            Assert.That(AfterVersion(ServerExtension.Register), Is.EqualTo(new[] { login }));
            Assert.That(AfterVersion(ServerExtension.WebLogin, ServerExtension.Register), Is.EqualTo(new[] { ticket, Convert.ToHexString(address), login }));
        });
        var reader = new ByteReader(address, 0);
        Assert.Multiple(() => {
            Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.Extension));
            Assert.That(reader.ReadByte(), Is.EqualTo(10));
            Assert.That(reader.ReadByte(), Is.Zero);
            Assert.That(reader.ReadUnicodeString(), Is.EqualTo(RegisterUrl));
            Assert.That(reader.Available, Is.Zero);
        });
    }

    [TestCase("https://login.example.test/login/ticket", ExpectedResult = "https://login.example.test/login/register")]
    [TestCase("https://example.test/maple/login/ticket?a=1", ExpectedResult = "https://example.test/maple/login/register")]
    [TestCase("", ExpectedResult = "")]
    public string TheAddress_IsBesideTheTickets(string ticketUrl) {
        Target.LoginTicketUrl = ticketUrl;
        return Target.RegisterUrl;
    }

    private sealed class Harness : IDisposable {
        public readonly TestLoginSession Test = new();
        public readonly FakeGlobal Global = new();
        public readonly LoginSession Session;

        public Harness(params ServerExtension[] asked) {
            Session = Test.Start(init: false);
            TestLoginSession.SetField(Session, "name", "203.0.113.7:1");
            Session.WriteHello();
            Version(Session, asked);
            Test.TakeSent();
        }

        public static ByteReader Request() => TestGameSession.Packet(writer => {
            writer.WriteByte((byte) ExtensionCommand.Register);
            writer.WriteUnicodeString("Player");
            writer.WriteUnicodeString("a good one");
            writer.WriteUnicodeString("KR");
            writer.WriteBytes(Machine);
        });

        public List<string> Ask() {
            new ExtensionHandler { Global = Global }.Handle(Session, Request());
            return Test.TakeSent().Select(Convert.ToHexString).ToList();
        }

        public void Dispose() => Session.Dispose();
    }

    private static string[] Sent(RegisterResponse response) => [Convert.ToHexString(ExtensionPacket.RegisterAnswer(response).ToArray())];

    [Test]
    public void ARequest_GoesToTheWorld_AndItsAnswerBack() {
        using var harness = new Harness(ServerExtension.Register);
        harness.Global.Response = new RegisterResponse { Answer = Answer.NotAllowed, Rule = Rule.IdLength, Min = 3, Max = 20 };

        List<string> sent = harness.Ask();

        Assert.Multiple(() => {
            Assert.That(harness.Global.Requests, Is.EqualTo(new[] {
                new RegisterRequest {
                    Id = "Player", Password = "a good one", Region = "KR", MachineId = new Guid(Machine).ToString(), ClientIp = "203.0.113.7",
                },
            }));
            Assert.That(sent, Is.EqualTo(Sent(harness.Global.Response)));
            Assert.That(sent[0][4..], Is.EqualTo("0A01" + "0201" + "0300" + "1400"));
            Assert.That(harness.Session.AccountId, Is.Zero, "no login");
            Assert.That(harness.Test.World.EndedTokens, Is.Empty);
            Assert.That(harness.Test.World.Disconnects, Is.Empty, "no other session is touched");
        });
        Assert.That(harness.Ask(), Is.Empty, "the connection is closed");
    }

    // The password of a client that has the web login is never taken here, nor any with PASSWORD_LOGIN=false.
    [TestCase(true)]
    [TestCase(false)]
    public void APasswordThatHasAnotherWay_IsNotTaken(bool webLogin) {
        Target.LoginTicketUrl = TicketUrl;
        Target.PasswordLogin = webLogin;
        using var harness = webLogin ? new Harness(ServerExtension.WebLogin, ServerExtension.Register) : new Harness(ServerExtension.Register);

        List<string> sent = harness.Ask();

        Assert.That(sent, Is.EqualTo(Sent(new RegisterResponse { Answer = Answer.Closed })));
        Assert.That(harness.Global.Requests, Is.Empty);
    }

    [Test]
    public void AConnectionThatDidNotAgree_IsNotAnswered() {
        using var harness = new Harness(ServerExtension.ChannelLoad);
        Assert.That(harness.Ask(), Is.Empty);
        Assert.That(harness.Global.Requests, Is.Empty);
    }

    [Test]
    public void AConnectionWithAnAccount_IsCut() {
        using var harness = new Harness(ServerExtension.Register);
        harness.Session.Init(harness.Test.AccountId, Guid.NewGuid());
        harness.Test.TakeSent();
        Assert.That(harness.Ask(), Is.Empty);
        Assert.That(harness.Global.Requests, Is.Empty);
    }

    [Test]
    public void AWorldThatDoesNotAnswer_IsAFailure() {
        using var harness = new Harness(ServerExtension.Register);
        harness.Global.Error = new RpcException(new Status(StatusCode.Unavailable, ""));
        Assert.That(harness.Ask(), Is.EqualTo(Sent(new RegisterResponse { Answer = Answer.Failed })));
    }

    // The packet log and the local test capture show the length alone; other extension packets as before.
    [Test]
    public void TheLogs_DoNotShowThePassword() {
        byte[] body = Harness.Request().ReadBytes(Harness.Request().Available);
        byte[] packet = [0x00, 0x7E, .. body];
        byte[] other = [0x00, 0x7E, 0x01];
        Assert.Multiple(() => {
            Assert.That(Session.RecvText(packet), Is.EqualTo($"{packet.Length} bytes (a new account: not shown)"));
            Assert.That(Session.TstText(0x7E00, packet), Is.EqualTo($"0x7E00\t{packet.Length}\t(a new account: not shown)"));
            Assert.That(Session.RecvText(other), Is.EqualTo("00 7E 01"));
        });
    }
}
