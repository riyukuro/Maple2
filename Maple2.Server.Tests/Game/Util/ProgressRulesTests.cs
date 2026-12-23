using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

public class ProgressRulesTests {
    [Test]
    public void SettingRefusesUnlessLogIsNamed() {
        Assert.That(ProgressCheckSetting.Parse(null), Is.EqualTo(ProgressCheckMode.Refuse));
        Assert.That(ProgressCheckSetting.Parse(""), Is.EqualTo(ProgressCheckMode.Refuse));
        Assert.That(ProgressCheckSetting.Parse("off"), Is.EqualTo(ProgressCheckMode.Refuse));
        Assert.That(ProgressCheckSetting.Parse(" Log "), Is.EqualTo(ProgressCheckMode.LogOnly));
    }
}
