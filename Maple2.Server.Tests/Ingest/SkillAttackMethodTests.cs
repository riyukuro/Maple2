using Maple2.File.Ingest.Mapper;

namespace Maple2.Server.Tests.Ingest;

public class SkillAttackMethodTests {
    // The recorded GMS2 packets: 10900183 flies an effect and gives no type, 10900207 gives type 1, 10900213 has neither.
    [TestCase(0, "CH/Skill/RuneBlader/Eff_Ball.xml", 1)]
    [TestCase(1, "", 1)]
    [TestCase(0, "", 0)]
    [TestCase(0, null, 0)]
    [TestCase(2, "", 2)]
    public void APerSkillFilesAttackIsAnArrowWithTypeOneOrAnEffect(int type, string? effect, int expected) {
        Assert.That(SkillMapper.PackAttackMethod(type, effect), Is.EqualTo(expected));
    }
}
