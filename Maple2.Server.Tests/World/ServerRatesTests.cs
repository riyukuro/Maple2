using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Maple2.Server.Core.Rates;
using Maple2.Server.World.Rates;

namespace Maple2.Server.Tests.World;

// The World's side of the server's rates: what is taken and what is refused, the event by the World's clock, and the
// one row that exists only while a rate is not 1x.
public class ServerRatesTests {
    // A clock the test moves; its timers run inside Advance, in the order of their times.
    private sealed class Clock : TimeProvider {
        private sealed class HandTimer(Clock clock, TimerCallback callback, object? state) : ITimer {
            public DateTimeOffset? At;

            public bool Change(TimeSpan dueTime, TimeSpan period) {
                At = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
                return true;
            }

            public void Run() {
                At = null;
                callback(state);
            }

            public void Dispose() => clock.timers.Remove(this);

            public System.Threading.Tasks.ValueTask DisposeAsync() {
                Dispose();
                return default;
            }
        }

        private readonly List<HandTimer> timers = [];
        private DateTimeOffset now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

        public int Made { get; private set; }
        public int Running => timers.Count(timer => timer.At != null);

        // How far the clock moves at each look at it.
        public TimeSpan Drift;

        public override DateTimeOffset GetUtcNow() {
            DateTimeOffset seen = now;
            now += Drift;
            return seen;
        }

        // The machine's clock is set: the timers go on with what they had left.
        public void Jump(TimeSpan time) {
            now += time;
            foreach (HandTimer timer in timers) {
                timer.At += time;
            }
        }

        // Every timer runs now, before its time.
        public void RunEarly() {
            foreach (HandTimer timer in timers.ToArray()) {
                timer.Run();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
            var timer = new HandTimer(this, callback, state);
            timer.Change(dueTime, period);
            timers.Add(timer);
            Made++;
            return timer;
        }

        public void Advance(TimeSpan time) {
            DateTimeOffset end = now + time;
            while (timers.Where(timer => timer.At <= end).MinBy(timer => timer.At) is { } next) {
                now = next.At!.Value > now ? next.At.Value : now;
                next.Run();
            }
            now = end;
        }
    }

    private sealed class Store : IRatesStore {
        public string? Row;
        public int Writes;
        public bool Fails;

        public string? Load() => Fails ? throw new InvalidOperationException("no database") : Row;

        void IRatesStore.Store(string? rates) {
            if (Fails) {
                throw new InvalidOperationException("no database");
            }
            Row = rates;
            Writes++;
        }
    }

    private static readonly RateSet Double = new(200, 200, 200, 200);

    private Clock clock = null!;
    private Store store = null!;
    private ServerRates rates = null!;
    private List<(RatePlan Plan, bool Started)> turned = null!;

    private long Seconds(double hours) => clock.GetUtcNow().AddHours(hours).ToUnixTimeSeconds();

    [SetUp]
    public void SetUp() {
        clock = new Clock();
        store = new Store();
        Start();
    }

    [TearDown]
    public void TearDown() => rates.Dispose();

    private void Start() {
        rates?.Dispose();
        rates = new ServerRates(store, clock);
        turned = [];
        rates.Turned += (plan, started) => turned.Add((plan, started));
    }

    // An owner who never sets a rate has no row, no write and no timer.
    [Test]
    public void NeverSet_NothingIsStoredOrTimed() {
        clock.Advance(TimeSpan.FromDays(3));
        Assert.Multiple(() => {
            Assert.That(rates.Plan, Is.EqualTo(RatePlan.One));
            Assert.That(rates.Plan.IsOne, Is.True);
            Assert.That(store.Writes, Is.Zero);
            Assert.That(clock.Made, Is.Zero);
            Assert.That(turned, Is.Empty);
        });
    }

    [Test]
    public void LastingRates_ChangeOnlyWhatIsNamed_AndOutliveTheWorld() {
        Assert.That(rates.SetAlways(new RateSet(200, 0, 150, 0)), Is.EqualTo((new RatePlan(new RateSet(200, 100, 150, 100), null), (string?) null, true)));
        rates.SetAlways(new RateSet(0, 300, 0, 0));
        Assert.That(store.Row, Is.EqualTo("200,300,150,100"));
        Start();
        Assert.That(rates.Plan, Is.EqualTo(new RatePlan(new RateSet(200, 300, 150, 100), null)));
        Assert.That(clock.Made, Is.Zero);

        // Back at 1x there is no row, as if none had ever been set.
        rates.SetAlways(RateSet.One);
        Assert.That(store.Row, Is.Null);
        Assert.That(rates.Plan.IsOne, Is.True);
    }

    [Test]
    public void TheSameAgain_IsNotWrittenAgain() {
        rates.SetAlways(Double);
        rates.SetAlways(Double);
        rates.EndEvent();
        Assert.That(store.Writes, Is.EqualTo(1));
    }

