using System;
using System.Collections.Generic;
using Maple2.Lab;

namespace Maple2.Server.Tests.Lab;

// Escapes: a script reaches nothing outside its state, and nothing it can call runs without the budget.
public class LabSandboxTests {
    [TestCase("io")]
    [TestCase("os")]
    [TestCase("debug")]
    [TestCase("package")]
    [TestCase("require")]
    [TestCase("load")]
    [TestCase("loadstring")]
    [TestCase("loadfile")]
    [TestCase("dofile")]
    [TestCase("string.dump")]
    [TestCase("math.randomseed")]
    [TestCase("_G.load")]
    [TestCase("_ENV.dofile")]
    public void LibraryOutsideTheSandboxIsNil(string name) {
        using var lab = new LabHarness();
        lab.PlayOk($"assert({name} == nil, '{name} is reachable')");
    }

    [Test]
    public void AllowedLibrariesWork() {
        using var lab = new LabHarness();
        lab.PlayOk("""
            assert(string.format("%d-%s", 3, "x") == "3-x")
            assert(("abc"):upper() == "ABC")
            local t = {3, 1, 2}
            table.sort(t)
            table.insert(t, 4)
            table.insert(t, 1, 0)
            assert(table.concat(t, ",") == "0,1,2,3,4")
            assert(table.remove(t) == 4 and table.remove(t, 1) == 0)
            assert(table.concat(table.move({1, 2, 3}, 1, 3, 2), ",") == "1,1,2,3")
            assert(math.floor(2.5) == 2 and math.random(1, 1) == 1)
            local co = coroutine.wrap(function(a) local b = coroutine.yield(a + 1) return b * 2 end)
            assert(co(1) == 2 and co(5) == 10)
            assert(utf8.len("abc") == 3)
            assert(type(collectgarbage("count")) == "number")
            assert(select(2, xpcall(error, function(m) return "handled " .. m end, "x")) == "handled x")
            """);
    }

    [Test]
    public void StringMetatableIsLocked() {
        using var lab = new LabHarness();
        lab.PlayOk("""
            assert(getmetatable("") == false)
            assert(not pcall(function() getmetatable("").__index = {} end))
            assert(not pcall(setmetatable, "", {}))
            assert(("x"):rep(3) == "xxx")
            """);
    }

    [Test]
    public void StringRepThroughTheMetatableIsTheGuardedOne() {
        LabHarness.Isolated(null, lab => {
            lab.PlayOk("""assert(("").rep("", math.maxinteger) == "")""");
        }, 5_000);
    }

    [TestCase("setmetatable({}, {__gc = function() end})")]
    [TestCase("setmetatable({}, {__gc = false})")]
    [TestCase("setmetatable({}, {__gc = true})")]
    public void FinalizersAreRefused(string call) {
        using var lab = new LabHarness();
        LabResult result = lab.Play("\n" + call);
        Assert.That(result.Status, Is.EqualTo(LabStatus.Error));
        Assert.That(result.Message, Is.EqualTo("[lab] line 2: setmetatable: __gc is not allowed"));
    }

    [Test]
    public void FinalizerAddedAfterSetmetatableNeverRuns() {
        using var lab = new LabHarness();
        // Lua marks an object for finalization only when its metatable has __gc at setmetatable time.
        lab.PlayOk("""
            ran = false
            local mt = {}
            setmetatable({}, mt)
            mt.__gc = function() ran = true end
            collectgarbage("count")
            """);
        lab.Script.Execute("for i = 1, 1000 do local t = {} end");
        lab.Script.Execute("log(ran)");
        Assert.That(lab.Log, Is.EqualTo(new[] { "false" }));
    }

    [TestCase("collect")]
    [TestCase("stop")]
    [TestCase("step")]
    [TestCase("incremental")]
    public void CollectgarbageAllowsOnlyCount(string option) {
        using var lab = new LabHarness();
        LabResult result = lab.Play($"collectgarbage(\"{option}\")");
        Assert.That(result.Message, Is.EqualTo("[lab] line 1: collectgarbage: only \"count\" is allowed"));
    }

    [TestCase("local x <close> = nil", 1)]
    [TestCase("\nlocal x < close > = nil", 2)]
    [TestCase("local x <--[[ c ]] close> = nil", 1)]
    [TestCase("local x <\nclose\n> = nil", 2)]
    public void ToBeClosedVariablesAreRefused(string source, int line) {
        using var lab = new LabHarness();
        LabResult result = lab.Play(source);
        Assert.That(result.Message, Is.EqualTo($"[lab] line {line}: to-be-closed variables are not allowed"));
    }

