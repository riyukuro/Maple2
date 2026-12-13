using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Maple2.Lab;

namespace Maple2.Server.Tests.Lab;

// Play, console, handlers, error text, host functions, threads, cost and a fuzz run.
public class LabScriptTests {
    [Test]
    public void ConsoleKeepsStateAndPlayResetsIt() {
        using var lab = new LabHarness();
        lab.PlayOk("x = 5");
        Assert.That(lab.Script.Execute("y = x * 2").Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(lab.Script.Execute("y").Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(lab.Script.Execute("x, y, 'z'").Status, Is.EqualTo(LabStatus.Ok));
        lab.PlayOk("assert(x == nil and y == nil)");
        Assert.That(lab.Log, Is.EqualTo(new[] { "10", "5\t10\tz" }));
    }

    [Test]
    public void PlayFreesThePreviousState() {
        using var lab = new LabHarness();
        for (int i = 0; i < 3; i++) {
            lab.PlayOk("x = 1");
            Assert.That(lab.Script.OpenStates, Is.EqualTo(1));
        }
        lab.Play("while true do end");
        Assert.That(lab.Script.OpenStates, Is.Zero);
        lab.PlayOk("x = 1");
        lab.Script.Close();
        Assert.That(lab.Script.OpenStates, Is.Zero);
    }

    [Test]
    public void ConsoleWithoutPlayStartsAState() {
        using var lab = new LabHarness();
        Assert.That(lab.Script.IsRunning, Is.False);
        lab.Script.Execute("a = 1");
        lab.Script.Execute("a + 1");
        Assert.That(lab.Log, Is.EqualTo(new[] { "2" }));
    }

    [Test]
    public void ConsoleErrorKeepsTheState() {
        using var lab = new LabHarness();
        lab.PlayOk("n = 1");
        LabResult result = lab.Script.Execute("error('nope')");
        Assert.That(result.Message, Is.EqualTo("[lab] line 1: nope"));
        lab.Script.Execute("n");
        Assert.That(lab.Log, Is.EqualTo(new[] { "1" }));
    }

    // A console line's value is returned, so a failing call in it is a tail call with no position: the error still names
    // line 1.
    [Test]
    public void ConsoleTailCallErrorNamesLineOne() {
        using var lab = new LabHarness();
        lab.PlayOk("function f() error('nope', 2) end");
        Assert.That(lab.Script.Execute("f()").Message, Is.EqualTo("[lab] line 1: nope"));
    }

    [Test]
    public void ConsoleSyntaxErrorReportsThePlainForm() {
        using var lab = new LabHarness();
        LabResult result = lab.Script.Execute("x = = 1");
        Assert.That(result.Message, Does.StartWith("[lab] line 1: unexpected symbol near '='"));
    }

    [Test]
    public void ErrorTextHasTheScriptLine() {
        using var lab = new LabHarness();
        Assert.That(lab.Play("local a = 1\n\nerror('boom')").Message, Is.EqualTo("[lab] line 3: boom"));
        Assert.That(lab.Play("\nlocal t = nil\nlocal x = t.field").Message,
            Is.EqualTo("[lab] line 3: attempt to index a nil value (local 't')"));
        Assert.That(lab.Play("\n\n\n\nlocal x = math.floor('a')").Message,
            Is.EqualTo("[lab] line 5: bad argument #1 to 'floor' (number expected, got string)"));
        Assert.That(lab.Play("x = \n").Message, Is.EqualTo("[lab] line 2: unexpected symbol near <eof>"));
        Assert.That(lab.Play("\nerror({})").Message, Is.EqualTo("[lab] line 2: (error object is a table value)"));
        Assert.That(lab.Play("\nerror(42)").Message, Is.EqualTo("[lab] line 2: 42"));
        Assert.That(lab.Play("\nerror('plain', 0)").Message, Is.EqualTo("[lab] line 2: plain"));
    }

    [Test]
    public void SandboxErrorsPointAtTheScriptLine() {
        using var lab = new LabHarness();
        Assert.That(lab.Play("\ntable.insert(nil, 1)").Message,
            Is.EqualTo("[lab] line 2: bad argument #1 to 'insert' (table expected, got nil)"));
        Assert.That(lab.Play("\n\nxpcall(error, function(m) error('again') end, 'x')").Message,
            Is.EqualTo("[lab] line 3: again"));
    }

    [Test]
    public void HandlersRunWithArguments() {
        using var lab = new LabHarness();
        lab.PlayOk("function OnEnter(name, level, ok, ratio) log(name, level, ok, ratio, math.type(level)) end");
        lab.Script.BeginTick();
        LabResult result = lab.Script.CallHandler("OnEnter", "Ann", 30, true, 0.5);
        Assert.That(result.Status, Is.EqualTo(LabStatus.Ok), result.Message);
        Assert.That(lab.Log, Is.EqualTo(new[] { "Ann\t30\ttrue\t0.5\tinteger" }));
    }

    [Test]
    public void MissingHandlerAndNoScriptAreReported() {
        using var lab = new LabHarness();
        Assert.That(lab.Script.CallHandler("OnEnter").Status, Is.EqualTo(LabStatus.NotRunning));
        lab.PlayOk("OnEnter = 5");
        Assert.That(lab.Script.CallHandler("OnEnter").Status, Is.EqualTo(LabStatus.NoHandler));
        Assert.That(lab.Script.CallHandler("OnLeave").Status, Is.EqualTo(LabStatus.NoHandler));
    }

    [Test]
    public void HandlerReadsGlobalsRawly() {
        using var lab = new LabHarness();
        lab.PlayOk("setmetatable(_G, {__index = function() while true do end end})");
        Assert.That(lab.Script.CallHandler("OnEnter").Status, Is.EqualTo(LabStatus.NoHandler));
    }

    [Test]
    public void RepeatedHandlerErrorsStopTheScript() {
        using var lab = new LabHarness();
        lab.PlayOk("function bad() error('x') end");
        Assert.That(lab.Script.CallHandler("bad").Status, Is.EqualTo(LabStatus.Error));
        Assert.That(lab.Script.CallHandler("bad").Status, Is.EqualTo(LabStatus.Error));
        LabResult third = lab.Script.CallHandler("bad");
        Assert.That(third.Status, Is.EqualTo(LabStatus.Stopped));
        Assert.That(third.Stop, Is.EqualTo(LabStop.HandlerErrors));
        Assert.That(lab.Script.IsRunning, Is.False);
        Assert.That(lab.Cooldowns.IsCoolingDown(1, out _), Is.False);
    }

    [Test]
    public void HostFunctionsAreCalled() {
        var api = new LabApi();
        api.Register("add", args => (long) args[0]! + (long) args[1]!);
        api.Register("describe", args => string.Join(",", args.Select(a => a switch {
            null => "nil",
            LabOpaque o => o.TypeName,
            _ => $"{a.GetType().Name}:{a}",
        })));
        api.Register("fail", _ => throw new LabScriptException("not here"));
        api.Register("broken", _ => throw new InvalidOperationException("secret detail"));
        api.Register("wrongType", _ => new object());
        using var lab = new LabHarness(api: api);
        lab.PlayOk("log(add(2, 3)) log(describe(nil, true, 1, 1.5, 's', {}, print))");
        Assert.That(lab.Log, Is.EqualTo(new[] {
            "5",
            "nil,Boolean:True,Int64:1,Double:1.5,String:s,table,function",
        }));
        Assert.That(lab.Play("\nfail()").Message, Is.EqualTo("[lab] line 2: not here"));
        Assert.That(lab.Play("\n\nbroken()").Message, Is.EqualTo("[lab] line 3: broken: internal error"));
        Assert.That(lab.Play("wrongType()").Message, Is.EqualTo("[lab] line 1: wrongType: internal error"));
    }

    [Test]
    public void HostFunctionCannotReenterTheScript() {
        var api = new LabApi();
        LabScript? script = null;
        api.Register("reenter", _ => script!.Play("x = 1").Status.ToString());
        using var lab = new LabHarness(api: api);
        script = lab.Script;
        Assert.That(lab.Play("reenter()").Message, Is.EqualTo("[lab] line 1: reenter: internal error"));
    }

    [Test]
    public void HostFunctionCannotReenterWithAConsoleLine() {
        // A console line nests a plain call, so the refusal is seen without freeing the running state.
        var api = new LabApi();
        LabScript? script = null;
        string? inner = null;
        api.Register("reenter", _ => inner = script!.Execute("1").Status.ToString());
        using var lab = new LabHarness(api: api);
        script = lab.Script;
        Assert.That(lab.Play("reenter()").Message, Is.EqualTo("[lab] line 1: reenter: internal error"));
        Assert.That(inner, Is.Null);
    }

    [TestCase("print")]
    [TestCase("string")]
    [TestCase("__index")]
    [TestCase("1abc")]
    [TestCase("end")]
    public void ReservedNamesCannotBeRegistered(string name) {
        var api = new LabApi();
        Assert.Throws<ArgumentException>(() => api.Register(name, _ => null));
    }

    [Test]
    public void LogIsCappedPerRun() {
        using var lab = new LabHarness();
        lab.PlayOk("for i = 1, 500 do log(i) end log(string.rep('y', 5000))");
        Assert.That(lab.Log, Has.Count.EqualTo(201));
        Assert.That(lab.Log[199], Is.EqualTo("200"));
        Assert.That(lab.Log[200], Is.EqualTo("[lab] log limit reached"));
        lab.Log.Clear();
        lab.Script.Execute("log(string.rep('y', 5000))");
        Assert.That(lab.Log.Single(), Has.Length.EqualTo(1000));
    }

    [Test]
    public void OtherThreadsAreRefused() {
        using var lab = new LabHarness();
        lab.PlayOk("function h() end");
        Exception? seen = null;
        var thread = new Thread(() => {
            try {
                lab.Script.CallHandler("h");
            } catch (Exception ex) {
                seen = ex;
            }
        });
        thread.Start();
        thread.Join();
        Assert.That(seen, Is.TypeOf<InvalidOperationException>());
        Assert.That(lab.Script.CallHandler("h").Status, Is.EqualTo(LabStatus.Ok));
    }

    [Test]
    public void CloseFreesTheState() {
        using var lab = new LabHarness();
        lab.PlayOk("t = {} for i = 1, 1000 do t[i] = i end");
        Assert.That(lab.Script.MemoryBytes, Is.GreaterThan(0));
        lab.Script.Close();
        Assert.That(lab.Script.IsRunning, Is.False);
        Assert.That(lab.Script.MemoryBytes, Is.Zero);
    }

    // Cost: memory of an idle state and the overhead of one handler call, printed for the report.
    [Test]
    public void IdleStateAndCallCost() {
        using var lab = new LabHarness();
        lab.PlayOk("function OnTick() end");
        long idle = lab.Script.MemoryBytes;

        const int calls = 20_000;
        for (int i = 0; i < 1000; i++) {
            lab.Script.BeginTick();
            lab.Script.CallHandler("OnTick");
        }
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < calls; i++) {
            lab.Script.BeginTick();
            lab.Script.CallHandler("OnTick");
        }
        double callNs = watch.Elapsed.TotalMilliseconds * 1e6 / calls;

        lab.PlayOk("function OnHit(a, b) log(a, b) end");
        lab.Log.Clear();
        watch.Restart();
        for (int i = 0; i < calls; i++) {
            lab.Script.BeginTick();
            lab.Script.CallHandler("OnHit", 7L, "x");
            if (lab.Log.Count > 100) {
                lab.Log.Clear();
            }
        }
        double logCallNs = watch.Elapsed.TotalMilliseconds * 1e6 / calls;

        watch.Restart();
        for (int i = 0; i < 200; i++) {
            lab.PlayOk("function OnTick() end");
        }
        double playUs = watch.Elapsed.TotalMilliseconds * 1e3 / 200;

        TestContext.Out.WriteLine($"lab cost: idle state {idle} bytes, empty handler call {callNs:F0} ns, "
                                  + $"handler with 2 args + log {logCallNs:F0} ns, fresh state + Play {playUs:F0} us");
        Assert.That(idle, Is.LessThan(256 * 1024));
        Assert.That(callNs, Is.LessThan(50_000));
    }

    // The worst pattern call the cost limit still allows, timed for the report.
    [Test]
    public void AllowedPatternWorstCase() {
        using var lab = new LabHarness();
        lab.PlayOk("function worst(s) return s:find('a*b') end function plain(s) return s:find('aab', 1, true) end");
        double worstMs = 0;
        foreach (int n in new[] { 300, 500 }) {
            var watch = Stopwatch.StartNew();
            lab.Script.BeginTick();
            LabResult result = lab.Script.Execute($"worst(string.rep('a', {n}))");
            Assert.That(result.Status, Is.EqualTo(LabStatus.Ok), result.Message);
            worstMs = Math.Max(worstMs, watch.Elapsed.TotalMilliseconds);
        }
        LabResult refused = lab.Script.Execute("worst(string.rep('a', 600))");
        TestContext.Out.WriteLine($"lab pattern: largest allowed 'a*b' search took {worstMs:F2} ms; n=600: {refused.Message}");
        Assert.That(refused.Message, Does.Contain("pattern too complex"));
        Assert.That(worstMs, Is.LessThan(50));
    }

    // Random mixes of script fragments with a fixed seed: every run ends with a result, never a crash or
    // a hang, and the host stays usable.
    [Test]
    public void FuzzNeverCrashes() {
        string[] fragments = [
            "local t = {}", "for i = 1, 1e9 do t[i] = i end", "while true do end", "x = (x or 0) + 1",
            "local s = string.rep('ab', 1000)", "s = s .. s", "s:find('(.-)(.-)b')", "s:gsub('a', '%0%0')",
            "pcall(error)", "error('e')", "coroutine.wrap(function() coroutine.yield() end)()",
            "local co = coroutine.create(function() while true do coroutine.yield() end end)",
            "coroutine.resume(co)", "setmetatable(t, {__index = function(t, k) return t[k] end})",
            "local _ = t.missing", "table.sort({3, 2, 1}, function(a, b) return a > b end)",
            "table.insert(t, 1)", "table.remove(t)", "table.move({1, 2}, 1, 2, 3)", "string.format('%q', s)",
            "utf8.char(72, 105)", "math.random(1, 10)", "select('#', table.unpack({1, 2, 3}))",
            "log(x)", "print(t)", "function OnTick(a) x = (x or 0) + (a or 1) end", "goto done ::done::",
            "local function f(n) if n > 0 then return f(n - 1) end end f(100)",
            "getmetatable('').__index", "collectgarbage('count')", "xpcall(nil, nil)", "string.rep('', 1e18)",
            "table.concat(t, ',')", "string.byte(s, 1, -1)", "tostring(nil)", "rawset(_G, 'y', 1)", "#t",
        ];
        string[] junk = [
            "do", "end", "if x then", "return", "(", ")", "[[", "]]", "--[[", "'", "\"", "\\", "<", ">", "close",
            "local", "=", "..",
        ];
        var budget = LabBudget.Default with { CooldownHits = int.MaxValue };
        var random = new Random(20261213);
        var counts = new Dictionary<LabStatus, int>();
        LabHarness.Isolated(budget, lab => {
            var watch = Stopwatch.StartNew();
            int runs = 0;
            while (runs < 2000 && watch.ElapsedMilliseconds < 20_000) {
                int parts = random.Next(1, 12);
                string source = string.Join(random.Next(3) == 0 ? " " : "\n",
                    Enumerable.Range(0, parts).Select(_ => random.Next(8) == 0
                        ? junk[random.Next(junk.Length)]
                        : fragments[random.Next(fragments.Length)]));
                if (random.Next(8) == 0) {
                    char[] chars = source.ToCharArray();
                    chars[random.Next(chars.Length)] = (char) random.Next(32, 127);
                    source = new string(chars);
                }
                LabResult result = random.Next(3) == 0 ? lab.Script.Execute(source) : lab.Play(source);
                counts[result.Status] = counts.GetValueOrDefault(result.Status) + 1;
                if (result.Status != LabStatus.Ok) {
                    Assert.That(result.Message, Does.StartWith("[lab] "), source);
                }
                lab.Script.BeginTick();
                lab.Script.CallHandler("OnTick", random.Next(100));
                runs++;
            }
            lab.PlayOk("assert(1 + 1 == 2)");
            TestContext.Out.WriteLine($"lab fuzz: {runs} runs in {watch.ElapsedMilliseconds} ms: "
                                      + string.Join(", ", counts.Select(c => $"{c.Key} {c.Value}")));
            Assert.That(runs, Is.GreaterThan(50));
        }, 60_000);
    }
}