    [Test]
    public void AnEvent_StartsAndEndsByTheClock() {
        rates.SetAlways(new RateSet(150, 0, 0, 0));
        rates.SetEvent(new RateSet(0, 200, 0, 300), Seconds(1), Seconds(49));
        var planned = new RateSet(150, 200, 100, 300);
        Assert.That(rates.Plan.At(rates.Now), Is.EqualTo(new RateSet(150, 100, 100, 100)));

        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.That(turned, Is.Empty);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That(turned.Single().Started, Is.True);
        Assert.That(rates.Plan.At(rates.Now), Is.EqualTo(planned));

        // Over a day long: the timer waits in steps, which are told to nobody.
        clock.Advance(TimeSpan.FromHours(48) - TimeSpan.FromSeconds(1));
        Assert.That(turned, Has.Count.EqualTo(1));
        Assert.That(rates.Plan.At(rates.Now), Is.EqualTo(planned));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Multiple(() => {
            Assert.That(turned, Has.Count.EqualTo(2));
            Assert.That(turned[1], Is.EqualTo((new RatePlan(new RateSet(150, 100, 100, 100), null), false)));
            Assert.That(store.Row, Is.EqualTo("150,100,100,100"));
            Assert.That(clock.Running, Is.Zero);
        });
    }

    // The machine's clock was hours slow and is set right: the start and the end are told within a minute of their times.
    [Test]
    public void AClockThatIsSet_MovesTheStartAndTheEnd() {
        rates.SetEvent(Double, Seconds(10), Seconds(20));
        clock.Jump(TimeSpan.FromHours(12));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That(turned.Select(turn => turn.Started), Is.EqualTo(new[] { true }));

        clock.Jump(TimeSpan.FromHours(12));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That(turned.Select(turn => turn.Started), Is.EqualTo(new[] { true, false }));
        Assert.That((store.Row, clock.Running), Is.EqualTo(((string?) null, 0)));
    }

    // Set back behind a start that was told: the event is planned again, and its start is told again.
    [Test]
    public void AClockThatIsSetBack_StartsTheEventAgain() {
        rates.SetEvent(Double, Seconds(1), Seconds(20));
        clock.Advance(TimeSpan.FromHours(2));
        clock.Jump(TimeSpan.FromHours(-3));
        clock.Advance(TimeSpan.FromHours(3));
        Assert.That(turned.Select(turn => turn.Started), Is.EqualTo(new[] { true, true }));
    }

    // A timer runs up to a moment before its time, and the clock goes on while the tick is at work: whatever the two are,
    // the start and the end are told once each.
    [Test]
    public void ATimerThatRunsEarly_LosesNoStart() {
        for (int early = 0; early <= 12; early++) {
            clock = new Clock();
            store = new Store();
            Start();
            rates.SetEvent(Double, Seconds(0) + 10, Seconds(0) + 20);
            clock.Jump(TimeSpan.FromSeconds(10) - TimeSpan.FromMilliseconds(early));
            clock.Drift = TimeSpan.FromMilliseconds(1);
            clock.RunEarly();
            clock.Drift = TimeSpan.Zero;
            clock.Advance(TimeSpan.FromSeconds(30));
            Assert.That(turned.Select(turn => turn.Started), Is.EqualTo(new[] { true, false }), $"{early} ms early");
        }
    }

    [Test]
    public void AnEventWithoutAStart_RunsAtOnce() {
        rates.SetEvent(Double, 0, Seconds(2));
        Assert.That(rates.Plan.Runs(rates.Now), Is.True);
        Assert.That(turned, Is.Empty, "the change itself tells the channels");
        clock.Advance(TimeSpan.FromHours(2));
        Assert.That(turned.Single().Started, Is.False);
        Assert.That(store.Row, Is.Null);
    }

    [Test]
    public void AnEventTakenBackOrReplaced_LeavesNoTimerBehind() {
        rates.SetEvent(Double, Seconds(1), Seconds(2));
        rates.SetEvent(Double, Seconds(3), Seconds(4));
        Assert.That(clock.Running, Is.EqualTo(1));
        clock.Advance(TimeSpan.FromHours(2.5));
        Assert.That(turned, Is.Empty);
        rates.EndEvent();
        Assert.That(clock.Running, Is.Zero);
        clock.Advance(TimeSpan.FromHours(5));
        Assert.That(turned, Is.Empty);

        rates.SetAlways(Double);
        rates.SetEvent(Double, Seconds(1), Seconds(2));
        rates.Clear();
        Assert.That((rates.Plan, store.Row, clock.Running), Is.EqualTo((RatePlan.One, (string?) null, 0)));
    }

