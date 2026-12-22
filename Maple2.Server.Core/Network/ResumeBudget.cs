namespace Maple2.Server.Core.Network;

/// <summary>
/// The bytes all sessions of the process together keep for a resume (ResumeWindow). Over the total each session may only
/// keep its share: a client that confirms what it gets needs no more, so the few that do not make the room.
/// </summary>
public sealed class ResumeBudget(long totalBytes, int shareBytes) {
    private long bytes;

    public long Bytes => Volatile.Read(ref bytes);

    public void Add(int change) => Interlocked.Add(ref bytes, change);

    /// <summary>What one session may keep right now, of the most it may ever keep.</summary>
    public int CapOf(int most) => Volatile.Read(ref bytes) > totalBytes ? Math.Min(most, shareBytes) : most;
}
