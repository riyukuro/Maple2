using System;
using System.Collections.Generic;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Login.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Login;
using Maple2.Tools;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Core;

// The client's log (LogSend, CBigDataLogSystem::SendLog): byte 0, byte 0 (log), the key and the value as unicode
// strings. A packet exception is sent with the key sock_exception and the value
// "CGameSocket::ProcessPacket <the exception's text>"; a socket read error's text names the op, the offset and the
// read, other exceptions' texts do not.
[NonParallelizable] // the logger is process wide
public class LogSendTests {
    private TestLoginSession test = null!;
    private LoginSession session = null!;
    private List<string> errors = null!;

    [SetUp]
    public void SetUp() {
        test = new TestLoginSession();
        session = test.Start();
        test.TakeSent();
        errors = [];
        session.OnError = (_, debug) => errors.Add(debug);
    }

    [TearDown]
    public void TearDown() {
        session.Dispose();
    }

    private void Log(string key, string value, byte first = 0) {
        new LogSendHandler().Handle(session, Report(key, value, first));
    }

    private static IByteReader Report(string key, string value, byte first = 0) {
        return TestGameSession.Packet(writer => {
            writer.WriteByte(first);
            writer.WriteByte(0);
            writer.WriteUnicodeString(key);
            writer.WriteUnicodeString(value);
        });
    }

