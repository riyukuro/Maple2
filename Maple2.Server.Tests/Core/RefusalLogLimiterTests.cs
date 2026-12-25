using System;
using Maple2.Server.Core.Network;

namespace Maple2.Server.Tests.Core;

// The log lines of refused entries: a fixed number a minute, and the next minute's first line says how many had none.
public class RefusalLogLimiterTests {
    [Test]
    public void AMinuteHasItsLines_AndTheNextOneNamesTheRest() {
        var limiter = new RefusalLogLimiter();
        DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        int written = 0;
        for (int i = 0; i < 100; i++) {
            if (limiter.ShouldLog(start.AddMilliseconds(i), out int none)) {
                written++;
                Assert.That(none, Is.Zero);
            }
        }
        Assert.That(written, Is.EqualTo(RefusalLogLimiter.Lines));

        Assert.That(limiter.ShouldLog(start + RefusalLogLimiter.Interval, out int leftOut), Is.True);
        Assert.That(leftOut, Is.EqualTo(100 - RefusalLogLimiter.Lines));
        Assert.That(limiter.ShouldLog(start + RefusalLogLimiter.Interval, out leftOut), Is.True);
        Assert.That(leftOut, Is.Zero);
    }
}
