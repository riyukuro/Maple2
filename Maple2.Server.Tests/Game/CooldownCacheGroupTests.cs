using Maple2.Model.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.World.Service;

namespace Maple2.Server.Tests.Game;

// A kept cooldown comes back with its skill's cooldown group as the metadata gives it now: a re-ingest can move a skill
// to another group, and the group is what blocks the skill's partners (ConfigManager.BlockingCooldown).
public class CooldownCacheGroupTests {
    private static SkillCooldownInfo Kept(int groupId) => new() {
        SkillId = 11000146,
        SkillLevel = 1,
        GroupId = groupId,
        MsRemaining = 5000,
    };

    [Test]
    public void FromCache_TakesTheMetadataGroup() {
        SkillCooldown cooldown = ConfigManager.FromCache(Kept(0), 1000, (id, level) => id == 11000146 && level == 1 ? 11000141 : null);
        Assert.Multiple(() => {
            Assert.That(cooldown.GroupId, Is.EqualTo(11000141));
            Assert.That(cooldown.EndTick, Is.EqualTo(6000));
        });
    }

    [Test]
    public void FromCache_KeepsTheKeptGroupWithoutMetadata() {
        Assert.Multiple(() => {
            Assert.That(ConfigManager.FromCache(Kept(7), 1000, (_, _) => null).GroupId, Is.EqualTo(7));
            Assert.That(ConfigManager.FromCache(Kept(7), 1000, null).GroupId, Is.EqualTo(7));
        });
    }
}