    [Test]
    public void PlainLog_Read() {
        Log("fps", "60");

        Assert.Multiple(() => {
            Assert.That(errors, Is.Empty);
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    [Test]
    public void OtherFirstByte_Dropped() {
        Log("sock_exception", "[type=1][offset=2][hint=4]", first: 1);

        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void SocketReadError_Reported() {
        const string text = "CGameSocket::ProcessPacket [type=25][offset=14][hint=4]";
        Log("sock_exception", text);

        Assert.That(errors, Is.EqualTo(new[] { text }));
    }

    // The log of a read error shows the packet, but never a packet with a token: whoever holds it can take the player's
    // place in the move.
    [TestCase(SendOp.LoginToGame)]
    [TestCase(SendOp.GameToLogin)]
    [TestCase(SendOp.GameToGame)]
    [TestCase(SendOp.NewsNotification)]
    public void SocketReadError_LogsNoToken(SendOp op) {
        string line = LoggedReadError(op);

        Assert.Multiple(() => {
            Assert.That(line, Does.Contain(op.ToString()));
            Assert.That(line, Does.Not.Contain("5A A5 5A A5"));
        });
    }

    [Test]
    public void SocketReadError_LogsAnotherPacket() {
        Assert.That(LoggedReadError(SendOp.Notice), Does.Contain("5A A5 5A A5"));
    }

    private string LoggedReadError(SendOp op) {
        List<string> lines = [];
        ILogger before = Serilog.Log.Logger;
        Serilog.Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(new Lines(lines)).CreateLogger();
        try {
            var writer = Packet.Of(op);
            writer.WriteByte();
            writer.Write<ulong>(0xA55AA55AA55AA55A);
            session.Send(writer);
            int number = ClientVersion.IsGms2 ? WireNumbers.ToGms2(op) : (int) op; // as the client knows it
            Log("sock_exception", $"CGameSocket::ProcessPacket [type={number}][offset=14][hint=4]");
        } finally {
            Serilog.Log.Logger = before;
        }
        return string.Join("\n", lines);
    }

    private sealed class Lines(List<string> lines) : ILogEventSink {
        public void Emit(LogEvent logEvent) {
            lines.Add(logEvent.RenderMessage());
        }
    }

    // An exception whose text is not a socket read error is still logged and reported.
    [TestCase("CGameSocket::ProcessPacket bad alloc")]
    [TestCase("")]
    public void OtherException_Reported(string text) {
        Assert.DoesNotThrow(() => Log("sock_exception", text));

        Assert.That(errors, Is.EqualTo(new[] { text }));
    }

    // A number that does not fit its field: logged and reported as any other text.
    [TestCase("[type=65536][offset=1][hint=4]")]
    [TestCase("[type=1][offset=4294967296][hint=4]")]
    public void NumberTooLarge_Reported(string text) {
        Assert.DoesNotThrow(() => Log("sock_exception", text));

        Assert.That(errors, Is.EqualTo(new[] { text }));
    }

    // One client writes a few lines, then one a minute; each error is still handed to the resolver.
    [TestCase("sock_exception", "[type=25][offset=14][hint=4]")]
    [TestCase("sock_exception", "bad alloc")]
    [TestCase("fps", "60")]
    public void ManyLogs_FewLines(string key, string value) {
        List<string> lines = [];
        ILogger before = Serilog.Log.Logger;
        Serilog.Log.Logger = new LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger();
        try {
            var handler = new LogSendHandler();
            for (int i = 0; i < 100; i++) {
                handler.Handle(session, Report(key, value));
            }
        } finally {
            Serilog.Log.Logger = before;
        }

        Assert.Multiple(() => {
            Assert.That(lines, Has.Count.InRange(1, 10));
            Assert.That(errors, Has.Count.EqualTo(key == "fps" ? 0 : 100));
        });
    }

    // Plain lines do not use up the errors' lines.
    [Test]
    public void ErrorAfterManyLogs_Logged() {
        List<string> lines = [];
        ILogger before = Serilog.Log.Logger;
        Serilog.Log.Logger = new LoggerConfiguration().MinimumLevel.Error().WriteTo.Sink(new Lines(lines)).CreateLogger();
        try {
            var handler = new LogSendHandler();
            for (int i = 0; i < 100; i++) {
                handler.Handle(session, Report("fps", "60"));
            }
            handler.Handle(session, Report("sock_exception", "bad alloc"));
        } finally {
            Serilog.Log.Logger = before;
        }

        Assert.That(lines, Has.Count.EqualTo(1));
    }

    // Metrics: byte 0, byte 1, a count, then per entry the type and five numbers.
    [Test]
    public void Metrics_Read() {
        new LogSendHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteByte(1);
            writer.WriteByte(2);
            for (int i = 0; i < 2; i++) {
                writer.WriteString("latency");
                writer.WriteFloat(1);
                writer.WriteFloat(2);
                writer.WriteInt(3);
                writer.WriteFloat(4);
                writer.WriteFloat(5);
            }
        }));

        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Parse_TheThreeFields() {
        SockExceptionInfo info = ErrorParserHelper.Parse("x [type=25][offset=14][hint=sa] y");

        Assert.That((info.SendOp, info.Offset, info.Hint), Is.EqualTo(((SendOp) 25, 14u, SockHint.DecodeStrA)));
    }

    [TestCase("no fields")]
    [TestCase("[type=1][offset=2]")]
    [TestCase("[type=65536][offset=2][hint=4]")]
    [TestCase("[type=1][offset=4294967296][hint=4]")]
    public void Parse_NotAReadError_ArgumentException(string text) {
        Assert.Throws<ArgumentException>(() => ErrorParserHelper.Parse(text));
    }

    private static IEnumerable<TestCaseData> Hints() {
        yield return new TestCaseData("1", SockHint.Decode1, "pWriter.WriteByte();", "07");
        yield return new TestCaseData("2", SockHint.Decode2, "pWriter.WriteShort();", "0700");
        yield return new TestCaseData("4", SockHint.Decode4, "pWriter.WriteInt();", "07000000");
        yield return new TestCaseData("f", SockHint.Decodef, "pWriter.WriteFloat();", "0000E040");
        yield return new TestCaseData("8", SockHint.Decode8, "pWriter.WriteLong();", "0700000000000000");
        yield return new TestCaseData("s", SockHint.DecodeStr, "pWriter.WriteUnicodeString(\"\");", "01003700");
        yield return new TestCaseData("sa", SockHint.DecodeStrA, "pWriter.WriteString(\"\");", "010037");
        yield return new TestCaseData("Decode4", SockHint.Decode4, "pWriter.WriteInt();", "07000000");
    }

    // The resolver's hints: the client's read name, the writer call it stands for, and the value it fills in.
    [TestCaseSource(nameof(Hints))]
    public void Hint_CodeAndFill(string text, SockHint hint, string code, string filled) {
        var writer = new ByteWriter();
        new SockHintInfo(text.ToSockHint(), "7").Update(writer);

        Assert.Multiple(() => {
            Assert.That(text.ToSockHint(), Is.EqualTo(hint));
            Assert.That(hint.GetCode(), Is.EqualTo(code));
            Assert.That(Convert.ToHexString(writer.ToArray()), Is.EqualTo(filled));
        });
    }

    // A zero string value fills an empty string.
    [Test]
    public void Hint_ZeroString_Empty() {
        var writer = new ByteWriter();
        new SockHintInfo(SockHint.DecodeStr, "0").Update(writer);

        Assert.That(Convert.ToHexString(writer.ToArray()), Is.EqualTo("0000"));
    }

    [Test]
    public void Hint_Unknown_Throws() {
        Assert.Multiple(() => {
            Assert.Throws<ArgumentException>(() => ((SockHint) 99).GetCode());
            Assert.Throws<ArgumentException>(() => new SockHintInfo((SockHint) 99, "1").Update(new ByteWriter()));
        });
    }
}
