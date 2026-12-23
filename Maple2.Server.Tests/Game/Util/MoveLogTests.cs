using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

// The checks on positions that only log: a rise with nothing behind it (ClimbWatch) and a long step (MoveWindow.LongStepFrom).
public class MoveLogTests {
    private static readonly float Walk = MoveRules.FootPerSecond(ActorState.Walk, 100);

    [Test]
    public void ARiseWithinASecond_IsNamedOnceInALogTime() {
        var climb = new ClimbWatch();
        Assert.That(climb.Add(0, 0, 0), Is.Null);
        Assert.That(climb.Add(500, 460, 500), Is.Null, "a jump");
        Assert.That(climb.Add(900, 901, 900), Is.EqualTo(901));
        Assert.That(climb.Add(1000, 2000, 1000), Is.Null, "logged a moment ago");
        Assert.That(climb.Add(20_000, 3000, 20_000), Is.Null, "slower than a second");
        climb.Clear();
        Assert.That(climb.Add(20_100, 9000, 20_100), Is.Null, "the server or a map object moved it up");
        Assert.That(climb.Add(20_200, 9901, 20_200), Is.EqualTo(901));
    }

    [Test]
    public void ALongStep_IsOneThatNothingExplains() {
        var window = new MoveWindow();
        window.Add(0, Vector3.Zero, 0, perSecond: Walk);
        window.Add(100, new Vector3(35, 0, 0), 100, perSecond: Walk);
        Assert.That(window.LongStepFrom, Is.Null);
        window.Add(200, new Vector3(735, 0, 0), 200, perSecond: Walk);
        Assert.That(window.LongStepFrom, Is.EqualTo(new Vector3(35, 0, 0)));
        window.Add(2200, new Vector3(1435, 0, 0), 2200, perSecond: Walk);
        Assert.That(window.LongStepFrom, Is.Null, "a time without positions");
        window.Allow(700, 2200);
        window.Add(2300, new Vector3(2135, 0, 0), 2300, perSecond: Walk);
        Assert.That(window.LongStepFrom, Is.Null, "a skill's way");
    }
}
