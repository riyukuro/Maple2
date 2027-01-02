using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Server.World.Login;

namespace Maple2.Server.Tests.World;

// PasswordWork: a bounded number of password checks at once, on threads that are not the pool's.
public class PasswordWorkTests {
    [Test]
    public void AtMostItsSlotsRunAtOnce_OnTheirOwnThreads() {
        var work = new PasswordWork(2);
        int running = 0, most = 0;
        bool pool = false;

        Task<int>[] all = Enumerable.Range(0, 12).Select(i => work.TryRun(() => {
            int now = Interlocked.Increment(ref running);
            int seen;
            while (now > (seen = Volatile.Read(ref most)) && Interlocked.CompareExchange(ref most, now, seen) != seen) { }
            if (Thread.CurrentThread.IsThreadPoolThread) {
                Volatile.Write(ref pool, true);
            }
            Thread.Sleep(20);
            Interlocked.Decrement(ref running);
            return i;
        })!).ToArray();

        Assert.That(Task.WhenAll(all).Result, Is.EqualTo(Enumerable.Range(0, 12)));
        Assert.That(most, Is.EqualTo(2));
        Assert.That(pool, Is.False);
    }

    [Test]
    public void TooManyWaiting_IsRefused_UntilOneEnds() {
        var work = new PasswordWork(1, 1);
        using var hold = new ManualResetEventSlim();
        Task<int> first = work.TryRun(() => {
            hold.Wait();
            return 1;
        })!;
        Task<int> second = work.TryRun(() => 2)!;

        Assert.That(work.TryRun(() => 3), Is.Null);
        hold.Set();
        Assert.That(first.Result + second.Result, Is.EqualTo(3));
        Assert.That(work.TryRun(() => 4)?.Result, Is.EqualTo(4));
    }

    [Test]
    public void AFailedCheck_GivesItsSlotBack() {
        var work = new PasswordWork(1, 0);
        for (int i = 0; i < 3; i++) {
            Task<int>? failed = work.TryRun<int>(() => throw new FormatException("bad hash"));
            Assert.That(failed, Is.Not.Null);
            Assert.ThrowsAsync<FormatException>(async () => await failed!);
        }
    }

    // The line is as long as the time allows: of checks that take 15 s, four end within a minute.
    [Test]
    public void TheLine_HasThePlacesThereIsTimeFor() {
        long now = 0;
        var work = new PasswordWork(1, 32, TimeSpan.FromMinutes(1), () => Interlocked.Read(ref now));
        Assert.That(work.Places, Is.EqualTo(33), "checks of half a second");
        for (int i = 0; i < 40; i++) {
            Assert.That(work.TryRun(() => Interlocked.Add(ref now, 15_000))!.Wait(TimeSpan.FromMinutes(1)), Is.True);
        }
        Assert.That(work.Places, Is.EqualTo(4));

        using var hold = new ManualResetEventSlim();
        var line = new List<Task<bool>>();
        while (work.TryRun(() => hold.Wait(TimeSpan.FromMinutes(1))) is { } check) {
            line.Add(check);
            Assert.That(line, Has.Count.LessThan(100), "the line has an end");
        }
        hold.Set();
        Assert.That(line, Has.Count.EqualTo(4));
        Assert.That(Task.WaitAll(line.ToArray(), TimeSpan.FromMinutes(1)), Is.True);
    }

    // A machine that stood still for an hour during one check: the line stays open.
    [Test]
    public void OneLongCheck_DoesNotCloseTheLine() {
        long now = 0;
        var work = new PasswordWork(2, 32, TimeSpan.FromMinutes(1), () => Interlocked.Read(ref now));
        for (int i = 0; i < 40; i++) {
            Assert.That(work.TryRun(() => Interlocked.Add(ref now, 3_600_000))!.Wait(TimeSpan.FromMinutes(1)), Is.True);
        }
        Assert.That(work.Places, Is.GreaterThanOrEqualTo(2 * 4));
    }

    // The one before it took longer than thought: what comes up too late does not run, and its place is free again.
    [Test]
    public void ACheckWhoseTurnComesTooLate_IsNeverStarted() {
        long now = 0;
        var work = new PasswordWork(1, 1, TimeSpan.FromMinutes(1), () => Interlocked.Read(ref now));
        using var hold = new ManualResetEventSlim();
        bool ran = false;
        Task<bool> first = work.TryRun(() => hold.Wait(TimeSpan.FromMinutes(1)))!;
        Task<bool> late = work.TryRun(() => ran = true)!;
        Interlocked.Add(ref now, 59_900);
        hold.Set();

        Assert.CatchAsync<OperationCanceledException>(async () => await late);
        Assert.That(first.Result, Is.True);
        Assert.That(ran, Is.False);
        Assert.That(work.TryRun(() => 4)?.Result, Is.EqualTo(4));
    }

    // The slot never comes: the answer still does.
    [Test]
    public void WithoutASlotInTime_TheCheckIsGivenUp() {
        var work = new PasswordWork(1, 1, TimeSpan.FromMilliseconds(200));
        using var hold = new ManualResetEventSlim();
        bool ran = false;
        Task<bool> first = work.TryRun(() => hold.Wait(TimeSpan.FromMinutes(1)))!;
        Task<bool> late = work.TryRun(() => ran = true)!;

        Assert.CatchAsync<OperationCanceledException>(async () => await late);
        Assert.That(first.IsCompleted, Is.False);
        hold.Set();
        Assert.That(first.Result, Is.True);
        Assert.That(ran, Is.False);
    }

    // The login server gave up, or is gone: no core is spent on the check.
    [Test]
    public void ACheckWhoseCallerIsGone_IsNeverStarted() {
        var work = new PasswordWork(1, 1);
        using var hold = new ManualResetEventSlim();
        using var gone = new CancellationTokenSource();
        bool ran = false;
        Task<bool> first = work.TryRun(() => hold.Wait(TimeSpan.FromMinutes(1)))!;
        Task<bool> left = work.TryRun(() => ran = true, gone: gone.Token)!;
        Assert.That(work.TryRun(() => 3), Is.Null);
        gone.Cancel();

        Assert.CatchAsync<OperationCanceledException>(async () => await left);
        Task<int>? next = work.TryRun(() => 3);
        hold.Set();
        Assert.That(next?.Result, Is.EqualTo(3), "its place is free while the first one still runs");
        Assert.That(first.Result, Is.True);
        Assert.That(ran, Is.False);
    }

    [Test]
    public void AnAddress_GetsAPlaceOnlyWhileMoreAreFreeThanItHas() {
        var work = new PasswordWork(1, 7, TimeSpan.FromMinutes(1));
        using var hold = new ManualResetEventSlim();
        var line = new List<Task<bool>>();
        int Fill(string address) {
            int taken = 0;
            while (work.TryRun(() => hold.Wait(TimeSpan.FromMinutes(1)), address) is { } check) {
                line.Add(check);
                Assert.That(line, Has.Count.LessThan(100), "the line has an end");
                taken++;
            }
            return taken;
        }

        int first = Fill("203.0.113.7"), second = Fill("198.51.100.1"), again = Fill("203.0.113.7"), newcomer = Fill("192.0.2.1");
        hold.Set();
        Assert.That(Task.WaitAll(line.ToArray(), TimeSpan.FromMinutes(1)), Is.True);
        Assert.That((first, second, again, newcomer), Is.EqualTo((4, 2, 0, 1)));
        Assert.That(work.TryRun(() => 5, "203.0.113.7")?.Result, Is.EqualTo(5), "the places come back");
    }
}
