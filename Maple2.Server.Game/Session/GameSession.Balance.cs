using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Session;

// The balance tables for the client (Util/BalanceTables.cs, the extension BalanceTables).
public sealed partial class GameSession {
    private const int BALANCE_NONE = 0, BALANCE_NAMED = 1, BALANCE_SENT = 2;
    private int balanceState = BALANCE_NONE;

    // At the end of the entry: the name of this server's set. A client that has it asks for nothing more.
    internal void SendBalanceHash() {
        if (!Extensions.Has(ServerExtension.BalanceTables) || BalanceTables.Of(TableMetadata, ServerTableMetadata) is not { } tables) {
            return;
        }
        Interlocked.CompareExchange(ref balanceState, BALANCE_NAMED, BALANCE_NONE);
        Send(ExtensionPacket.BalanceHash(tables.Hash));
    }

    // Answered once on a connection, and only after its hash went out.
    public override void OnBalanceAsk() {
        if (Interlocked.CompareExchange(ref balanceState, BALANCE_SENT, BALANCE_NAMED) != BALANCE_NAMED
            || BalanceTables.Of(TableMetadata, ServerTableMetadata) is not { } tables) {
            return;
        }
        Send(ExtensionPacket.BalanceSet(tables.RawSize, tables.Deflated));
    }
}
