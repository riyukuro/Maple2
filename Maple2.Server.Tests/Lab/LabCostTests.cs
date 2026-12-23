using System;
using System.Linq;
using System.Text.RegularExpressions;
using Maple2.Lab;

namespace Maple2.Server.Tests.Lab;

// Work the count hook cannot see: a stop inside a coroutine, long patterns, big single C calls, a call
// that runs past its deadline between two hook checks, host stalls, and what a script can learn or print.
public class LabCostTests {
    // A generic for's fourth value is closed when the loop is left. After a stop inside a coroutine,
    // closing that coroutine would run __close with the count hook off.
    private const string WrapForClose = """
        local f = coroutine.wrap(function()
          for _ in function() while true do end end, nil, nil, setmetatable({}, {__close = function() local n = 0 while true do n = n + 1 end end}) do end
        end)
        f()
        """;

    private const string CloseForClose = """
        local co = coroutine.create(function()
          for _ in function() while true do end end, nil, nil, setmetatable({}, {__close = function() while true do end end}) do end
        end)
        coroutine.resume(co)
        coroutine.close(co)
        """;

    private const string WrapForCloseMemory = """
        local f = coroutine.wrap(function()
          for _ in function() local t = {} local i = 0 while true do i = i + 1 t[i] = i end end, nil, nil, setmetatable({}, {__close = function() while true do end end}) do end
        end)
        f()
        """;

