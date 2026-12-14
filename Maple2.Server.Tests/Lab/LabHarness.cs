using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System;
using Maple2.Lab;

namespace Maple2.Server.Tests.Lab;

internal sealed class FakeTime : TimeProvider {
    private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => now;

    public void Advance(TimeSpan span) => now += span;
}

/// <summary>A budget clock that moves only when a test moves it, or by StepMs on each read.</summary>
internal sealed class FakeTicks : TimeProvider {
    private long ticks = 1_000_000;

    public double StepMs { get; init; }

    public override long GetTimestamp() {
        long now = ticks;
        AdvanceMs(StepMs);
        return now;
    }

    public void AdvanceMs(double ms) => ticks += (long) (ms * TimestampFrequency / 1000.0);
}

internal sealed class LabHarness : IDisposable {
    public readonly List<string> Log = [];
    public readonly FakeTime Time = new();
    public readonly LabBudget Budget;
    public readonly LabCooldowns Cooldowns;
    public readonly LabScript Script;

    public LabHarness(LabBudget? budget = null, LabApi? api = null, long seed = 1, TimeProvider? clock = null) {
        Budget = budget ?? LabBudget.Default;
        Cooldowns = new LabCooldowns(Budget, Time);
        Script = new LabScript(api ?? new LabApi(), Budget, Cooldowns, 1, seed, Log.Add, clock);
    }

    public LabResult Play(string source) => Script.Play(source);

    /// <summary>Plays a script that must finish without error.</summary>
    public void PlayOk(string source) {
        LabResult result = Script.Play(source);
        Assert.That(result.Status, Is.EqualTo(LabStatus.Ok), result.Message);
    }

    public void Dispose() => Script.Dispose();

    /// <summary>
    /// Runs body with a new harness on its own thread (a field-thread sized stack) and fails when it does not
    /// finish in time, so a hang fails the test instead of the run.
    /// </summary>
    public static void Isolated(LabBudget? budget, Action<LabHarness> body, int timeoutMs = 30_000, LabApi? api = null) {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() => {
            try {
                using var lab = new LabHarness(budget, api);
                body(lab);
            } catch (Exception ex) {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        }, 1536 * 1024) {
            IsBackground = true,
        };
        thread.Start();
        if (!thread.Join(timeoutMs)) {
            Assert.Fail($"the script did not finish in {timeoutMs} ms");
        }
        failure?.Throw();
    }
}
