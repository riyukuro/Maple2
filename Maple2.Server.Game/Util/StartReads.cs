using System.Diagnostics;
using Serilog;

namespace Maple2.Server.Game.Util;

/// <summary>
/// The reads a server does ahead when it starts, one named step after the other. Every row they read is also read when
/// it is asked for, so a step that fails is logged and costs time later, never the start. The steps left when limit is
/// over (a slow or lost database, where each one may wait for its timeout) are left out.
/// </summary>
public sealed class StartReads(TimeSpan limit, ILogger logger) {
    private readonly Stopwatch time = Stopwatch.StartNew();
    private readonly List<string> skipped = [];

    // A read with no count to give.
    public void Step(string name, Action read) {
        Step(name, () => {
            read();
            return 1;
        });
    }

    // read answers how many rows it found; none in a table the ingest fills is worth a warning.
    public void Step(string name, Func<int> read) {
        if (time.Elapsed >= limit) {
            skipped.Add(name);
            return;
        }

        try {
            if (read() == 0) {
                logger.Warning("Start: no {Rows} in the metadata database. Rerun Ingest!", name);
            }
        } catch (Exception ex) {
            logger.Error(ex, "Start: could not read {Rows} ahead, they are read when they are asked for", name);
        }
    }

    public void End() {
        if (skipped.Count > 0) {
            logger.Warning("Start: the metadata database is slow, not read ahead after {Limit}: {Rows}", limit, string.Join(", ", skipped));
        }
        logger.Information("Start: metadata read ahead in {Elapsed} ms", time.ElapsedMilliseconds);
    }
}
