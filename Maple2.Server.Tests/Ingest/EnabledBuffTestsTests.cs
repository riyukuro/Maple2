using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Xml;
using M2dXmlGenerator;
using Maple2.Database.Extensions;
using Maple2.File.Ingest.Helpers;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// checkActivateBuff of each additional effect level, read from <beginCondition><owner> (the parser does not carry it) and
// from the played client's <Condition>. Rows shaped like 11000332 and 120020213.
[NonParallelizable]
public class EnabledBuffTestsTests {
    private Dictionary<string, int> oldFeatures = null!;
    private string oldLocale = null!;

    [SetUp]
    public void SetFilter() {
        oldFeatures = FeatureLocaleFilter.Features;
        oldLocale = FeatureLocaleFilter.Locale;
        FeatureLocaleFilter.Locale = "KR";
        FeatureLocaleFilter.Features = new Dictionary<string, int> { ["Season1"] = 1 };
    }

    [TearDown]
    public void RestoreFilter() {
        FeatureLocaleFilter.Features = oldFeatures;
        FeatureLocaleFilter.Locale = oldLocale;
    }

    private static XmlDocument Document(string xml) {
        var document = new XmlDocument();
        document.LoadXml($"<ms2>{xml}</ms2>");
        return document;
    }

    [Test]
    public void EachPackLevelHasItsOwnFlag_FromItsFirstAvailableRow() {
        var tests = new EnabledBuffTests();
        tests.AddFile(11000332, Document("""
            <level><beginCondition><owner hasBuffID="11000241" checkActivateBuff="1" /></beginCondition><BasicProperty level="1" /></level>
            <level><beginCondition><owner hasBuffID="11000241" checkActivateBuff="0" /></beginCondition><BasicProperty level="2" /></level>
            <level><beginCondition><owner hasBuffID="10900271" /></beginCondition><BasicProperty level="3" /></level>
            <level><BasicProperty level="4" /><conditionSkill><beginCondition><owner checkActivateBuff="1" /></beginCondition></conditionSkill></level>
            <level feature="OtherFeature"><beginCondition><owner checkActivateBuff="1" /></beginCondition><BasicProperty level="5" /></level>
            <level feature="Season1"><beginCondition /><BasicProperty level="5" /></level>
            <level><beginCondition><owner checkActivateBuff="1" /></beginCondition><BasicProperty level="5" /></level>
            """));

        Assert.That(Enumerable.Range(1, 5).Select(level => tests.Get(11000332, (short) level)), Is.EqualTo(new[] { true, false, false, false, false }));
        Assert.That((tests.Count, tests.Get(1, 1)), Is.EqualTo((1, false)));
    }

    // A table from before the flag has no such value: its tests count every held buff, as before it.
    [Test]
    public void ATableWithoutTheFlag_CountsEveryHeldBuff() {
        var test = JsonSerializer.Deserialize<BeginConditionTarget>("""{"Buff":[{"Id":11000241,"Level":0,"Owned":false,"Count":0,"Compare":0}]}""", PropertyBuilderExtensions.Options)!;
        Assert.That((test.Buff.Single().Id, test.OnlyEnabledBuffs), Is.EqualTo((11000241, false)));
    }

    [Test]
    public void ThePlayedClientsLevelsHaveTheirOwn() {
        Dictionary<int, PlayedClientAdditionalEffects.Entry> entries = PlayedClientAdditionalEffects.Read([Document("""
            <additional id="90050853">
              <level level="1"><Condition applyPvPZoneType="1" hasBuffID="90050852" checkActivateBuff="1" /></level>
              <level level="2"><Condition hasBuffID="90050852" /></level>
              <level level="3" />
            </additional>
            """)], _ => true);

        Assert.That(entries[90050853].OnlyEnabledBuffs, Is.EquivalentTo(new Dictionary<short, bool> { [1] = true, [2] = false, [3] = false }));
    }
}
