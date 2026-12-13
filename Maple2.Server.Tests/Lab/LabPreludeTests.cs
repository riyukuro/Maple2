using System.Collections.Generic;
using System.Linq;
using Maple2.Lab;

namespace Maple2.Server.Tests.Lab;

// The prelude: hidden host functions, globals built on them, the event function and its error count.
public class LabPreludeTests {
    private static LabApi Api(string prelude, List<string>? seen = null) {
        var api = new LabApi { Prelude = prelude };
        api.RegisterHidden("twice", args => args[0] is long n ? n * 2 : throw new LabScriptException("twice: bad number"));
        api.Register("plain", _ => "p");
        api.RegisterHidden("note", args => {
            seen?.Add(args[0]?.ToString() ?? "nil");
            return null;
        });
        return api;
    }

    private const string Prelude = """
        local H = ...
        local error = error
        function twice(n)
          local ok, r = H.twice(n)
          if not ok then error(r, 2) end
          return r
        end
        return function(ev, a)
          if ev == "bad" then error("event failed") end
          H.note(ev .. ":" .. tostring(a))
          if on_event then on_event(ev, a) end
        end
        """;

    [Test]
    public void HiddenFunctionsOnlyReachThePrelude() {
        using var lab = new LabHarness(api: Api(Prelude));
        lab.PlayOk("assert(twice(21) == 42) assert(plain() == 'p') assert(__twice == nil and _G.__twice == nil) assert(note == nil)");
        LabResult bad = lab.Play("local x = twice('a')");
        Assert.That(bad.Status, Is.EqualTo(LabStatus.Error));
        Assert.That(bad.Message, Is.EqualTo("[lab] line 1: twice: bad number"));
    }

    [Test]
    public void EventFunctionGetsTheArguments() {
        var seen = new List<string>();
        using var lab = new LabHarness(api: Api(Prelude, seen));
        lab.PlayOk("got = {} function on_event(ev, a) got[#got + 1] = ev .. a end");
        lab.Script.BeginTick();
        Assert.That(Event(lab, "timer", "t1").Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(Event(lab, "npc_dead", 7).Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(seen, Is.EqualTo(new[] { "timer:t1", "npc_dead:7" }));
        Assert.That(lab.Script.Execute("assert(got[1] == 'timert1' and got[2] == 'npc_dead7')").Status, Is.EqualTo(LabStatus.Ok));
    }

    // A host call that stalled (a GC pause in the log) may fill the tick: the event then waits for the next tick,
    // as in the room, and runs there.
    private static LabResult Event(LabHarness lab, string ev, object? a) {
        LabResult result = lab.Script.CallEvent(ev, a);
        if (result.Status == LabStatus.TickFull) {
            lab.Script.BeginTick();
            result = lab.Script.CallEvent(ev, a);
        }
        return result;
    }

    [Test]
    public void EventFunctionIsPerState() {
        using var lab = new LabHarness(api: Api(Prelude));
        Assert.That(lab.Script.CallEvent("x").Status, Is.EqualTo(LabStatus.NotRunning));
        lab.PlayOk("n = 0 function on_event() n = n + 1 end");
        lab.Script.CallEvent("x");
        lab.PlayOk("assert(n == nil) function on_event() end");
        Assert.That(lab.Script.CallEvent("x").Status, Is.EqualTo(LabStatus.Ok));
    }

    [Test]
    public void NoEventFunctionIsNoHandler() {
        using var lab = new LabHarness(api: Api("local H = ..."));
        lab.PlayOk("x = 1");
        Assert.That(lab.Script.CallEvent("x").Status, Is.EqualTo(LabStatus.NoHandler));
    }

    [Test]
    public void ThreeEventErrorsStopTheScript() {
        using var lab = new LabHarness(api: Api(Prelude));
        lab.PlayOk("function on_event(ev) if ev == 'boom' then error('handler broke') end end");
        LabResult first = lab.Script.CallEvent("boom");
        Assert.That(first.Status, Is.EqualTo(LabStatus.Error));
        Assert.That(first.Message, Is.EqualTo("[lab] line 1: handler broke"));
        Assert.That(lab.Script.CallEvent("bad").Status, Is.EqualTo(LabStatus.Error));
        LabResult third = lab.Script.CallEvent("boom");
        Assert.That(third.Status, Is.EqualTo(LabStatus.Stopped));
        Assert.That(third.Stop, Is.EqualTo(LabStop.HandlerErrors));
        Assert.That(lab.Script.IsRunning, Is.False);
    }

    [Test]
    public void PreludeErrorFailsThePlay() {
        using var lab = new LabHarness(api: Api("error('broken prelude')"));
        LabResult result = lab.Play("x = 1");
        Assert.That(result.Ok, Is.False);
    }

    [TestCase("__x")]
    [TestCase("log")]
    public void HiddenNamesFollowTheRules(string name) {
        var api = new LabApi();
        Assert.Throws<System.ArgumentException>(() => api.RegisterHidden(name, _ => null));
    }

    [Test]
    public void HiddenAndPublicMayShareAName() {
        var api = new LabApi { Prelude = "local H = ... local f = H.v function v2() local ok, r = f() return r end" };
        api.Register("v", _ => 1L);
        api.RegisterHidden("v", _ => 2L);
        Assert.Throws<System.ArgumentException>(() => api.RegisterHidden("v", _ => 3L));
        using var lab = new LabHarness(api: api);
        lab.PlayOk("assert(v() == 1 and v2() == 2)");
        Assert.That(api.Functions.Select(f => f.Name), Is.EqualTo(new[] { "v", "__v" }));
    }
}
