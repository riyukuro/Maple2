using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Maple2.Server.Tests.Core;

// Messages no honest client sends, for the test of a reader: wholly random ones, and real ones that were cut, lengthened,
// changed in a few bytes, given a wrong length, or joined from two. The same seed gives the same messages.
public static class HostileBytes {
    // What the worst of them cost.
    public readonly record struct Cost(long Messages, TimeSpan Longest, long MostBytes);

    // read: must return whatever it is given; a throw fails the test with the message that caused it. most: the longest
    // random message. Time is that of this thread's slowest message, memory what one message made.
    public static Cost Try(IReadOnlyList<byte[]> real, int messages, Action<byte[]> read, int most = 3000, int seed = 20270101) {
        var random = new Random(seed);
        long longest = 0, bytes = 0;
        for (int i = 0; i < messages; i++) {
            byte[] message = Next(real, random, most);
            long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            try {
                read(message);
            } catch (Exception ex) {
                throw new InvalidOperationException($"message {i} of seed {seed}: {Convert.ToHexString(message)}", ex);
            }
            long took = Stopwatch.GetTimestamp() - start;
            bytes = Math.Max(bytes, GC.GetAllocatedBytesForCurrentThread() - before);
            if (took > longest) {
                // A pause of the machine is not the reader's: the same message counts with the better of two times.
                start = Stopwatch.GetTimestamp();
                read(message);
                longest = Math.Max(longest, Math.Min(took, Stopwatch.GetTimestamp() - start));
            }
        }
        return new Cost(messages, Stopwatch.GetElapsedTime(0, longest), bytes);
    }

    private static byte[] Next(IReadOnlyList<byte[]> real, Random random, int most) {
        byte[] one = real[random.Next(real.Count)];
        switch (random.Next(6)) {
            case 0:
                var any = new byte[random.Next(random.Next(4) == 0 ? most : 40)];
                random.NextBytes(any);
                return any;
            case 1:
                // the right kind, then anything
                var kind = new byte[1 + random.Next(60)];
                random.NextBytes(kind);
                kind[0] = one[0];
                return kind;
            case 2:
                return one[..random.Next(one.Length + 1)];
            case 3:
                byte[] changed = one.ToArray();
                for (int times = 1 + random.Next(4); times > 0; times--) {
                    changed[random.Next(changed.Length)] = (byte) random.Next(256);
                }
                return changed;
            case 4:
                // a length or count at its edges
                byte[] edged = one.ToArray();
                byte[] edge = random.Next(5) switch {
                    0 => [0xFF, 0xFF, 0xFF, 0xFF],
                    1 => [0xFF, 0xFF, 0xFF, 0x7F],
                    2 => [0, 0, 0, 0x80],
                    3 => [0, 0, 0, 0],
                    _ => [0xFF, 0x7F],
                };
                int at = random.Next(edged.Length);
                edge.AsSpan(0, Math.Min(edge.Length, edged.Length - at)).CopyTo(edged.AsSpan(at));
                return edged;
            default:
                byte[] other = real[random.Next(real.Count)];
                return [.. one[..random.Next(one.Length + 1)], .. other[random.Next(other.Length)..]];
        }
    }
}
