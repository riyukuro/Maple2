using System;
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
}
