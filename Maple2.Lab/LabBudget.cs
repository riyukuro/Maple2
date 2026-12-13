namespace Maple2.Lab;

/// <summary>Limits for one lab script. A hit stops the script and frees its Lua state.</summary>
public sealed record LabBudget {
    /// <summary>VM instructions for the top level of Play and for one console line.</summary>
    public long PlayInstructions { get; init; } = 1_000_000;
    /// <summary>VM instructions for one handler call.</summary>
    public long CallbackInstructions { get; init; } = 50_000;
    /// <summary>Wall time for all handler calls in one room tick together.</summary>
    public double TickWallMs { get; init; } = 2;
    /// <summary>Wall time for the top level of Play and for one console line.</summary>
    public double PlayWallMs { get; init; } = 100;
    /// <summary>Bytes the script may hold, counted by the state's allocator.</summary>
    public long MemoryBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>Largest script source in UTF-8 bytes.</summary>
    public int ChunkBytes { get; init; } = 64 * 1024;
    /// <summary>Instructions between two budget checks (the count hook period).</summary>
    public int HookPeriod { get; init; } = 1000;
    /// <summary>Hits inside CooldownWindow that start a cooldown.</summary>
    public int CooldownHits { get; init; } = 3;
    public TimeSpan CooldownWindow { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan CooldownLength { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>Handler runtime errors in one Play session that stop the script.</summary>
    public int HandlerErrorLimit { get; init; } = 3;
    /// <summary>
    /// Upper bound on the estimated work of one string pattern call (find, match, gmatch, gsub). The hook cannot
    /// stop a running match, so the bound keeps the worst allowed call near the tick wall time.
    /// </summary>
    public double PatternCostLimit { get; init; } = 1e6;
    /// <summary>Log lines per Play, console line or room tick (all handler calls between two BeginTick calls); one notice follows the last.</summary>
    public int LogLinesPerRun { get; init; } = 200;
    /// <summary>Longest log line in characters.</summary>
    public int LogLineChars { get; init; } = 1000;

    public static readonly LabBudget Default = new();
}
