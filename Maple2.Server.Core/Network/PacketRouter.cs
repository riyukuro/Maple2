using System.Collections.Concurrent;
using System.Collections.Immutable;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.PacketHandlers;
using Serilog;

namespace Maple2.Server.Core.Network;

public class PacketRouter<T> where T : Session {
    private readonly ILogger logger = Log.Logger.ForContext<T>();
    private readonly ImmutableDictionary<RecvOp, PacketHandler<T>> handlers;
    // Packets of each op no handler took, all sessions.
    private readonly ConcurrentDictionary<RecvOp, int> unhandledCounts = new();

    public int UnhandledCount(RecvOp op) => unhandledCounts.GetValueOrDefault(op);

    public PacketRouter(IEnumerable<PacketHandler<T>> packetHandlers) {
        var builder = ImmutableDictionary.CreateBuilder<RecvOp, PacketHandler<T>>();
        foreach (PacketHandler<T> packetHandler in packetHandlers.OrderBy(handler => handler.OpCode)) {
            Register(builder, packetHandler);
        }
        handlers = builder.ToImmutable();
    }

    public void OnPacket(object? sender, IByteReader reader) {
        var op = reader.Read<RecvOp>();
        PacketHandler<T>? handler = handlers.GetValueOrDefault(op);
        if (sender is not T session) return;
        // A session that handles no more packets (a game session after its move's save, GameSession.DropsPackets).
        if (session.DropsPackets) return;
        if (!WithinBudget(session, op)) return;
        // An op the session does not take yet (a game session before its login, GameSession.AcceptsPacket): dropped,
        // one line per op per session.
        if (!session.AcceptsPacket(op)) {
            if (session.TakesEarly(op, reader)) {
                return;
            }
            if (!session.ExpectsEarly(op) && session.UnhandledOps.ShouldLog(op)) {
                logger.Warning("Dropped op {OpCode} before the session's login ({Session})", $"0x{(ushort) op:X4}", session);
            }
            return;
        }

        // Let another system schedule when to call Handle
        if (handler?.TryHandleDeferred(session, reader) ?? false) {
            return;
        }

        if (handler == null) {
            // An op of the other server's handlers: dropped, not counted (Session.OpsHandledElsewhere).
            if (session.OpsHandledElsewhere.Contains(op)) return;
            // Not handled: the packet is dropped. One line per op per session, with this op's count on this server.
            int count = unhandledCounts.AddOrUpdate(op, 1, (_, n) => n + 1);
            if (session.UnhandledOps.ShouldLog(op)) {
                logger.Warning("Unhandled op {OpCode} ({Count} so far) ({Session}, account {AccountId})",
                    $"0x{(ushort) op:X4}", count, session, session.AccountId);
            }
            return;
        }

        // A handler run here holds the session's gate: a move's save waits for it to end, and the check above is made
        // again under it for a save that ran while this thread waited (Session.InlineGate).
        lock (session.InlineGate) {
            if (session.DropsPackets) return;
            try {
                handler.Handle(session, new BoundedPacketReader(reader, reader.Available));
            } catch (PacketOverreadException ex) {
                // The handler reads more than the client wrote: drop the packet, keep the session.
                if (session.DropLog.ShouldLog(DateTime.UtcNow, out int drops)) {
                    logger.Warning("Dropped packet {OpCode} in {Handler}: read of {Wanted} bytes with {Left} left ({Session}, account {AccountId}, {Drops} dropped since the last line)",
                        $"0x{(ushort) op:X4}", handler.GetType().Name, ex.Wanted, ex.Left, session, session.AccountId, drops);
                }
            }
        }
    }

    // The limit on the packets of a connection (PacketBudget): false for one that is not handled. One that has to wait is
    // waited for here, on the receive thread, which reads no later packet meanwhile.
    private bool WithinBudget(T session, RecvOp op) {
        PacketBudget budget = session.PacketBudget;
        PacketBudget.Kind kind = PacketBudget.KindOf(op);
        PacketBudget.Verdict verdict = budget.Take(kind, Environment.TickCount64, out long waitMs);
        if (verdict == PacketBudget.Verdict.Handle) {
            return true;
        }
        // Disconnected below, or closing for another reason: what the connection still had is not worth a line each.
        if (PacketBudget.Enforce && session.Closing) {
            return false;
        }

        if (budget.Log.ShouldLog(DateTime.UtcNow, out int count) || verdict == PacketBudget.Verdict.Disconnect && PacketBudget.Enforce) {
            logger.Warning("Packet rate: {OpCode} is over the {Kind:l} budget ({Verdict:l}{LogOnly:l}) ({Session}, account {AccountId}, {Count} since the last line)",
                $"0x{(ushort) op:X4}", kind.ToString(), verdict.ToString(), PacketBudget.Enforce ? "" : ", log only", session, session.AccountId, count);
        }
        if (!PacketBudget.Enforce) {
            return true;
        }
        if (verdict == PacketBudget.Verdict.Disconnect) {
            session.Cut();
            return false;
        }
        while (verdict == PacketBudget.Verdict.Wait) {
            Thread.Sleep((int) waitMs);
            if (session.Closing || session.DropsPackets) {
                return false;
            }
            verdict = budget.Take(kind, Environment.TickCount64, out waitMs);
        }
        return verdict == PacketBudget.Verdict.Handle;
    }

    private void Register(ImmutableDictionary<RecvOp, PacketHandler<T>>.Builder builder, PacketHandler<T> packetHandler) {
        logger.Debug("Registered [{OpCode}] {Name}", $"0x{(ushort) packetHandler.OpCode:X4}", packetHandler.GetType().Name);
        builder.Add(packetHandler.OpCode, packetHandler);
    }
}
