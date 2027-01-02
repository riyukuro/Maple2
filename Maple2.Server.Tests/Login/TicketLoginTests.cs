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
using Serilog;
using Serilog.Core;
using Serilog.Events;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;

namespace Maple2.Server.Tests.Login;

// The login server's side of the web login: a login connection offers the WebLogin extension when the ticket endpoint
// is set and sends its address before RequestLogin to a client that agreed; a ResponseLogin in the ticket form (the
// client's WriteLoginB, the ticket in the id's place) logs in with the ticket; PASSWORD_LOGIN=false refuses a password.
[NonParallelizable] // Target settings are process wide
public class TicketLoginTests {
    private const string Url = "https://login.example.test:4443/login/ticket";

    private sealed class FakeGlobal : GlobalClient {
        public LoginResponse Response = new();
        public readonly List<LoginRequest> Requests = [];

        public override LoginResponse Login(LoginRequest request, CallOptions options) {
            Requests.Add(request);
            return Response;
        }
    }

    [TearDown]
    public void TearDown() {
        Target.ServerExtensions = true;
        Target.LoginTicketUrl = "";
        Target.PasswordLogin = true;
    }

    private static void RetailVersion(ByteWriter writer) {
        writer.WriteInt((int) Session.VERSION);
        writer.WriteShort(47);
        writer.WriteShort(0);
    }

    private static ExtensionSet Offer(Session session) {
        byte[] hello = session.WriteHello().ToArray();
        var reader = new ByteReader(hello, 19);
        return ExtensionBlock.TryRead(reader, out ExtensionSet offer) ? offer : ExtensionSet.Empty;
    }

    [Test]
    public void ALoginConnection_OffersWebLogin_OnlyWithTheEndpoint() {
        var test = new TestLoginSession();
        LoginSession session = test.Start();

        ExtensionSet without = Offer(session);
        Target.LoginTicketUrl = Url;
        ExtensionSet with = Offer(session);
        Target.ServerExtensions = false;
        ExtensionSet off = Offer(session);

        Assert.Multiple(() => {
            Assert.That(without.Has(ServerExtension.WebLogin), Is.False);
            Assert.That(with.Has(ServerExtension.WebLogin), Is.True);
            Assert.That(with.Has(ServerExtension.ChannelLoad), Is.True);
            Assert.That(with.Has(ServerExtension.DesignLabScript), Is.False, "a game connection's");
            Assert.That(off, Is.EqualTo(ExtensionSet.Empty));
        });
        session.Dispose();
    }

    [Test]
    public void AGameConnection_NeverOffersWebLogin() {
        Target.LoginTicketUrl = Url;
        GameSession session = new TestGameSession().Start();

        ExtensionSet offer = Offer(session);

        Assert.That(offer.Has(ServerExtension.WebLogin), Is.False);
        Assert.That(offer, Is.EqualTo(ExtensionSet.Of(
            ServerExtension.ChannelLoad, ServerExtension.RemoteMotion, ServerExtension.SessionResume, ServerExtension.PacketCompression,
            ServerExtension.SeamlessChannel, ServerExtension.BalanceTables, ServerExtension.DesignLabScript, ServerExtension.ServerRestart, ServerExtension.ServerRates)));
        session.Dispose();
    }