    [TestCase(WrapForClose)]
    [TestCase(CloseForClose)]
    public void StopInsideACoroutineNeverRunsItsCloseHandler(string source) {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play(source);
            Assert.That(result.Status, Is.EqualTo(LabStatus.Stopped), result.Message);
            Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions));
            Assert.That(lab.Script.IsRunning, Is.False);
            lab.PlayOk("log('after')");
        }, 10_000);
    }

    [TestCase(WrapForClose)]
    [TestCase(CloseForClose)]
    public void TimeStopInsideACoroutineNeverRunsItsCloseHandler(string source) {
        var budget = LabBudget.Default with { PlayInstructions = long.MaxValue, PlayWallMs = 50 };
        LabHarness.Isolated(budget, lab => {
            LabResult result = lab.Play(source);
            Assert.That(result.Stop, Is.EqualTo(LabStop.WallTime), result.Message);
        }, 10_000, clock: TimeProvider.System);
    }

    [Test]
    public void MemoryStopInsideACoroutineNeverRunsItsCloseHandler() {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play(WrapForCloseMemory);
            Assert.That(result.Status, Is.EqualTo(LabStatus.Stopped), result.Message);
            Assert.That(lab.Script.MemoryBytes, Is.Zero);
        }, 10_000);
    }

    [Test]
    public void CoroutinesStillWorkTheWayLuaDefinesThem() {
        using var lab = new LabHarness();
        lab.PlayOk("""
            local gen = coroutine.wrap(function(a) local b = coroutine.yield(a + 1) coroutine.yield(b * 2) return 'done' end)
            assert(gen(1) == 2) assert(gen(5) == 10) assert(gen() == 'done')
            local ok, e = pcall(gen)
            assert(not ok and e:find('cannot resume dead coroutine'))
            local bad = coroutine.wrap(function() error({code = 7}) end)
            local ok2, e2 = pcall(bad)
            assert(not ok2 and e2.code == 7)
            local co = coroutine.create(function() coroutine.yield(1) end)
            coroutine.resume(co)
            assert(coroutine.close(co) == true and coroutine.status(co) == 'dead')
            assert(not pcall(coroutine.wrap, 1))
            """);
    }

    [TestCase("\"a*[\" .. (\"b\"):rep(60000) .. \"]\"", 999)]
    [TestCase("\"a*[\" .. (\"b\"):rep(2000) .. \"]\"", 999)]
    [TestCase("\"a*\" .. (\"a\"):rep(1000) .. \"b\"", 999)]
    [TestCase("'(a*)%1b'", 100)]
    public void LongPatternsAreRefused(string pattern, int length) {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play($"local s, p = ('a'):rep({length}), {pattern}\nlocal at = s:find(p)");
            Assert.That(result.Status, Is.EqualTo(LabStatus.Error), result.Message);
            Assert.That(result.Message, Does.StartWith("[lab] line 2: pattern too complex for this string"));
        }, 10_000);
    }

    [Test]
    public void LongPatternInAHandlerIsRefused() {
        LabHarness.Isolated(null, lab => {
            lab.PlayOk("s = ('a'):rep(999) p = 'a*' .. ('a'):rep(1000) .. 'b' function onTick() return s:find(p) end");
            lab.Script.BeginTick();
            LabResult result = lab.Script.CallHandler("onTick");
            Assert.That(result.Status, Is.EqualTo(LabStatus.Error), result.Message);
            Assert.That(result.Message, Does.Contain("pattern too complex"));
        }, 10_000);
    }

    // Each of these loops spends almost all its time inside one C call per step. The budget clock stands still, so
    // only the charges can stop a loop, on any machine: the instruction budget must not pay for all the steps, which
    // are at most a few more than it pays for today. The work up to that stop fits the wall time of a Play (the
    // least of three).
    [TestCase("local t = {} for i = 1, 50000 do t[i] = (i * 7919) % 50001 end", "table.sort(t) local a = t[1] t[1] = t[#t] t[#t] = a", 4)]
    [TestCase("local s = ('a'):rep(256 * 1024)", "local u = s:upper() local r = s:reverse()", 31)]
    [TestCase("local s = ('a'):rep(256 * 1024)", "local u = s:lower()", 62)]
    [TestCase("local t = {} for i = 1, 25000 do t[i] = 'abcdefghij' end", "local s = table.concat(t)", 25)]
    [TestCase("local t = {} for i = 1, 25000 do t[i] = i end", "local n = select('#', table.unpack(t))", 39)]
    [TestCase("", "local s = ('ab'):rep(100000, ',')", 56)]
    [TestCase("local s = ('a'):rep(200000)", "local n = #string.format('%s%s', s, s)", 41)]
    public void BigLibraryCallsAreCharged(string setup, string step, int steps) {
        double least = double.MaxValue;
        for (int i = 0; i < 3; i++) {
            LabHarness.Isolated(null, lab => {
                WorkTime work = WorkTime.Start();
                LabResult result = lab.Play($"{setup}\nfor _ = 1, {steps} do {step} end");
                least = Math.Min(least, work.ElapsedMs);
                Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions), result.Message ?? $"the budget paid for {steps} steps");
            }, 10_000, clock: new FakeTicks());
        }
        Assert.That(least, Is.LessThan(LabBudget.Default.PlayWallMs));
    }

    [Test]
    public void SortOfLongStringsIsCharged() {
        // The default order compares two strings in one C call, so long strings cost length per compare.
        LabHarness.Isolated(null, lab => {
            WorkTime work = WorkTime.Start();
            LabResult result = lab.Play("local s = ('a'):rep(1000000) local t = {} for i = 1, 50000 do t[i] = s end\nwhile true do table.sort(t) end");
            Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions), result.Message);
            Assert.That(work.ElapsedMs, Is.LessThan(2_000));
        }, 10_000);
    }

    [Test]
    public void SortOfLongStringsInAHandlerIsCharged() {
        var budget = LabBudget.Default with { TickWallMs = 1_000 };
        LabHarness.Isolated(budget, lab => {
            lab.PlayOk("s = ('a'):rep(1000000) t = {} for i = 1, 3000 do t[i] = s end function onTick() while true do table.sort(t) end end");
            lab.Script.BeginTick();
            WorkTime work = WorkTime.Start();
            LabResult result = lab.Script.CallHandler("onTick");
            Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions), result.Message);
            Assert.That(work.ElapsedMs, Is.LessThan(200));
        }, 10_000);
    }

    [Test]
    public void BigLibraryCallsInAHandlerAreCharged() {
        var budget = LabBudget.Default with { TickWallMs = 1_000 };
        LabHarness.Isolated(budget, lab => {
            lab.PlayOk("s = ('a'):rep(256 * 1024) function onTick() while true do local u = s:upper() end end");
            lab.Script.BeginTick();
            LabResult result = lab.Script.CallHandler("onTick");
            Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions), result.Message);
        }, 10_000);
    }

    [Test]
    public void HandlerPastItsDeadlineIsStopped() {
        // No hook check runs during the call (fewer instructions than a period), so only the check after it can see
        // the overrun; string.rep charges over two periods first, so this is the script's own work, not a stall.
        var budget = LabBudget.Default with {
            HookPeriod = 100_000, CallbackInstructions = long.MaxValue, TickWallMs = 0.05, MemoryBytes = 16 * 1024 * 1024, PlayWallMs = 10_000,
        };
        LabHarness.Isolated(budget, lab => {
            lab.PlayOk("function slow() local s = string.rep('x', 3300000) for i = 1, 90000 do end end");
            lab.Script.BeginTick();
            LabResult result = lab.Script.CallHandler("slow");
            Assert.That(result.Stop, Is.EqualTo(LabStop.WallTime), result.Message);
            Assert.That(lab.Script.IsRunning, Is.False);
        }, clock: TimeProvider.System);
    }

    [Test]
    public void PlayPastItsDeadlineIsStopped() {
        var budget = LabBudget.Default with { HookPeriod = int.MaxValue, PlayInstructions = long.MaxValue, PlayWallMs = 0.5 };
        LabHarness.Isolated(budget, lab => {
            LabResult result = lab.Play("for i = 1, 900000 do end");
            Assert.That(result.Stop, Is.EqualTo(LabStop.WallTime), result.Message);
        }, clock: TimeProvider.System);
    }

    [Test]
    public void ChargedWorkPastTheDeadlineStopsWithoutAHookCheck() {
        // No hook check runs and the instruction limit is out of reach: only the charge's deadline check
        // can stop this.
        var budget = LabBudget.Default with { HookPeriod = int.MaxValue, PlayInstructions = long.MaxValue, PlayWallMs = 20 };
        LabHarness.Isolated(budget, lab => {
            WorkTime work = WorkTime.Start();
            LabResult result = lab.Play("local s = ('a'):rep(256 * 1024) for i = 1, 400000 do local u = s:upper() end");
            Assert.That(result.Stop, Is.EqualTo(LabStop.WallTime), result.Message);
            Assert.That(work.ElapsedMs, Is.LessThan(2_000));
        }, 10_000, clock: TimeProvider.System);
    }

    [Test]
    public void HostFunctionTimeDoesNotCountAgainstTheDeadlineCheck() {
        var budget = LabBudget.Default with { HookPeriod = int.MaxValue, TickWallMs = 1 };
        var clock = new FakeTicks();
        var api = new LabApi();
        api.Register("busy", _ => {
            clock.AdvanceMs(3);
            return null;
        });
        LabHarness.Isolated(budget, lab => {
            lab.PlayOk("function slow() busy() end");
            lab.Script.BeginTick();
            Assert.That(lab.Script.CallHandler("slow").Status, Is.EqualTo(LabStatus.Ok));
        }, api: api, clock: clock);
    }

    [Test]
    public void DeadlineIsCheckedAfterEachHostCall() {
        // A host call is one instruction, so a loop of them makes ~250 calls between two hook looks (every 1000
        // instructions). Past the first two hook periods the deadline is checked after each call: a loop of 1 ms
        // calls under a 20 ms limit stops near its 20th call, not at the next hook look.
        var budget = LabBudget.Default with { PlayWallMs = 20 };
        int calls = 0;
        var clock = new FakeTicks();
        var api = new LabApi();
        api.Register("busy", _ => {
            calls++;
            clock.AdvanceMs(1);
            return null;
        });
        LabHarness.Isolated(budget, lab => {
            LabResult result = lab.Play("for i = 1, 3000 do end while true do busy() end");
            Assert.That(result.Stop, Is.EqualTo(LabStop.WallTime), result.Message);
            Assert.That(calls, Is.LessThan(100));
        }, api: api, clock: clock);
    }

    [Test]
    public void WallTimeStopsCountAsHits() {
        var budget = LabBudget.Default with { PlayInstructions = long.MaxValue };
        LabHarness.Isolated(budget, lab => {
            Assert.That(lab.Play("while true do end").Stop, Is.EqualTo(LabStop.WallTime));
            Assert.That(lab.Play("while true do end").Stop, Is.EqualTo(LabStop.WallTime));
            LabResult third = lab.Play("while true do end");
            Assert.That(third.Stop, Is.EqualTo(LabStop.WallTime));
            Assert.That(third.Message, Does.EndWith("[lab] scripts are paused for 10 min after 3 limit hits"));
            Assert.That(lab.Play("log('hi')").Status, Is.EqualTo(LabStatus.CoolingDown));
        }, clock: new FakeTicks { StepMs = 1 });
    }

    [Test]
    public void HostStallIsNotALimitHit() {
        // A stall outside the script (here a slow host function) ends the call but does not count
        // towards the cooldown.
        var clock = new FakeTicks();
        var api = new LabApi();
        api.Register("stall", _ => {
            clock.AdvanceMs(120);
            return null;
        });
        LabHarness.Isolated(null, lab => {
            for (int i = 0; i < 3; i++) {
                LabResult result = lab.Play("stall() for i = 1, 3000 do end");
                Assert.That(result.Stop, Is.EqualTo(LabStop.WallTime), result.Message);
                Assert.That(result.Message, Does.Not.Contain("paused"));
            }
            lab.PlayOk("log('hi')");
        }, api: api, clock: clock);
    }

    [Test]
    public void LogIsCappedPerTick() {
        using var lab = new LabHarness(LabBudget.Default with { TickWallMs = 1_000 });
        lab.PlayOk("function chatty() for i = 1, 150 do log(i) end end");
        lab.Script.BeginTick();
        for (int i = 0; i < 3; i++) {
            Assert.That(lab.Script.CallHandler("chatty").Status, Is.EqualTo(LabStatus.Ok));
        }
        Assert.That(lab.Log, Has.Count.EqualTo(201));
        Assert.That(lab.Log[^1], Is.EqualTo("[lab] log limit reached"));
        lab.Log.Clear();
        lab.Script.BeginTick();
        Assert.That(lab.Script.CallHandler("chatty").Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(lab.Log, Has.Count.EqualTo(150));
    }

    [Test]
    public void ErrorsCarryNoHostPositions() {
        using var lab = new LabHarness();
        lab.PlayOk("""
            log(select(2, pcall(setmetatable, '', {})))
            log(select(2, pcall(string.rep)))
            log(select(2, pcall(string.format, '%d', 'x')))
            log(select(2, pcall(table.concat, {{}})))
            log(select(2, pcall(coroutine.wrap(function() error('inner') end))))
            """);
        Assert.That(lab.Log, Has.Count.EqualTo(5));
        foreach (string line in lab.Log) {
            Assert.That(line, Does.Not.Contain("labhost").And.Not.Match(@"^\?:\d+:"), line);
        }
        Assert.That(lab.Log[0], Does.Contain("bad argument #1 to 'setmetatable'"));
    }

    [Test]
    public void TostringShowsNoAddresses() {
        using var lab = new LabHarness();
        lab.PlayOk("""
            local t = {}
            log(tostring(t), tostring(t), tostring(print), tostring(coroutine.create(print)))
            log(string.format('%s|%s|%10s', t, print, t))
            print(t, {})
            log(tostring(setmetatable({}, {__tostring = function() return 'own' end})), tostring(1.5), tostring(nil))
            assert(tostring(t) ~= tostring({}))
            assert(not pcall(string.format, '%p', t))
            """);
        string all = string.Join("\n", lab.Log);
        Assert.That(all, Does.Not.Contain("0x"));
        Assert.That(lab.Log[0], Does.Match(@"^table: (\d+)\ttable: \1\tfunction: \d+\tthread: \d+$"));
        Assert.That(lab.Log[3], Is.EqualTo("own\t1.5\tnil"));
        Assert.That(Regex.IsMatch(lab.Log[1], @"^table: \d+\|function: \d+\| *table: \d+$"), lab.Log[1]);
    }
}
