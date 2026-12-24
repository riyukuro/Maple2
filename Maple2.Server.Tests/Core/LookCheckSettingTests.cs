using Maple2.Server.Core.Helpers;

namespace Maple2.Server.Tests.Core;

public class LookCheckSettingTests {
    [TestCase(null, true)]
    [TestCase("", true)]
    [TestCase("on", true)]
    [TestCase("log", false)]
    [TestCase(" LOG ", false)]
    [TestCase("off", false)]
    [TestCase("0", false)]
    [TestCase("false", false)]
    public void Parse(string? value, bool refuse) {
        Assert.That(LookCheckSetting.Parse(value), Is.EqualTo(refuse));
    }
}