    // A client that asked for web login gets the endpoint's address right before RequestLogin.
    [Test]
    public void AClientThatAsked_GetsTheAddressBeforeRequestLogin() {
        Target.LoginTicketUrl = Url;
        var test = new TestLoginSession();
        LoginSession session = test.Start();
        session.WriteHello();
        test.TakeSent();

        new ResponseVersionHandler().Handle(session, TestGameSession.Packet(writer => {
            RetailVersion(writer);
            ExtensionBlock.Write(writer, ExtensionSet.Of(ServerExtension.ChannelLoad, ServerExtension.WebLogin));
        }));
        List<byte[]> sent = test.TakeSent();

        Assert.Multiple(() => {
            Assert.That(session.Extensions.Has(ServerExtension.WebLogin), Is.True);
            Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] {
                Convert.ToHexString(ExtensionPacket.WebLogin(Url).ToArray()),
                Convert.ToHexString(RequestPacket.Login().ToArray()),
            }));
            var reader = new ByteReader(sent[0], 0);
            Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.Extension));
            Assert.That(reader.Read<ExtensionCommand>(), Is.EqualTo(ExtensionCommand.WebLogin));
            Assert.That(reader.ReadUnicodeString(), Is.EqualTo(Url));
            Assert.That(reader.Available, Is.Zero);
        });
        session.Dispose();
    }

    // The original client (no block) and a client that asked only for the channel load get RequestLogin alone, as
    // before, with the endpoint set.
    [TestCase(false)]
    [TestCase(true)]
    public void AClientThatDidNotAsk_GetsOnlyRequestLogin(bool channelLoadOnly) {
        Target.LoginTicketUrl = Url;
        var test = new TestLoginSession();
        LoginSession session = test.Start();
        session.WriteHello();
        test.TakeSent();

        new ResponseVersionHandler().Handle(session, TestGameSession.Packet(writer => {
            RetailVersion(writer);
            if (channelLoadOnly) {
                ExtensionBlock.Write(writer, ExtensionSet.Of(ServerExtension.ChannelLoad));
            }
        }));

        Assert.Multiple(() => {
            Assert.That(session.Extensions.Has(ServerExtension.WebLogin), Is.False);
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(RequestPacket.Login().ToArray()) }));
        });
        session.Dispose();
    }

    private sealed class Harness : IDisposable {
        public readonly TestLoginSession Test = new();
        public readonly FakeGlobal Global = new();
        public readonly LoginHandler Handler;
        public readonly LoginSession Session;

        public Harness() {
            Global.Response = new LoginResponse { Code = LoginResponse.Types.Code.Ok, AccountId = Test.AccountId };
            Handler = new LoginHandler { Global = Global, World = Test.World };
            Session = Test.Start(init: false);
            TestLoginSession.SetField(Session, "name", "127.0.0.1:1");
        }

        // WriteLoginB (commonfiles/classobject.cpp:147): the ticket in the id's place, the hardware id string in the
        // password's, short login type, int value, 16 bytes machine id, int machine value, int client value.
        public void TicketForm(byte command, string ticket) => Handler.Handle(Session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.WriteUnicodeString(ticket);
            writer.WriteUnicodeString("");
            writer.WriteShort(0);
            writer.WriteInt(0);
            writer.WriteBytes(Enumerable.Range(1, 16).Select(i => (byte) i).ToArray());
            writer.WriteInt(0);
            writer.WriteInt(0);
        }));

        public void PasswordForm(byte command, string user = "user", string password = "pass") => Handler.Handle(Session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.WriteUnicodeString(user);
            writer.WriteUnicodeString(password);
            writer.WriteShort(0);
            writer.WriteBytes(new byte[16]);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteString("");
        }));

        public void Dispose() => Session.Dispose();
    }

    [TestCase((byte) 1)]
    [TestCase((byte) 2)]
    public void TheTicketForm_LogsInWithTheTicket(byte command) {
        using var harness = new Harness();

        harness.TicketForm(command, "m2t.TICKET");

        LoginRequest request = harness.Global.Requests.Single();
        Assert.Multiple(() => {
            Assert.That(request.Ticket, Is.EqualTo("m2t.TICKET"));
            Assert.That(request.Username, Is.Empty);
            Assert.That(request.Password, Is.Empty);
            Assert.That(new Guid(request.MachineId), Is.EqualTo(new Guid(Enumerable.Range(1, 16).Select(i => (byte) i).ToArray())));
            Assert.That(harness.Test.TakeSent(), Is.Not.Empty);
        });
    }

    [Test]
    public void PasswordLoginOff_RefusesThePasswordForm() {
        Target.PasswordLogin = false;
        using var harness = new Harness();

        harness.PasswordForm(2);

        Assert.Multiple(() => {
            Assert.That(harness.Global.Requests, Is.Empty);
            Assert.That(harness.Test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
                Convert.ToHexString(LoginResultPacket.Error((byte) LoginResponse.Types.Code.ErrorPassport, "", 0).ToArray()),
            }));
        });
    }

    [Test]
    public void PasswordLoginOff_StillTakesTheTicketForm() {
        Target.PasswordLogin = false;
        using var harness = new Harness();

        harness.TicketForm(2, "m2t.TICKET");

        Assert.That(harness.Global.Requests.Single().Ticket, Is.EqualTo("m2t.TICKET"));
    }

    // The log says that a login came in, never with what: no id, password or ticket at any level.
    [Test]
    public void TheLog_HoldsNoLoginData() {
        List<string> lines = [];
        ILogger before = Log.Logger;
        Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(new Lines(lines)).CreateLogger();
        try {
            using (var password = new Harness()) {
                password.PasswordForm(2, "blue.heron", "quiet-river");
            }
            using (var ticket = new Harness()) {
                ticket.TicketForm(2, "m2t.TICKET");
            }
        } finally {
            Log.Logger = before;
        }

        string log = string.Join("\n", lines);
        Assert.Multiple(() => {
            Assert.That(lines, Is.Not.Empty);
            Assert.That(log, Does.Not.Contain("blue.heron"));
            Assert.That(log, Does.Not.Contain("quiet-river"));
            Assert.That(log, Does.Not.Contain("m2t.TICKET"));
        });
    }

    private sealed class Lines(List<string> lines) : ILogEventSink {
        public void Emit(LogEvent logEvent) {
            lines.Add(logEvent.RenderMessage());
        }
    }

    [Test]
    public void PasswordLoginOn_ThePasswordFormIsAsBefore() {
        using var harness = new Harness();

        harness.PasswordForm(2);

        LoginRequest request = harness.Global.Requests.Single();
        Assert.Multiple(() => {
            Assert.That((request.Username, request.Password, request.Ticket), Is.EqualTo(("user", "pass", "")));
        });
    }
}
