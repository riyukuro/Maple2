using System.Diagnostics;
using System.Globalization;

namespace Maple2.Server.Game.Util;

/// <summary>
/// Says what ran in a field's update that took long. Everything of a field (its players' packets, its npcs) runs on the
/// field's one thread, so a long update is what its players feel as lag. SLOW_FIELD_UPDATE_MS sets from how many
/// milliseconds on an update is written to the log; not set or 0: off, and nothing is measured.
/// </summary>
internal sealed class FieldUpdateWatch {
    public const string Option = "SLOW_FIELD_UPDATE_MS";
    public static int LimitMs { get; internal set; } = Parse(Environment.GetEnvironmentVariable(Option));

    // The steps that took the most are named, the others summed up.
    private const int Named = 6;

    private readonly int limitMs;
    private readonly Dictionary<string, (long Ticks, int Count, long Longest)> steps = [];
    private long start;
    private long mark;
    private long ended;
    private TimeSpan pause;
    private (long Ran, long Waited)? core;

    private FieldUpdateWatch(int limitMs) => this.limitMs = limitMs;

    public static FieldUpdateWatch? Create() => LimitMs > 0 ? new FieldUpdateWatch(LimitMs) : null;

    internal static int Parse(string? value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int ms) ? ms : 0;

    public void Begin() {
        steps.Clear();
        pause = GC.GetTotalPauseDuration();
        core = CoreTimes();
        start = mark = Stopwatch.GetTimestamp();
    }

    /// <summary>What ran since the last mark is step's.</summary>
    public void Mark(string step) {
        long now = Stopwatch.GetTimestamp();
        long took = now - mark;
        mark = now;
        (long ticks, int count, long longest) = steps.GetValueOrDefault(step);
        steps[step] = (ticks + took, count + 1, Math.Max(longest, took));
    }

    /// <summary>The line for an update that took long, or null.</summary>
    public string? End() {
        long now = Stopwatch.GetTimestamp();
        long before = ended;
        ended = now;
        double took = Ms(now - start);
        if (took < limitMs) {
            return null;
        }

        var ordered = steps.OrderByDescending(step => step.Value.Ticks).ToList();
        string named = string.Join(", ", ordered.Take(Named).Select(step => string.Create(CultureInfo.InvariantCulture,
            $"{step.Key} {Ms(step.Value.Ticks):0} ms ({step.Value.Count}x, longest {Ms(step.Value.Longest):0})")));
        string line = string.Create(CultureInfo.InvariantCulture,
            $"{took:0} ms: {named}, others {Ms(ordered.Skip(Named).Sum(step => step.Value.Ticks)):0} ms; stopped for the garbage collector {(GC.GetTotalPauseDuration() - pause).TotalMilliseconds:0} ms");
        // The rest of the time the thread waited for something: an answer, a lock, a disk.
        if (core is { } from && CoreTimes() is { } to) {
            line += string.Create(CultureInfo.InvariantCulture, $"; on a core {(to.Ran - from.Ran) / 1e6:0} ms, waited for a free core {(to.Waited - from.Waited) / 1e6:0} ms");
        }
        return before == 0 ? line : line + string.Create(CultureInfo.InvariantCulture, $"; {Ms(start - before):0} ms after the one before");
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    // Linux only: how long this thread ran and how long it was ready but had no core, in nanoseconds.
    private static (long Ran, long Waited)? CoreTimes() {
        if (!OperatingSystem.IsLinux()) {
            return null;
        }
        try {
            string[] values = File.ReadAllText("/proc/thread-self/schedstat").Split(' ');
            return (long.Parse(values[0], CultureInfo.InvariantCulture), long.Parse(values[1], CultureInfo.InvariantCulture));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException) {
            return null; // A kernel without it.
        }
    }
}
