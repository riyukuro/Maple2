using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Global.Service;
using Maple2.Server.Login.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using CoreSession = Maple2.Server.Core.Network.Session;
using ExtensionSet = Maple2.Server.Core.Network.ExtensionSet;
using ExtensionHandler = Maple2.Server.Login.PacketHandlers.ExtensionHandler;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;

namespace Maple2.Server.Tests.Login;

// The login server's side of the return after a planned restart: the server's proof first, then the client's note, then
// the ordinary login, which goes to the World with the note and without what its form says.
[NonParallelizable] // Log.Logger is process wide
public class ReturnLoginHandlerTests {
    private static readonly byte[] Plan = RandomNumberGenerator.GetBytes(16);
    private static readonly byte[] Nonce = RandomNumberGenerator.GetBytes(32);
    private static readonly byte[] Note = RandomNumberGenerator.GetBytes(ReturnProof.NOTE_SIZE);
    private static readonly byte[] Signature = RandomNumberGenerator.GetBytes(64);

    private sealed class FakeGlobal : GlobalClient {
        public readonly List<LoginRequest> Logins = [];
        public readonly List<ReturnProveRequest> Proves = [];
        public Func<ReturnProveResponse> Answer = () => new ReturnProveResponse { Signature = ByteString.CopyFrom(Signature) };
        public LoginResponse Response = new();

        public override LoginResponse Login(LoginRequest request, CallOptions options) {
            Logins.Add(request.Clone());
            return Response;
        }

        public override ReturnProveResponse ReturnProve(ReturnProveRequest request, CallOptions options) {
            Assert.That(options.Deadline, Is.Not.Null);
            Proves.Add(request);
            return Answer();
        }
    }

    private TestLoginSession test = null!;
#pragma warning disable NUnit1032 // made without its constructor: nothing to dispose
    private LoginSession session = null!;
#pragma warning restore NUnit1032
    private FakeGlobal global = null!;

    [SetUp]
    public void SetUp() => Connect();

    private void Connect(bool agreed = true) {
        test = new TestLoginSession();
        session = test.Start(init: false);
        TestLoginSession.SetField(session, "name", "127.0.0.1:1");
        typeof(CoreSession).GetProperty(nameof(CoreSession.Extensions))!.SetValue(session, agreed ? ExtensionSet.Of(ServerExtension.ServerRestart) : ExtensionSet.Empty);
        global = new FakeGlobal { Response = new LoginResponse { Code = LoginResponse.Types.Code.Ok, AccountId = test.AccountId } };
    }

    private void Command(byte kind, params byte[][] parts) =>
        new ExtensionHandler { Global = global }.Handle(session, TestGameSession.Packet(writer => {
            writer.Write<ExtensionCommand>(ExtensionCommand.ServerRestart);
            writer.WriteByte(kind);
            foreach (byte[] part in parts) {
                writer.WriteBytes(part);
            }
        }));

