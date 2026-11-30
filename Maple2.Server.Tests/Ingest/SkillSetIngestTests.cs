using System.Collections.Generic;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// table/skillset.xml as CSkillSetTable::Load reads it, and the skill set an additional effect level gives (the played
// client's <Basic skillSetID>). The rows are KR ones (table/skillset.xml, additional/999.xml).
public class SkillSetIngestTests {
    private static XmlDocument Document(string xml) {
        var document = new XmlDocument();
        document.LoadXml(xml);
        return document;
    }

    [Test]
    public void SkillSets_AreReadWithTheirLevelsAndLearnSkills() {
        XmlDocument document = Document("""
            <ms2>
                <skillSet id="99910231" skillIDs="10300001, 10300041, 10300081, 10300131, 10300021, 10300011" skillLevels="1,1,1,1,1,1" />
                <skillSet id="99910050" skillIDs="99910221" skillLevels="1" learnSkillIDs="99910224" learnSkillLevels="1" />
                <skillSet id="99930042" feature="Wedding" slotLock="1" skillIDs="90000949, 90000950" skillLevels="1,1" />
                <skillSet id="99920001" slotLock="0" skillIDs="" skillLevels="" itemIDs="20000885,20000744" version="5" />
                <skillSet id="99990001" skillIDs="1, 2" skillLevels="1" />
                <skillSet id="99910231" skillIDs="10300001" skillLevels="3" feature="Off" />
            </ms2>
            """);
        SkillSetTable table = TableMapper.ReadSkillSets(document, out int dropped, row => row.GetAttribute("feature") != "Off");
        Assert.Multiple(() => {
            Assert.That(table.Entries.Keys, Is.EquivalentTo(new[] { 99910231, 99910050, 99930042, 99920001 }));
            Assert.That(dropped, Is.EqualTo(1), "ids and levels of another count");
            Assert.That(table.Level(99910231, 10300011), Is.EqualTo(1));
            Assert.That(table.Entries[99910231].Skills, Has.Length.EqualTo(6));
            Assert.That(table.Level(99910050, 99910224), Is.EqualTo(1));
            Assert.That(table.Entries[99920001].Skills, Is.Empty);
        });
    }

    // A later row of the same id replaces the earlier one (CAtlMap::SetAt).
    [Test]
    public void ALaterRow_ReplacesTheEarlierOne() {
        XmlDocument document = Document("""
            <ms2>
                <skillSet id="5" skillIDs="10300001" skillLevels="1" />
                <skillSet id="5" skillIDs="10300001" skillLevels="2" />
            </ms2>
            """);
        Assert.That(TableMapper.ReadSkillSets(document, out _, _ => true).Level(5, 10300001), Is.EqualTo(2));
    }

    [Test]
    public void PlayedEffectLevel_GivesItsBasicSkillSet() {
        XmlDocument document = Document("""
            <ms2>
                <additional id="99910231">
                    <level level="1">
                        <Basic durationTick="60000000" resetCondition="1" logoutClearEffect="1" leaveFieldClearEffect="1" skillSetID="99910231" />
                    </level>
                </additional>
                <additional id="10000051">
                    <level level="1">
                        <Basic durationTick="10000" />
                    </level>
                </additional>
            </ms2>
            """);
        Dictionary<int, PlayedClientAdditionalEffects.Entry> entries = PlayedClientAdditionalEffects.Read([document], _ => true);
        Assert.Multiple(() => {
            Assert.That(entries[99910231].SkillSet[1], Is.EqualTo(99910231));
            Assert.That(entries[10000051].SkillSet[1], Is.Zero);
        });
    }
}
