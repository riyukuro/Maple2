using System.Collections.Generic;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// questmaskportal.xml is read by the loader the npc table uses (CQuestMaskTable::LoadFile, questmasktable.cpp:317):
// per field, per portal id, the mask's ranges and its enableInMask; the rows of a feature that is off are left out and
// a mask without a range with a start quest is dropped. The rows are the KMS2 file's for field 02000487 and made-up
// ones for the rest.
[NonParallelizable]
public class QuestMaskPortalIngestTests {
    private Dictionary<string, int> oldFeatures = null!;
    private string oldLocale = null!;

    [SetUp]
    public void SetFilter() {
        oldFeatures = FeatureLocaleFilter.Features;
        oldLocale = FeatureLocaleFilter.Locale;
        FeatureLocaleFilter.Locale = "KR";
    }

    [TearDown]
    public void RestoreFilter() {
        FeatureLocaleFilter.Features = oldFeatures;
        FeatureLocaleFilter.Locale = oldLocale;
    }

    private static QuestMaskPortalTable Read() {
        var document = new XmlDocument();
        document.LoadXml("""
            <ms2>
              <field fieldID="02000487">
                <key id="2" enableInMask="0">
                  <mask startQuestID="50100650" startQuestState="3" endQuestID="50100650" endQuestState="3" />
                </key>
                <key id="10" enableInMask="1">
                  <mask startQuestID="10003441" startQuestState="1" endQuestID="10003443" endQuestState="3" feature="EpicApocalypse01" />
                </key>
                <key id="11">
                  <mask startQuestID="7" startQuestState="1" endQuestID="8" endQuestState="2" />
                </key>
                <key id="12" enableInMask="1">
                  <mask startQuestID="0" startQuestState="1" endQuestID="8" endQuestState="2" />
                </key>
              </field>
              <field fieldID="0">
                <key id="1" enableInMask="1">
                  <mask startQuestID="7" startQuestState="1" endQuestID="8" endQuestState="2" />
                </key>
              </field>
            </ms2>
            """);
        return TableMapper.QuestMaskPortals(document);
    }

    [Test]
    public void ReadsTheRowsOfAnEnabledFeature() {
        FeatureLocaleFilter.Features = new Dictionary<string, int> { ["EpicApocalypse01"] = 1 };
        QuestMaskPortalTable table = Read();

        Assert.That(table.Fields.Keys, Is.EquivalentTo(new[] { 2000487 }));
        Assert.That(table.Fields[2000487].Keys, Is.EquivalentTo(new[] { 2, 10, 11 }));
        Assert.That(table.Find(2000487, 10)!.Ranges, Is.EqualTo(new[] { new QuestMaskNpcTable.Range(10003441, 1, 10003443, 3) }));
        Assert.That(table.Find(2000487, 10)!.Enable, Is.True);
        Assert.That(table.Find(2000487, 2)!.Enable, Is.False);
        // A key without enableInMask is 1; a mask without a start quest is dropped.
        Assert.That(table.Find(2000487, 11)!.Enable, Is.True);
        Assert.That(table.Find(2000487, 12), Is.Null);
    }

    [Test]
    public void LeavesOutARowOfADisabledFeature() {
        FeatureLocaleFilter.Features = new Dictionary<string, int>();
        QuestMaskPortalTable table = Read();

        Assert.That(table.Find(2000487, 10), Is.Null);
        Assert.That(table.Find(2000487, 2), Is.Not.Null);
    }

    // A pack without questmaskportal.xml (or a metadata database made before this table) gives the empty table.
    [Test]
    public void AnEmptyTable_HasNoRows() {
        Assert.That(QuestMaskPortalTable.Empty.Fields, Is.Empty);
        Assert.That(QuestMaskPortalTable.Empty.Find(2000487, 10), Is.Null);
    }
}
