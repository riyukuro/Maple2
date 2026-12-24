using System;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Server.World.Containers;

namespace Maple2.Server.Tests.World;

// The World's account lock (AccountLocks): a take returns a token the release must name. Before, a release removed
// whatever lock the account had and an expired lock was removed and added again in two steps, so a load or save that
// ran past the 30 s expiry freed the lock of the holder that took it over, and two takes of one expired lock could
// both succeed: two servers wrote the same item rows at once.
public class AccountLocksTests {
    private const long Account = 7;
    private DateTime now;
    private AccountLocks locks = null!;

    [SetUp]
    public void Fresh() {
        now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        locks = new AccountLocks(() => now);
    }

    [Test]
    public void AHeldLock_IsRefused_UntilItExpires() {
        long first = locks.Take(Account);
        now += AccountLocks.Timeout;
        long beforeExpiry = locks.Take(Account);
        now += TimeSpan.FromMilliseconds(1);
        long afterExpiry = locks.Take(Account);

        Assert.Multiple(() => {
            Assert.That(first, Is.Not.Zero);
            Assert.That(beforeExpiry, Is.Zero);
            Assert.That(afterExpiry, Is.Not.Zero.And.Not.EqualTo(first));
        });
    }

    [Test]
    public void TheLateReleaseOfAnExpiredHolder_KeepsTheNewHoldersLock() {
        long late = locks.Take(Account);
        now += AccountLocks.Timeout + TimeSpan.FromSeconds(1);
        long current = locks.Take(Account);

        bool lateFreed = locks.Release(Account, late);
        long third = locks.Take(Account);

        Assert.Multiple(() => {
            Assert.That(lateFreed, Is.False);
            Assert.That(third, Is.Zero, "the lock is still the new holder's");
            Assert.That(locks.Release(Account, current), Is.True);
            Assert.That(locks.Take(Account), Is.Not.Zero, "free once its holder gave it back");
        });
    }

    [Test]
    public void AReleaseWithoutAToken_FreesNothing() {
        locks.Take(Account);
        Assert.Multiple(() => {
            Assert.That(locks.Release(Account, 0), Is.False);
            Assert.That(locks.Take(Account), Is.Zero);
        });
    }

    // The asker names the take's token itself: an ask whose answer never came is given back whether the World carried
    // it out before the release or carries it out after it. Before, the late ask left a lock nobody gave back.
    [Test]
    public void AnUnansweredTake_IsGivenBack_BeforeOrAfterItIsCarriedOut() {
        long before = locks.Take(Account, token: 11);
        bool freed = locks.Release(Account, 11);
        long free = locks.Take(Account, token: 12);
        locks.Release(Account, 12);

        bool early = locks.Release(Account, 13);
        long late = locks.Take(Account, token: 13);
        long next = locks.Take(Account, token: 14);

        Assert.Multiple(() => {
            Assert.That(before, Is.EqualTo(11));
            Assert.That(freed, Is.True);
            Assert.That(free, Is.EqualTo(12));
            Assert.That(early, Is.False);
            Assert.That(late, Is.Zero, "the token was given back before the ask came in");
            Assert.That(next, Is.EqualTo(14), "nothing is held by the late ask");
        });
    }

    // The World was started again between the ask and its give-back: the token of a lock the old one held frees nothing
    // here, and keeps nobody out.
    [Test]
    public void ATokenOfTheWorldBefore_ChangesNothing() {
        locks.Take(Account, token: 11);
        locks = new AccountLocks(() => now); // started again
        long entry = locks.Take(Account, token: 12);
        bool freed = locks.Release(Account, 11);
        Assert.Multiple(() => {
            Assert.That(entry, Is.EqualTo(12));
            Assert.That(freed, Is.False);
            Assert.That(locks.Take(Account, token: 13), Is.Zero, "the entry's lock stays");
            Assert.That(locks.Take(Account, token: 11), Is.Zero, "and the old ask, carried out late, takes none");
            Assert.That(locks.Release(Account, 12), Is.True);
            Assert.That(locks.Take(Account, token: 14), Is.EqualTo(14));
        });
    }

    // Naming a token gives no way past a held lock, nor does one given back for another account.
    [Test]
    public void ANamedToken_ChangesNothingForAHeldLock() {
        locks.Take(Account, token: 11);
        Assert.Multiple(() => {
            Assert.That(locks.Take(Account, token: 12), Is.Zero);
            Assert.That(locks.Take(Account, token: 11), Is.Zero, "the same ask twice is no second holder");
            Assert.That(locks.Release(Account, 12), Is.False);
            Assert.That(locks.Take(Account), Is.Zero, "still held");
            Assert.That(locks.Take(Account + 1, token: 12), Is.EqualTo(12), "spent for the other account only");
        });
    }

    // Asks and releases of one token at once, in any order: the lock is free after both.
    [Test]
    public void ATakeRacingItsOwnRelease_LeavesNothingHeld() {
        for (int round = 1; round <= 500; round++) {
            long token = round;
            using var start = new Barrier(2);
            Task take = Task.Run(() => {
                start.SignalAndWait();
                locks.Take(Account, token);
            });
            Task release = Task.Run(() => {
                start.SignalAndWait();
                locks.Release(Account, token);
            });
            Task.WaitAll(take, release);
            long next = locks.Take(Account, token: 100_000 + round);
            Assert.That(next, Is.Not.Zero, $"round {round}");
            locks.Release(Account, next);
        }
    }

    // Many takes of one expired lock at once: one of them gets it.
    [Test]
    public void RacingTakesOfAnExpiredLock_GiveItToOne() {
        for (int round = 0; round < 200; round++) {
            locks.Take(Account);
            now += AccountLocks.Timeout + TimeSpan.FromSeconds(1);

            int won = 0;
            using var start = new Barrier(8);
            Task[] takers = new Task[8];
            for (int i = 0; i < takers.Length; i++) {
                takers[i] = Task.Factory.StartNew(() => {
                    start.SignalAndWait();
                    if (locks.Take(Account) != 0) {
                        Interlocked.Increment(ref won);
                    }
                }, TaskCreationOptions.LongRunning);
            }
            Task.WaitAll(takers);

            Assert.That(won, Is.EqualTo(1), $"round {round}");
            now += AccountLocks.Timeout + TimeSpan.FromSeconds(1);
        }
    }
}