    [Test]
    public void AWorldThatStartsAgain_GoesOnWithTheEvent() {
        rates.SetEvent(Double, Seconds(1), Seconds(5));
        Assert.That(store.Row, Is.EqualTo($"100,100,100,100;200,200,200,200;{Seconds(1)};{Seconds(5)}"));
        rates.Dispose();
        clock.Advance(TimeSpan.FromHours(2));
        Start();
        Assert.That(rates.Plan.At(rates.Now), Is.EqualTo(Double));

        // Its end passed while the World was down.
        rates.Dispose();
        clock.Advance(TimeSpan.FromHours(4));
        Start();
        Assert.That((rates.Plan, store.Row, clock.Running), Is.EqualTo((RatePlan.One, (string?) null, 0)));
    }

    [TestCase(9, 0, 0, 0, "The monster exp rate is 0.1x to 100x.")]
    [TestCase(-1, 0, 0, 0, "The monster exp rate is 0.1x to 100x.")]
    [TestCase(0, 10001, 0, 0, "The quest exp rate is 0.1x to 100x.")]
    [TestCase(0, 0, int.MaxValue, 0, "The meso rate is 0.1x to 100x.")]
    [TestCase(200, 200, 200, 1001, "The drop rate is 0.1x to 10x.")]
    public void ANumberOutOfRange_IsRefused(int kill, int quest, int meso, int drop, string problem) {
        rates.SetAlways(new RateSet(150, 0, 0, 0));
        RatePlan before = rates.Plan;
        var asked = new RateSet(kill, quest, meso, drop);
        Assert.That(rates.SetAlways(asked), Is.EqualTo((before, problem, true)));
        Assert.That(rates.SetEvent(asked, 0, Seconds(1)), Is.EqualTo((before, problem, true)));
        Assert.That((rates.Plan, store.Writes), Is.EqualTo((before, 1)));
    }

    [Test]
    public void TheEdgesOfTheRange_AreTaken() {
        Assert.That(rates.SetAlways(new RateSet(10, 10000, 10000, 1000)).Problem, Is.Null);
        Assert.That(rates.SetAlways(new RateSet(10000, 10, 10, 10)).Problem, Is.Null);
    }

    [Test]
    public void AnEventsTimes_AreChecked() {
        (RateSet Rates, long Start, long End, string Problem)[] wrong = [
            (default, 0, Seconds(1), "The event needs a rate."),
            (Double, 0, 0, "The event's end has passed."),
            (Double, 0, Seconds(0), "The event's end has passed."),
            (Double, Seconds(-3), Seconds(-1), "The event's end has passed."),
            (Double, 0, long.MinValue, "The event's end has passed."),
            (Double, Seconds(2), Seconds(1), "The event ends before it starts."),
            (Double, Seconds(1), Seconds(1), "The event ends before it starts."),
            (Double, 0, long.MaxValue, "The event lies within 366 days from now."),
            (Double, Seconds(24 * 400), Seconds(24 * 401), "The event lies within 366 days from now."),
            (Double, -5, Seconds(1), "The event lies within 366 days from now."),
            (Double, long.MinValue, Seconds(1), "The event lies within 366 days from now."),
        ];
        foreach ((RateSet asked, long start, long end, string problem) in wrong) {
            Assert.That(rates.SetEvent(asked, start, end), Is.EqualTo((RatePlan.One, problem, true)), $"{start} to {end}");
        }
        Assert.That((store.Writes, clock.Made), Is.EqualTo((0, 0)));
    }

    [Test]
    public void AStoreThatFails_IsSaid_AndTheRatesStand() {
        store.Fails = true;
        Assert.That(rates.SetAlways(Double), Is.EqualTo((new RatePlan(Double, null), (string?) null, false)));
        Assert.That(rates.Plan.Always, Is.EqualTo(Double));
        Start();
        Assert.That(rates.Plan, Is.EqualTo(RatePlan.One));
    }

    // A row that is not one of ours never raises a rate.
    [TestCase("")]
    [TestCase("200")]
    [TestCase("200,200,200")]
    [TestCase("200,200,200,200,200")]
    [TestCase("200,0,200,200")]
    [TestCase("-200,200,200,200")]
    [TestCase("200,200,200,1001")]
    [TestCase("200,200,200,99999999999")]
    [TestCase("200,200,200,200;")]
    [TestCase("200,200,200,200;200,200,200,200;5")]
    [TestCase("200,200,200,200;200,200,200,200;6;5")]
    [TestCase("200,200,200,200;200,200,200,200;5;99999999999999999")]
    public void ARowThatIsNotUnderstood_IsOneTimes(string row) {
        Assert.That(ServerRates.Read(row), Is.Null);
        store.Row = row;
        Start();
        Assert.That(rates.Plan, Is.EqualTo(RatePlan.One));
    }
}
