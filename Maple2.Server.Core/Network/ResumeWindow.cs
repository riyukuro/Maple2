namespace Maple2.Server.Core.Network;

/// <summary>
/// The packets a session sent that its client has not confirmed yet, for a resume after a lost connection
/// (SessionResume, Network/ServerExtensions.cs). Packets are numbered as the client counts them: the first one after
/// ResponseKey is 1. While the session is held nothing is sent, so what is added has no number until the resume.
/// Not thread safe: the session's send lock guards it.
/// </summary>
public sealed class ResumeWindow {
    private readonly int capBytes;
    private readonly ResumeBudget? budget;
    private bool released;
    private readonly Queue<byte[]> sent = new();
    private readonly List<byte[]?> waiting = [];
    // Of a state that only counts in its newest form (a position): where the waiting one is.
    private readonly Dictionary<long, int> newest = new();
    private int empty; // the places in waiting that a newer state left

    public ResumeWindow(int capBytes, ResumeBudget? budget = null) {
        this.capBytes = capBytes;
        this.budget = budget;
    }

    private int Cap => budget?.CapOf(capBytes) ?? capBytes;

    private void Count(int change) {
        Bytes += change;
        budget?.Add(change);
    }

    /// <summary>The number of the last packet sent.</summary>
    public int Last { get; private set; }

    /// <summary>The number of the oldest packet still kept; Last + 1 when none is.</summary>
    public int First => Last - sent.Count + 1;

    public int Bytes { get; private set; }
    public bool Held { get; private set; }

    /// <summary>
    /// Keeps a packet. While connected the oldest ones make room: a client that far behind cannot resume. While held
    /// nothing may be lost, so false says the hold is over its size and has to end.
    /// </summary>
    /// <param name="packet">The packet; the caller does not change it afterwards.</param>
    /// <param name="newestKey">While held, replaces the waiting packet of the same key; 0 replaces none.</param>
    public bool Add(byte[] packet, long newestKey = 0) {
        if (released) {
            return true;
        }
        if (!Held) {
            sent.Enqueue(packet);
            Last++;
            Count(packet.Length);
            int cap = Cap;
            while (Bytes > cap) {
                Count(-sent.Dequeue().Length);
            }
            return true;
        }

        if (newestKey != 0) {
            // The old one leaves its place: the newest state must not come before what was sent in between.
            if (newest.TryGetValue(newestKey, out int index)) {
                Count(-waiting[index]!.Length);
                waiting[index] = null;
                empty++;
                if (empty > 1024 && empty > waiting.Count / 2) {
                    CloseGaps();
                }
            }
            newest[newestKey] = waiting.Count;
        }
        waiting.Add(packet);
        Count(packet.Length);
        return Bytes <= Cap;
    }

    // A crowd that moves through a long hold leaves far more places than packets.
    private void CloseGaps() {
        var moved = new int[waiting.Count];
        int count = 0;
        for (int i = 0; i < waiting.Count; i++) {
            moved[i] = count;
            if (waiting[i] != null) {
                waiting[count++] = waiting[i];
            }
        }
        waiting.RemoveRange(count, waiting.Count - count);
        empty = 0;
        foreach ((long key, int index) in newest) {
            newest[key] = moved[index];
        }
    }

    /// <summary>The client has every packet up to this number. False for a number that was never sent.</summary>
    public bool Ack(int sequence) {
        if (sequence < 0 || sequence > Last) {
            return false;
        }
        while (sent.Count > 0 && First <= sequence) {
            Count(-sent.Dequeue().Length);
        }
        return true;
    }

    /// <summary>The session is over: nothing is kept from now on.</summary>
    public void Release() {
        released = true;
        sent.Clear();
        waiting.Clear();
        newest.Clear();
        Count(-Bytes);
    }

    public void BeginHold() => Held = true;

    /// <summary>
    /// Ends the hold for a client that has every packet up to <paramref name="sequence"/>: what it has to be sent, in
    /// order, <paramref name="result"/> first. The packets are numbered on from there and stay kept until confirmed.
    /// Null, with nothing changed, when a packet the client misses is gone or the number was never sent.
    /// </summary>
    /// <param name="sequence">The number of the last packet the client got.</param>
    /// <param name="result">The packet that tells the client its session goes on.</param>
    /// <param name="skip">Packets of the old connection that mean nothing on the new one.</param>
    public IReadOnlyList<byte[]>? Replay(int sequence, byte[] result, Func<byte[], bool> skip) {
        if (released || sequence < First - 1 || sequence > Last) {
            return null;
        }
        Ack(sequence);

        var replay = new List<byte[]>(1 + sent.Count + waiting.Count) { result };
        replay.AddRange(sent.Where(packet => !skip(packet)));
        foreach (byte[]? packet in waiting) {
            if (packet != null && !skip(packet)) {
                replay.Add(packet);
            }
        }

        sent.Clear();
        waiting.Clear();
        waiting.TrimExcess();
        newest.Clear();
        empty = 0;
        Count(-Bytes);
        foreach (byte[] packet in replay) {
            sent.Enqueue(packet);
            Count(packet.Length);
        }
        Last = sequence + replay.Count;
        Held = false;
        return replay;
    }
}
