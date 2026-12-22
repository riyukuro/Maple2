using System.Text;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;

namespace Maple2.Server.Core.PacketHandlers;

// Note: socket_exception debug offset includes +6 bytes from encrypted header
public abstract class LogSendHandler<T> : PacketHandler<T> where T : Session {
    public override RecvOp OpCode => RecvOp.LogSend;

    private enum Command : byte {
        Log = 0,
        Metric = 1,
    }

    // The packet for the log. The server moves, the news answer and an extension's command carry the token that lets a client in: their size only.
    private static string Dump(SendOp op, byte[]? packet) {
        if (packet == null) {
            return "No packet found";
        }
        return op is SendOp.LoginToGame or SendOp.GameToLogin or SendOp.GameToGame or SendOp.NewsNotification
                or SendOp.Extension
            ? $"{packet.Length} bytes, not shown: a token"
            : packet.ToHexString(packet.Length, ' ');
    }

    public override void Handle(T session, IByteReader packet) {
        byte unknown = packet.ReadByte();
        if (unknown != 0) {
            return;
        }

        var command = packet.Read<Command>();
        switch (command) {
            case Command.Log:
                var builder = new StringBuilder();
                string message = packet.ReadUnicodeString();
                builder.Append(LogTextRules.Clean(message));
                if (message.Contains("exception")) {
                    // Read remaining string
                    string debug = packet.ReadUnicodeString();
                    if (session.ClientErrorLog.ShouldLog(DateTime.UtcNow, out int errors)) {
                        LogError(session, message, debug, errors);
                    }

                    session.OnError?.Invoke(session, debug);
                    return;
                } else {
                    message = packet.ReadUnicodeString();
                    builder.Append(LogTextRules.Clean(message));
                }

                if (session.ClientLog.ShouldLog(DateTime.UtcNow, out int lines)) {
                    Logger.Information("Client Log: {Builder} ({Lines} since the last line)", builder, lines);
                }
                break;
            case Command.Metric:
                byte count = packet.ReadByte();
                for (byte i = 0; i < count; i++) {
                    packet.ReadString(); // StatisticType
                    packet.Read<float>(); // Average
                    packet.Read<float>(); // Standard Deviation
                    packet.Read<int>(); // Data Points
                    packet.Read<float>(); // Min
                    packet.Read<float>(); // Max
                }
                break;
        }
    }

    // errors: the client's errors this line stands for (DropLogLimiter).
    private void LogError(T session, string message, string debug, int errors) {
        try {
            SockExceptionInfo exceptionInfo = ErrorParserHelper.Parse(debug);
            byte[]? lastPacket = session.GetLastSentPacket(exceptionInfo.SendOp);

            Logger.Error("[{message}] [SendOp: {sendOp}] [Offset: {offset}] [Hint: {hint}] [Errors: {errors}] [LastPacket:\n{packetDump}]",
                LogTextRules.Clean(message), exceptionInfo.SendOp, exceptionInfo.Offset, exceptionInfo.Hint, errors,
                Dump(exceptionInfo.SendOp, lastPacket));
        } catch (ArgumentException) {
            Logger.Error("[{Message}] {Debug} [Errors: {Errors}]", LogTextRules.Clean(message), LogTextRules.Clean(debug), errors);
        }
    }
}
