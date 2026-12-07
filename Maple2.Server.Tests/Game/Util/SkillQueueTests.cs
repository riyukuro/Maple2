using Maple2.Model.Metadata;
using Maple2.Server.Game.Model.Skill;

namespace Maple2.Server.Tests.Game.Util;

// The pending casts (SkillQueue). A later motion of a cast comes with the cast's uid (StateSkill,
// stateskill.cpp:2971-2986: m_nCastId kept, m_nMotion + 1), so its packets must find the later motion's record.
public class SkillQueueTests {
    private static SkillRecord Record(long uid) {
        SkillMetadata skill = QuestConditionWiringTests.CastSkill(20000011);
        return new SkillRecord(skill, uid, null!);
    }

    // Before, Get searched the slots from the first, so in two of the three slot positions it found the earlier motion
    // (its attack points already taken) and the later motion's attack points were dropped.
    [Test]
    public void LaterMotionOfACastIsFoundInEverySlotPosition() {
        for (int offset = 0; offset < 3; offset++) {
            var queue = new SkillQueue();
            for (int i = 0; i < offset; i++) {
                queue.Add(Record(1 + i), tick: 0);
            }
            SkillRecord first = Record(100); // motion 0
            SkillRecord second = Record(100); // motion 1
            queue.Add(first, tick: 0);
            queue.Add(second, tick: 10);

            Assert.That(queue.Get(100), Is.SameAs(second), $"offset {offset}");
            Assert.That(queue.Find(100, 10), Is.SameAs(second), $"offset {offset}");
            queue.Remove(100);
            Assert.That(queue.Get(100), Is.Null, $"offset {offset}: removed");
        }
    }
}
