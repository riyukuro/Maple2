using System.Xml;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The defaults of the played client's skill basic values where its data does not give them (the SkillData
// constructor, commonfiles/skilloverlapcompare.cpp:668): the client's data leaves out the values that are its
// defaults, so a wrong default here is a wrong stored value for every skill that leaves the value out.
public class PlayedClientSkillDefaultsTests {
    private static XmlElement Skill(string xml) {
        var document = new XmlDocument();
        document.LoadXml(xml);
        return (XmlElement) document.SelectSingleNode("ms2/skill")!;
    }

    [Test]
    public void Battle_IsOnWhereTheClientDoesNotGiveIt() {
        Assert.Multiple(() => {
            Assert.That(PlayedClientSkills.BuildState(1, Skill("""<ms2><skill id="1"><basic><stateAttr ignoreReduceCooldown="1" /></basic></skill></ms2>""")).InBattle, Is.True);
            Assert.That(PlayedClientSkills.BuildState(1, Skill("""<ms2><skill id="1"><basic /></skill></ms2>""")).InBattle, Is.True, "no stateAttr");
            Assert.That(PlayedClientSkills.BuildState(1, Skill("""<ms2><skill id="1"><basic><stateAttr battle="0" /></basic></skill></ms2>""")).InBattle, Is.False);
        });
    }

    [Test]
    public void Kinds_DefaultsWhereTheClientDoesNotGiveThem() {
        SkillMetadataProperty property = PlayedClientSkills.BuildProperty(Skill("""<ms2><skill id="1"><basic><kinds rangeType="1" /></basic></skill></ms2>"""), 1);
        Assert.Multiple(() => {
            Assert.That(property.UnrideOnUse, Is.False);
            Assert.That(property.ReleaseObjectWeapon, Is.True);
            Assert.That(property.ContinueSkill, Is.False);
            Assert.That(property.DisableWater, Is.False);
        });
    }
}
