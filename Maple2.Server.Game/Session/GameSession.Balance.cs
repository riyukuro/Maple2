using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Session;

// The balance tables for the client (Util/BalanceTables.cs, the extension BalanceTables).
public sealed partial class GameSession {
    // Lazy: test sessions are made without a constructor.
    private object? balanceLock;
    private object BalanceLock => LazyInitializer.EnsureInitialized(ref balanceLock);
    // The set whose name went out last; the one a client may still ask for, or null once it has it.
    private BalanceTables? balanceNamed;
    private BalanceTables? balanceOpen;

    // At the end of the entry: the name of this server's set. A client that has it asks for nothing more.
    internal void SendBalanceHash() => NameBalance(entry: true);

    // The server's tables were read again: a client that was told a set is told the new one, and asks for it. One that is not
    // in the game yet is told at its entry. Whether it was told.
    internal bool BalanceChanged() => NameBalance(entry: false);

    private bool NameBalance(bool entry) {
        if (!Extensions.Has(ServerExtension.BalanceTables)) {
            return false;
        }
        lock (BalanceLock) {
            // Read under the lock: of an entry and a change at the same time the later one names the newer set.
            if ((!entry && balanceNamed == null) || BalanceTables.Of(TableMetadata, ServerTableMetadata) is not { } tables) {
                return false;
            }
            bool same = balanceNamed != null && balanceNamed.Hash.AsSpan().SequenceEqual(tables.Hash);
            if (same && !entry) {
                return false;
            }
            if (!same) {
                balanceOpen = tables;
            }
            balanceNamed = tables;
            Send(ExtensionPacket.BalanceHash(tables.Hash));
            return true;
        }
    }

    // Answered once for each set, and only after its hash went out.
    public override void OnBalanceAsk() {
        lock (BalanceLock) {
            if (balanceOpen is not { } tables) {
                return;
            }
            balanceOpen = null;
            Send(ExtensionPacket.BalanceSet(tables.RawSize, tables.Deflated));
        }
    }
}