    private void Form(byte command, string user = "", string password = "") =>
        new LoginHandler { Global = global, World = test.World }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.WriteUnicodeString(user);
            writer.WriteUnicodeString(password);
            writer.WriteShort(0);
            writer.WriteBytes(new byte[16]);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteString("");
        }));

    private string[] Sent() => test.TakeSent().Select(Convert.ToHexString).ToArray();

    [TestCase((byte) 1)]
    [TestCase((byte) 2)]
    public void TheWholeWay(byte purpose) {
        Command(1, Plan, Nonce);
        ReturnProveRequest asked = global.Proves.Single();
        byte[] serverNonce = asked.ServerNonce.ToByteArray();
        string[] proof = Sent();
        Command(2, Note, Signature);
        string[] silent = Sent();
        Form(purpose, "somebody", "else");

        LoginRequest login = global.Logins.Single();
        Assert.Multiple(() => {
            Assert.That(asked.PlanId.ToByteArray(), Is.EqualTo(Plan));
            Assert.That(asked.ClientNonce.ToByteArray(), Is.EqualTo(Nonce));
            Assert.That(serverNonce, Has.Length.EqualTo(32).And.Not.EqualTo(new byte[32]));
            Assert.That(proof, Is.EqualTo(new[] { "007E0E04" + Convert.ToHexString(serverNonce) + Convert.ToHexString(Signature) }));
            Assert.That(silent, Is.Empty);
            Assert.That(login.Return.Note.ToByteArray(), Is.EqualTo(Note));
            Assert.That(login.Return.Signature.ToByteArray(), Is.EqualTo(Signature));
            Assert.That(login.Return.ClientNonce.ToByteArray(), Is.EqualTo(Nonce));
            Assert.That(login.Return.ServerNonce.ToByteArray(), Is.EqualTo(serverNonce));
            Assert.That(login.Return.Purpose, Is.EqualTo(purpose), "the one the login is for");
            Assert.That((login.Username, login.Password, login.Ticket), Is.EqualTo(("", "", "")));
            Assert.That(Sent(), Is.Not.Empty);
        });
    }

    [Test]
    public void EveryConnection_HasANumberOfItsOwn() {
        Command(1, Plan, Nonce);
        ByteString first = global.Proves.Single().ServerNonce;
        Connect();
        Command(1, Plan, Nonce);
        Assert.That(global.Proves.Single().ServerNonce, Is.Not.EqualTo(first));
    }

    [TestCase(ReturnProveResponse.Types.Code.Wait, "007E0E0500")]
    [TestCase(ReturnProveResponse.Types.Code.Unknown, "007E0E0501")]
    public void AServerThatCanNot_SaysSo(ReturnProveResponse.Types.Code code, string packet) {
        global.Answer = () => new ReturnProveResponse { Code = code };
        Command(1, Plan, Nonce);
        Assert.That(Sent(), Is.EqualTo(new[] { packet }));
    }

    // The login server is up before the World: the client waits.
    [Test]
    public void AWorldThatDoesNotAnswer_IsNotUpYet() {
        global.Answer = () => throw new RpcException(new Status(StatusCode.Unavailable, "down"));
        Command(1, Plan, Nonce);
        Assert.That(Sent(), Is.EqualTo(new[] { "007E0E0500" }));
    }

    // One proof and one note per connection: no connection makes the World sign again and again.
    [Test]
    public void ASecondTry_GetsNothing() {
        Command(1, Plan, Nonce);
        Command(1, Plan, Nonce);
        Command(2, Note, Signature);
        Command(2, new byte[ReturnProof.NOTE_SIZE], new byte[64]);
        Form(2);

        Assert.That(global.Proves, Has.Count.EqualTo(1));
        Assert.That(global.Logins.Single().Return.Note.ToByteArray(), Is.EqualTo(Note));
    }

    [Test]
    public void ANoteWithoutTheProofBefore_IsNotTaken() {
        Command(2, Note, Signature);
        Form(2, "user", "pass");
        LoginRequest login = global.Logins.Single();
        Assert.That((login.Return, login.Username), Is.EqualTo(((ReturnLogin?) null, "user")));
    }

    [Test]
    public void AProofAlone_LeavesTheLoginAsItIs() {
        Command(1, Plan, Nonce);
        Form(2, "user", "pass");
        LoginRequest login = global.Logins.Single();
        Assert.That((login.Return, login.Username, login.Password), Is.EqualTo(((ReturnLogin?) null, "user", "pass")));
    }

    [Test]
    public void OtherSizesAndKinds_AreDropped() {
        Command(1, Plan);
        Command(1, Plan, Nonce, [0]);
        Command(0, Plan, Nonce);
        Command(9);
        Command(1);
        Assert.That(global.Proves, Is.Empty);
        Command(1, Plan, Nonce);
        Command(2, Note);
        Command(2, Note, Signature, [0]);
        test.TakeSent();
        Form(2, "user", "pass");
        Assert.That(global.Logins.Single().Return, Is.Null);
    }

    // The original client, and one that did not ask for the extension.
    [Test]
    public void WithoutTheExtension_ThereIsNoReturn() {
        Connect(agreed: false);
        Command(1, Plan, Nonce);
        Command(2, Note, Signature);
        Assert.That(Sent(), Is.Empty);
        Form(2, "user", "pass");
        LoginRequest login = global.Logins.Single();
        Assert.That((global.Proves.Count, login.Return, login.Username), Is.EqualTo((0, (ReturnLogin?) null, "user")));
    }

    private sealed class Lines(List<string> lines) : ILogEventSink {
        public void Emit(LogEvent logEvent) => lines.Add(logEvent.RenderMessage());
    }

    [Test]
    public void TheLog_HoldsNoNote() {
        List<string> lines = [];
        ILogger before = Log.Logger;
        Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(new Lines(lines)).CreateLogger();
        try {
            Command(1, Plan, Nonce);
            Command(2, Note, Signature);
            Form(2);
        } finally {
            Log.Logger = before;
        }
        string log = string.Join("\n", lines);
        Assert.That(lines, Is.Not.Empty);
        foreach (byte[] secret in new[] { Note, Signature }) {
            Assert.That(log, Does.Not.Contain(Convert.ToHexString(secret)[..16]).IgnoreCase);
            Assert.That(log, Does.Not.Contain(Convert.ToBase64String(secret)[..12]));
        }
    }
}
