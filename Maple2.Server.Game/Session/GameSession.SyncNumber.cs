using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Session;

// The sync number of this session (SyncNumberRules): 0 from the login's SyncNumber, one more at each new one.
public partial class GameSession {
    private int syncNumber;
    private long syncNumberTick;
    private int staleSyncsLogged;

    public byte SyncNumber => (byte) Volatile.Read(ref syncNumber);

    // Taken while a number is made and queued, so numbers from two threads reach the client in order. Lazy: test
    // sessions are made without a constructor.
    private object? syncNumberGate;
    private object SyncNumberGate => LazyInitializer.EnsureInitialized(ref syncNumberGate);

    // Sends the next sync number; the client's syncs written before it arrives are dropped for a short while.
    public void SendSyncNumber() {
        lock (SyncNumberGate) {
            byte number = (byte) Interlocked.Increment(ref syncNumber);
            Interlocked.Exchange(ref syncNumberTick, Environment.TickCount64);
            Send(StateSyncPacket.SyncNumber(number));
        }
    }

    // False for a UserSync or RideSync with an older number sent just before the new one reached the client.
    public bool AcceptsSync(byte received) {
        byte current = SyncNumber;
        long now = Environment.TickCount64;
        if (!SyncNumberRules.Accepts(received, current, now, Interlocked.Read(ref syncNumberTick))) {
            return false;
        }
        if (received != current && Interlocked.Exchange(ref staleSyncsLogged, 1) == 0) {
            Logger.Information("Sync number {Received} of {CharacterId} is not the current {Current} after the drop window; used",
                received, CharacterId, current);
        }
        return true;
    }

    protected override void OnSending(byte[] packet, int length) {
        if (SyncNumberRules.NewBefore(packet, length)) {
            SendSyncNumber();
        }
    }

    protected override void OnSent(byte[] packet, int length) {
        FieldPlayer? player = Player;
        if (player != null && SyncNumberRules.NewAfter(packet, length, player.ObjectId)) {
            SendSyncNumber();
        }
    }
}
