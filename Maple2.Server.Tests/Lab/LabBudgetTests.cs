using System;
using System.Diagnostics;
using System.Threading;
using Maple2.Lab;

namespace Maple2.Server.Tests.Lab;

// Budgets: every limit stops the script cleanly, frees its state and leaves the host usable.
public class LabBudgetTests {
    [Test]
    public void InfiniteLoopStopsAtTheInstructionBudget() {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play("local x = 0\nwhile true do x = x + 1 end");
            Assert.That(result.Status, Is.EqualTo(LabStatus.Stopped));
            Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions));
            Assert.That(result.Message, Is.EqualTo("[lab] line 2: script stopped: used its instruction budget (1000000)"));
            Assert.That(lab.Script.IsRunning, Is.False);
        });
    }

    [Test]
    public void WorkUnderTheInstructionBudgetFinishes() {
        using var lab = new LabHarness();
        // Three instructions per step: about 600k of the 1M budget.
        lab.PlayOk("local x = 0 for i = 1, 200000 do x = x + i end assert(x == 20000100000)");
    }

    [Test]
    public void PlayStopsAtItsWallTime() {
        LabHarness.Isolated(LabBudget.Default with { PlayInstructions = long.MaxValue, PlayWallMs = 50 }, lab => {
            var watch = Stopwatch.StartNew();
            LabResult result = lab.Play("while true do end");
            Assert.That(result.Stop, Is.EqualTo(LabStop.WallTime));
            Assert.That(watch.ElapsedMilliseconds, Is.LessThan(2_000));
        });
    }

    [Test]
    public void HandlersShareTheTickWallTime() {
        var budget = LabBudget.Default with { CallbackInstructions = long.MaxValue, CooldownHits = 100 };
        LabHarness.Isolated(budget, lab => {
            lab.PlayOk("function spin() while true do end end function quick() end");
            lab.Script.BeginTick();
            var watch = Stopwatch.StartNew();
            LabResult result = lab.Script.CallHandler("spin");
            Assert.That(result.Stop, Is.EqualTo(LabStop.WallTime));
            Assert.That(watch.Elapsed.TotalMilliseconds, Is.LessThan(500));
        });
    }

    [Test]
    public void HostWorkPastThePlayWallTimeIsNoHit() {
        // Room work (bounded by its own unit caps) ran a Play line past its wall time after two hook periods of the
        // script's work: the line stops, as a handler call does, but the script's own time was nothing, so no hit.
        var clock = new FakeTicks();
        var budget = LabBudget.Default with { HookPeriod = 100, CooldownHits = 1 };
        var api = new LabApi();
        api.Register("work", _ => {
            clock.AdvanceMs(budget.PlayWallMs / 4);
            return null;
        });
        using var lab = new LabHarness(budget, api, clock: clock);
        LabResult result = lab.Play("for i = 1, 1000 do end for i = 1, 10 do work() end");
        Assert.That((result.Status, result.Stop), Is.EqualTo((LabStatus.Stopped, LabStop.WallTime)));
        Assert.That(lab.Cooldowns.IsCoolingDown(1, out _), Is.False);
    }

    [Test]
    public void OwnTimePastThePlayWallTimeIsAHit() {
        // The script's own time (the clock moves on each budget look, no host call) still stops the line with a hit.
        var clock = new FakeTicks { StepMs = 1 };
        var budget = LabBudget.Default with { HookPeriod = 100, CooldownHits = 1 };
        using var lab = new LabHarness(budget, clock: clock);
        LabResult result = lab.Play("for i = 1, 1000000 do end");
        Assert.That((result.Status, result.Stop), Is.EqualTo((LabStatus.Stopped, LabStop.WallTime)));
        Assert.That(lab.Cooldowns.IsCoolingDown(1, out _), Is.True);
    }

    [Test]
    public void SecondHandlerInAnUsedUpTickWaits() {
        // No hook check inside these short calls: host call time used up the tick, so the second call does not
        // run, and the script keeps running with no hit; it runs in the next tick.
        var budget = LabBudget.Default with { TickWallMs = 5, HookPeriod = 1_000_000, CooldownHits = 1 };
        var api = new LabApi();
        api.Register("busy", _ => {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 6) {
                Thread.SpinWait(100);
            }
            return null;
        });
        using var lab = new LabHarness(budget, api);
        lab.PlayOk("n = 0 function slow() n = n + 1 busy() end");
        lab.Script.BeginTick();
        Assert.That(lab.Script.CallHandler("slow").Status, Is.EqualTo(LabStatus.Ok));
        LabResult result = lab.Script.CallHandler("slow");
        Assert.That((result.Status, result.Stop, result.Message), Is.EqualTo((LabStatus.TickFull, LabStop.None, (string?) null)));
        Assert.That(lab.Script.IsRunning, Is.True);
        Assert.That(lab.Cooldowns.IsCoolingDown(1, out _), Is.False);
        lab.Script.BeginTick();
        Assert.That(lab.Script.CallHandler("slow").Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(lab.Script.Execute("n").Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(lab.Log, Is.EqualTo(new[] { "2" }));
    }

    [Test]
    public void RefusedHostCallsUseTheTick() {
        // Refused host calls (a script error caught by pcall) draw no units, but their time is the room thread's
        // too: the tick they used up holds the next call (TickFull, no hit) until the next tick.
        var budget = LabBudget.Default with { TickWallMs = 5, HookPeriod = 1_000_000, CooldownHits = 1 };
        var api = new LabApi();
        api.Register("refuse", _ => {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 2) {
                Thread.SpinWait(100);
            }
            throw new LabScriptException("refused");
        });
        using var lab = new LabHarness(budget, api);
        lab.PlayOk("n = 0 function slow() n = n + 1 for i = 1, 3 do assert(not pcall(refuse)) end end");
        lab.Script.BeginTick();
        Assert.That(lab.Script.CallHandler("slow").Status, Is.EqualTo(LabStatus.Ok));
        LabResult result = lab.Script.CallHandler("slow");
        Assert.That((result.Status, result.Stop, result.Message), Is.EqualTo((LabStatus.TickFull, LabStop.None, (string?) null)));
        Assert.That(lab.Script.IsRunning, Is.True);
        Assert.That(lab.Cooldowns.IsCoolingDown(1, out _), Is.False);
        lab.Script.BeginTick();
        Assert.That(lab.Script.CallHandler("slow").Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(lab.Script.Execute("n").Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(lab.Log, Is.EqualTo(new[] { "2" }));
    }

    [Test]
    public void OwnTimeOfAnEarlierCallUsesTheTick() {
        // A handler that worked 120 ms of a 200 ms tick leaves 80 ms: the next handler's 160 ms of work runs past it.
        // The two handlers' own time is the whole tick, so the stop is a hit, though the second ran under half the
        // tick on its own.
        var budget = LabBudget.Default with { TickWallMs = 200, HookPeriod = 100, CallbackInstructions = long.MaxValue, CooldownHits = 1 };
        var api = new LabApi();
        var clock = Stopwatch.StartNew();
        api.Register("now", _ => clock.Elapsed.TotalMilliseconds);
        LabHarness.Isolated(budget, lab => {
            lab.PlayOk("function spin(ms) local t0 = now() while now() - t0 < ms do for i = 1, 1000 do end end end");
            lab.Script.BeginTick();
            Assert.That(lab.Script.CallHandler("spin", 120).Status, Is.EqualTo(LabStatus.Ok));
            LabResult result = lab.Script.CallHandler("spin", 160);
            Assert.That((result.Status, result.Stop), Is.EqualTo((LabStatus.Stopped, LabStop.WallTime)));
            Assert.That(lab.Cooldowns.IsCoolingDown(1, out _), Is.True);
        }, api: api);
    }

    [Test]
    public void HostFilledTickThenOwnWorkIsNoHit() {
        // An earlier handler's host call used 400 ms of a 600 ms tick; the next handler's work runs past the 200 ms
        // left and is stopped, but the script's own time in the tick is a third of it: no hit, no pause. The 250 ms the
        // script worked in the tick before is not this tick's. Own time is wall time, so the sizes leave 100 ms for a
        // busy machine that takes the thread off the core.
        var budget = LabBudget.Default with { TickWallMs = 600, HookPeriod = 100, CallbackInstructions = long.MaxValue, CooldownHits = 1 };
        var api = new LabApi();
        api.Register("refuse", _ => {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 400) {
                Thread.SpinWait(100);
            }
            throw new LabScriptException("refused");
        });
        var clock = Stopwatch.StartNew();
        api.Register("now", _ => clock.Elapsed.TotalMilliseconds);
        using var lab = new LabHarness(budget, api);
        lab.PlayOk("function spin(ms) local t0 = now() while now() - t0 < ms do for i = 1, 1000 do end end end\n"
            + "function a() assert(not pcall(refuse)) end function b() while true do end end");
        lab.Script.BeginTick();
        Assert.That(lab.Script.CallHandler("spin", 250).Status, Is.EqualTo(LabStatus.Ok));
        lab.Script.BeginTick();
        Assert.That(lab.Script.CallHandler("a").Status, Is.EqualTo(LabStatus.Ok));
        LabResult result = lab.Script.CallHandler("b");
        Assert.That((result.Status, result.Stop), Is.EqualTo((LabStatus.Stopped, LabStop.WallTime)));
        Assert.That(lab.Script.IsRunning, Is.False);
        Assert.That(lab.Cooldowns.IsCoolingDown(1, out _), Is.False);
    }

    [Test]
    public void HostTimeThenOwnWorkPastHalfTheTickIsAHit() {
        // A host call used 40 ms of a 200 ms tick; the next handler works the 160 ms left: the script's own time is
        // past half the tick, so the stop is a hit, though own time and host time only just fill the tick together.
        var budget = LabBudget.Default with { TickWallMs = 200, HookPeriod = 100, CallbackInstructions = long.MaxValue, CooldownHits = 1 };
        var api = new LabApi();
        api.Register("refuse", _ => {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 40) {
                Thread.SpinWait(100);
            }
            throw new LabScriptException("refused");
        });
        using var lab = new LabHarness(budget, api);
        lab.PlayOk("function a() assert(not pcall(refuse)) end function b() while true do end end");
        lab.Script.BeginTick();
        Assert.That(lab.Script.CallHandler("a").Status, Is.EqualTo(LabStatus.Ok));
        LabResult result = lab.Script.CallHandler("b");
        Assert.That((result.Status, result.Stop), Is.EqualTo((LabStatus.Stopped, LabStop.WallTime)));
        Assert.That(lab.Cooldowns.IsCoolingDown(1, out _), Is.True);
    }

    [Test]
    public void OwnTimePastTheTickIsAHit() {
        // The script's own work running past what is left of the tick stops it with a hit.
        var budget = LabBudget.Default with { TickWallMs = 5, HookPeriod = 100, CallbackInstructions = long.MaxValue, CooldownHits = 1 };
        LabHarness.Isolated(budget, lab => {
            lab.PlayOk("function quick() end function spin() while true do end end");
            lab.Script.BeginTick();
            Assert.That(lab.Script.CallHandler("quick").Status, Is.EqualTo(LabStatus.Ok));
            LabResult result = lab.Script.CallHandler("spin");
            Assert.That((result.Status, result.Stop), Is.EqualTo((LabStatus.Stopped, LabStop.WallTime)));
            Assert.That(lab.Script.IsRunning, Is.False);
            Assert.That(lab.Cooldowns.IsCoolingDown(1, out _), Is.True);
        });
    }

    [Test]
    public void HostWorkPastTheTickIsNoHit() {
        // Room work ran the call past its deadline; the script's next two hook periods stop it, but its own time
        // stayed far under the tick, so no hit.
        var budget = LabBudget.Default with { TickWallMs = 20, HookPeriod = 100, CallbackInstructions = long.MaxValue, CooldownHits = 1 };
        var api = new LabApi();
        api.Register("busy", _ => {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 25) {
                Thread.SpinWait(100);
            }
            return null;
        });
        using var lab = new LabHarness(budget, api);
        lab.PlayOk("function f() busy() for i = 1, 1000 do end end");
        lab.Script.BeginTick();
        LabResult result = lab.Script.CallHandler("f");
        Assert.That((result.Status, result.Stop), Is.EqualTo((LabStatus.Stopped, LabStop.WallTime)));
        Assert.That(lab.Cooldowns.IsCoolingDown(1, out _), Is.False);
    }

    [Test]
    public void ShortCallThatRanLongIsNoStop() {
        // Fewer than two hook periods of work that took longer than the tick (here: the hook never looks, as when
        // the thread is preempted in a short call): a stall, so the call ends Ok and uses none of the tick.
        var budget = LabBudget.Default with { TickWallMs = 1, HookPeriod = 1_000_000_000, CooldownHits = 1 };
        LabHarness.Isolated(budget, lab => {
            lab.PlayOk("function long() local x = 0 for i = 1, 3000000 do x = x + i end end function quick() end");
            lab.Script.BeginTick();
            var watch = Stopwatch.StartNew();
            Assert.That(lab.Script.CallHandler("long").Status, Is.EqualTo(LabStatus.Ok));
            Assert.That(watch.Elapsed.TotalMilliseconds, Is.GreaterThan(1), "the call ran longer than the tick");
            Assert.That(lab.Script.CallHandler("quick").Status, Is.EqualTo(LabStatus.Ok));
            Assert.That(lab.Script.IsRunning, Is.True);
            Assert.That(lab.Cooldowns.IsCoolingDown(1, out _), Is.False);
        });
    }

    [Test]
    public void HookLookAfterAStallIsNoStop() {
        // Each call does fewer than one hook period of work after a host call that ran past the tick, so the hook
        // looks at most once per call: past the deadline at one period is a stall, not a stop.
        var budget = LabBudget.Default with { TickWallMs = 1, HookPeriod = 100, CallbackInstructions = long.MaxValue, CooldownHits = 1 };
        var api = new LabApi();
        api.Register("busy", _ => {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 2) {
                Thread.SpinWait(100);
            }
            return null;
        });
        using var lab = new LabHarness(budget, api);
        lab.PlayOk("n = 0 function f() busy() n = n + 1 local x = 0 for i = 1, 15 do x = x + i end end");
        for (int i = 0; i < 20; i++) {
            lab.Script.BeginTick();
            LabResult result = lab.Script.CallHandler("f");
            Assert.That(result.Status, Is.EqualTo(LabStatus.Ok), result.Message);
        }
        Assert.That(lab.Script.Execute("n").Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(lab.Log, Is.EqualTo(new[] { "20" }));
    }

    [Test]
    public void ChargeAfterAStallIsNoStop() {
        // A library charge of one and a half hook periods after a host call that ran past the tick: still under two
        // periods of work, so a stall, not a stop.
        var budget = LabBudget.Default with {
            TickWallMs = 1, HookPeriod = 100_000, CallbackInstructions = long.MaxValue, MemoryBytes = 16 * 1024 * 1024, CooldownHits = 1,
        };
        var api = new LabApi();
        api.Register("busy", _ => {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 3) {
                Thread.SpinWait(100);
            }
            return null;
        });
        using var lab = new LabHarness(budget, api);
        lab.PlayOk("function f() busy() local s = string.rep('x', 2400000) end");
        lab.Script.BeginTick();
        LabResult result = lab.Script.CallHandler("f");
        Assert.That(result.Status, Is.EqualTo(LabStatus.Ok), result.Message);
        Assert.That(lab.Script.IsRunning, Is.True);
    }

    [Test]
    public void BeginTickRefillsTheWallTime() {
        using var lab = new LabHarness();
        lab.PlayOk("function quick() local x = 0 for i = 1, 100 do x = x + i end end");
        for (int i = 0; i < 1000; i++) {
            lab.Script.BeginTick();
            LabResult result = lab.Script.CallHandler("quick");
            Assert.That(result.Status, Is.EqualTo(LabStatus.Ok), result.Message);
        }
    }

    [Test]
    public void HandlerStopsAtTheCallbackInstructionBudget() {
        // The clock stands still: on a busy machine 50000 instructions can take longer than the tick's 2 ms.
        using var lab = new LabHarness(clock: new FakeTicks());
        lab.PlayOk("function slow() for i = 1, 100000 do end end function fine() for i = 1, 10000 do end end");
        lab.Script.BeginTick();
        Assert.That(lab.Script.CallHandler("fine").Status, Is.EqualTo(LabStatus.Ok));
        LabResult result = lab.Script.CallHandler("slow");
        Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions));
        Assert.That(result.Message, Does.StartWith("[lab] line 1: script stopped: used its instruction budget (50000)"));
    }

    [Test]
    public void HugeStringRepStopsAtTheMemoryBudget() {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play("local s = string.rep('x', 1 << 30)");
            Assert.That(result.Stop, Is.EqualTo(LabStop.Memory), result.Message);
            Assert.That(lab.Script.MemoryBytes, Is.Zero);
            Assert.That(lab.Script.PeakMemoryBytes, Is.LessThanOrEqualTo(lab.Budget.MemoryBytes));
        });
    }

    [Test]
    public void MemoryErrorCaughtByPcallStillStops() {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play("""
                for i = 1, 100 do pcall(string.rep, 'x', 1 << 30) end
                local keep = {}
                for i = 1, 100 do keep[i] = i end
                """);
            Assert.That(result.Stop, Is.EqualTo(LabStop.Memory), result.Message);
            Assert.That(lab.Script.PeakMemoryBytes, Is.LessThanOrEqualTo(lab.Budget.MemoryBytes));
        });
    }

    [Test]
    public void TableBombStopsAtTheMemoryBudget() {
        LabHarness.Isolated(LabBudget.Default with { PlayInstructions = 100_000_000, PlayWallMs = 10_000 }, lab => {
            LabResult result = lab.Play("local t = {} for i = 1, 1e9 do t[i] = {i} end");
            Assert.That(result.Stop, Is.EqualTo(LabStop.Memory), result.Message);
            Assert.That(lab.Script.PeakMemoryBytes, Is.LessThanOrEqualTo(lab.Budget.MemoryBytes));
        });
    }

    [Test]
    public void StringConcatBombStopsAtTheMemoryBudget() {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play("local s = 'x' while true do s = s .. s end");
            Assert.That(result.Stop, Is.EqualTo(LabStop.Memory), result.Message);
            Assert.That(lab.Script.PeakMemoryBytes, Is.LessThanOrEqualTo(lab.Budget.MemoryBytes));
        });
    }

    [Test]
    public void AllocatorIsInstalledAndRefusesAtTheCap() {
        // A small cap: the state's own allocations are counted from the start, a script reaches the cap and no
        // further, and the stop frees every counted byte.
        var budget = LabBudget.Default with { MemoryBytes = 256 * 1024 };
        using var lab = new LabHarness(budget);
        lab.PlayOk("kept = string.rep('x', 64 * 1024)");
        Assert.That(lab.Script.MemoryBytes, Is.GreaterThan(64 * 1024).And.LessThanOrEqualTo(budget.MemoryBytes));
        LabResult result = lab.Play("local parts = {} for i = 1, 100 do parts[i] = string.rep(tostring(i), 8 * 1024) end");
        Assert.That(result.Stop, Is.EqualTo(LabStop.Memory), result.Message);
        Assert.That(lab.Script.MemoryBytes, Is.Zero);
        Assert.That(lab.Script.PeakMemoryBytes, Is.GreaterThan(192 * 1024).And.LessThanOrEqualTo(budget.MemoryBytes));
    }

    [Test]
    public void MemoryUnderTheBudgetIsUsable() {
        using var lab = new LabHarness();
        lab.PlayOk("local s = string.rep('x', 1024 * 1024) assert(#s == 1048576)");
    }

    [TestCase("local function f(n) return f(n + 1) + 1 end f(1)")]
    [TestCase("local t = setmetatable({}, {__index = function(t, k) return t[k] end}) local _ = t.x")]
    [TestCase("local mt = {} mt.__tostring = function(t) return tostring(t) end print(setmetatable({}, mt))")]
    [TestCase("local function f() return coroutine.wrap(f)() end f()")]
    [TestCase("local function f() return string.gsub('x', 'x', f) end f()")]
    public void DeepRecursionEndsWithoutCrashing(string source) {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play(source);
            Assert.That(result.Status, Is.EqualTo(LabStatus.Error).Or.EqualTo(LabStatus.Stopped), result.Message);
            Assert.That(result.Message, Does.StartWith("[lab] "));
            lab.PlayOk("assert(1 + 1 == 2)");
        });
    }

    [Test]
    public void HugeChunkIsRefusedBeforeCompiling() {
        using var lab = new LabHarness();
        string source = "local x = 1\n" + new string('-', 70_000);
        LabResult result = lab.Play(source);
        Assert.That(result.Status, Is.EqualTo(LabStatus.Error));
        Assert.That(result.Message, Is.EqualTo($"[lab] error: script is too large ({source.Length} bytes, limit 65536)"));
        Assert.That(lab.Script.IsRunning, Is.False);
        Assert.That(lab.Cooldowns.IsCoolingDown(1, out _), Is.False);
    }

    [Test]
    public void ChunkAtTheLimitRuns() {
        using var lab = new LabHarness();
        string source = "local x = 1\n--" + new string('-', 65536 - 14);
        Assert.That(source.Length, Is.EqualTo(65536));
        lab.PlayOk(source);
    }

    [Test]
    public void ThreeHitsStartTheCooldown() {
        LabHarness.Isolated(null, lab => {
            Assert.That(lab.Play("while true do end").Status, Is.EqualTo(LabStatus.Stopped));
            Assert.That(lab.Play("while true do end").Status, Is.EqualTo(LabStatus.Stopped));
            LabResult third = lab.Play("while true do end");
            Assert.That(third.Message, Does.EndWith("[lab] scripts are paused for 10 min after 3 limit hits"));

            LabResult paused = lab.Play("log('hi')");
            Assert.That(paused.Status, Is.EqualTo(LabStatus.CoolingDown));
            Assert.That(paused.Message, Is.EqualTo("[lab] scripts are paused for 10 min after 3 limit hits"));
            Assert.That(lab.Script.Execute("log('hi')").Status, Is.EqualTo(LabStatus.CoolingDown));
            Assert.That(lab.Log, Is.Empty);

            lab.Time.Advance(TimeSpan.FromMinutes(9));
            Assert.That(lab.Play("log('hi')").Message, Is.EqualTo("[lab] scripts are paused for 1 min after 3 limit hits"));
            lab.Time.Advance(TimeSpan.FromMinutes(1));
            lab.PlayOk("log('hi')");
            Assert.That(lab.Log, Is.EqualTo(new[] { "hi" }));
        });
    }

    [Test]
    public void HitsOutsideTheWindowDoNotAdd() {
        LabHarness.Isolated(null, lab => {
            for (int i = 0; i < 5; i++) {
                Assert.That(lab.Play("while true do end").Message, Does.Not.Contain("paused"));
                lab.Time.Advance(TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(1)));
            }
            lab.PlayOk("log('hi')");
        });
    }

    [Test]
    public void CooldownIsPerOwner() {
        var time = new FakeTime();
        var cooldowns = new LabCooldowns(LabBudget.Default, time);
        for (int i = 0; i < 3; i++) {
            cooldowns.RecordHit(7);
        }
        Assert.That(cooldowns.IsCoolingDown(7, out TimeSpan left), Is.True);
        Assert.That(left, Is.EqualTo(TimeSpan.FromMinutes(10)));
        Assert.That(cooldowns.IsCoolingDown(8, out _), Is.False);
    }
}
