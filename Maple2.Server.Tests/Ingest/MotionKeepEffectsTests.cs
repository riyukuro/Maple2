using System.Collections.Generic;
using System.Xml;
using Maple2.File.Ingest.Helpers;
using M2dXmlGenerator;

namespace Maple2.Server.Tests.Ingest;

// The keep effect of each additional effect level, read from <MotionProperty keepEffect> (the parser does not carry it).
// Synthetic rows shaped like 60152001 (the Laoz screen mask, a keep effect per level).
[NonParallelizable]
public class MotionKeepEffectsTests {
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

    private static MotionKeepEffects Read(string levels) {
        var document = new XmlDocument();
        document.LoadXml($"<ms2>{levels}</ms2>");
        var keepEffects = new MotionKeepEffects();
        keepEffects.AddFile(60152001, document);
        return keepEffects;
    }

    [Test]
    public void EachLevelHasItsOwnName() {
        MotionKeepEffects keepEffects = Read("""
            <level><BasicProperty level="1" /><MotionProperty keepEffect="Eff_Laoz_Additional_ScreenMasking_1_Keep" /></level>
            <level><BasicProperty level="2" /><MotionProperty keepEffect="Eff_Laoz_Additional_ScreenMasking_2_Keep" /></level>
            <level><BasicProperty level="3" /><MotionProperty /></level>
            <level><BasicProperty level="4" /></level>
            """);

        Assert.That(keepEffects.Count, Is.EqualTo(2));
        Assert.That(keepEffects.Get(60152001, 1), Is.EqualTo("Eff_Laoz_Additional_ScreenMasking_1_Keep"));
        Assert.That(keepEffects.Get(60152001, 2), Is.EqualTo("Eff_Laoz_Additional_ScreenMasking_2_Keep"));
        Assert.That(keepEffects.Get(60152001, 3), Is.Null, "no attribute: none");
        Assert.That(keepEffects.Get(60152001, 4), Is.Null, "no MotionProperty: none");
        Assert.That(keepEffects.Get(60152001, 5), Is.Null, "no such level");
        Assert.That(keepEffects.Get(1, 1), Is.Null, "no such effect");
    }

    [Test]
    public void ARowOfAnotherFeatureOrLocale_IsSkipped_AndTheFirstAvailableRowCounts() {
        MotionKeepEffects keepEffects = Read("""
            <level feature="OtherFeature"><BasicProperty level="1" /><MotionProperty keepEffect="Eff_Other" /></level>
            <level locale="NA"><BasicProperty level="1" /><MotionProperty keepEffect="Eff_Na" /></level>
            <level feature="Season1"><BasicProperty level="1" /><MotionProperty keepEffect="Eff_First" /></level>
            <level><BasicProperty level="1" /><MotionProperty keepEffect="Eff_Second" /></level>
            """);

        Assert.That(keepEffects.Get(60152001, 1), Is.EqualTo("Eff_First"));
    }
}