    [TestCase("-- local x <close> = nil")]
    [TestCase("local s = '<close>'")]
    [TestCase("local s = [==[ <close> ]==]")]
    [TestCase("local a, b = 1 < 2, 3 > 2 local close = 1 assert(close < 2 and 3 > close)")]
    public void CloseInsideCommentsAndStringsRuns(string source) {
        using var lab = new LabHarness();
        lab.PlayOk(source);
    }

    [Test]
    public void ConstAttributeIsAllowed() {
        using var lab = new LabHarness();
        lab.PlayOk("local x <const> = 5 assert(x == 5)");
    }

    [Test]
    public void XpcallHandlerRunsUnderTheBudget() {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play("xpcall(error, function() while true do end end)");
            Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions));
        });
    }

    [Test]
    public void PcallCannotSwallowTheStop() {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play("while true do pcall(function() while true do end end) end");
            Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions));
            Assert.That(lab.Script.IsRunning, Is.False);
        });
    }

    [Test]
    public void CoroutineCannotSwallowTheStop() {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play("""
                while true do
                  local co = coroutine.create(function() while true do end end)
                  coroutine.resume(co)
                  coroutine.close(co)
                end
                """);
            Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions));
        });
    }

    [Test]
    public void ResumingAFreshCoroutineEachStepIsCharged() {
        // Each new coroutine restarts the hook count; without a charge this loop never reaches the hook.
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play("while true do coroutine.wrap(function() for i = 1, 900 do end end)() end");
            Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions));
        });
    }

    [Test]
    public void YieldLoopIsStopped() {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play("""
                local co = coroutine.wrap(function() while true do coroutine.yield() end end)
                while true do co() end
                """);
            Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions));
        });
    }

    [Test]
    public void TableInsertWithAHugeLengthIsStopped() {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play("""
                local t = setmetatable({}, {__len = function() return math.maxinteger - 1 end})
                table.insert(t, 1, 0)
                """);
            Assert.That(result.Stop, Is.EqualTo(LabStop.Instructions));
        });
    }

    [TestCase("table.remove(t, 1)")]
    [TestCase("table.move(t, 1, math.maxinteger - 1, 2)")]
    public void TableLoopsWithHugeRangesAreStopped(string call) {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play($"local t = setmetatable({{}}, {{__len = function() return math.maxinteger - 1 end}}) {call}");
            Assert.That(result.Status, Is.EqualTo(LabStatus.Stopped), result.Message);
        });
    }

    [TestCase("string.find(s, '.-.-.-.-.-b')")]
    [TestCase("string.match(s, '(.-)(.-)(.-)(.-)b')")]
    [TestCase("string.gsub(s, 'a*a*a*a*b', '')")]
    [TestCase("for m in string.gmatch(s, 'a-a-a-a-b') do end")]
    [TestCase("s:find('.-.-.-.-.-b')")]
    public void BacktrackingPatternsAreRefused(string call) {
        LabHarness.Isolated(null, lab => {
            LabResult result = lab.Play($"local s = string.rep('a', 20000)\n{call}");
            Assert.That(result.Status, Is.EqualTo(LabStatus.Error), result.Message);
            Assert.That(result.Message, Does.StartWith("[lab] line 2: pattern too complex for this string"));
        }, 10_000);
    }

    [Test]
    public void SimplePatternsOnLongStringsRun() {
        using var lab = new LabHarness();
        lab.PlayOk("""
            local s = string.rep("ab", 50000) .. "c"
            assert(s:find("c") == 100001)
            assert(s:find("c", 1, true) == 100001)
            assert(s:match("^(a)") == "a")
            assert(select(2, s:gsub("ab", "")) == 50000)
            """);
    }

    [Test]
    public void HostFunctionsTableIsNotReachable() {
        using var lab = new LabHarness();
        lab.PlayOk("""
            assert(__log == nil and __charge == nil)
            for k, v in pairs(_G) do assert(type(k) ~= "string" or k:sub(1, 2) ~= "__", k) end
            """);
    }

    [Test]
    public void RandomIsSeededPerRoom() {
        var first = new List<string>();
        var second = new List<string>();
        var other = new List<string>();
        Run(1, first);
        Run(1, second);
        Run(2, other);
        Assert.That(second, Is.EqualTo(first));
        Assert.That(other, Is.Not.EqualTo(first));

        static void Run(long seed, List<string> output) {
            using var lab = new LabHarness(seed: seed);
            lab.PlayOk("log(math.random(1, 1000000), math.random(1, 1000000), math.random())");
            output.AddRange(lab.Log);
        }
    }
}
