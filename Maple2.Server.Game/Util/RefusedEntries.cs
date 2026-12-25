using System.Collections.Concurrent;
using Maple2.PacketLib.Tools;

namespace Maple2.Server.Game.Util;

// The entries this server refused after the World had let them in. Their token is used up, and the original client
// connects again on its own with the same one (five times, 10 s apart: CSceneStateMulti::OnUpdate and
// CSceneStateMove::OnUpdate): the later tries repeat the answer of the first one, instead of the World's word on a
// used token. An entry names the token's account and machine, so nobody else is told, and it lets nobody in. One per
// account, its newest: an entry with one token ends the account's others (WorldService.MigrateIn).
public class RefusedEntries {
    private readonly record struct Entry(long AccountId, Guid MachineId, byte[] Answer, string Reason, DateTime At);

    private readonly TimeSpan lifetime;
    private readonly ConcurrentDictionary<ulong, Entry> entries = new();

    // As long as the client goes on trying, which is what a token's life is made for (MigrationTracker.TokenLifetime).
    public RefusedEntries(TimeSpan lifetime) {
        this.lifetime = lifetime;
    }

    public int Count => entries.Count;

    public void Add(ulong token, long accountId, Guid machineId, ByteWriter answer, string reason, DateTime now) {
        foreach (KeyValuePair<ulong, Entry> entry in entries) {
            if (entry.Value.AccountId == accountId || now - entry.Value.At >= lifetime) {
                entries.TryRemove(entry);
            }
        }
        entries[token] = new Entry(accountId, machineId, answer.ToArray(), reason, now);
    }

    public bool TryGet(ulong token, long accountId, Guid machineId, DateTime now, out ByteWriter answer, out string reason) {
        if (entries.TryGetValue(token, out Entry entry) && now - entry.At < lifetime
            && entry.AccountId == accountId && entry.MachineId == machineId) {
            answer = new ByteWriter(entry.Answer.Length);
            answer.WriteBytes(entry.Answer);
            reason = entry.Reason;
            return true;
        }
        answer = null!;
        reason = string.Empty;
        return false;
    }
}
