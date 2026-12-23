using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Metadata;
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

    // The played client's own row wins for a level it has, as the client plays its own keep effect: 40600060 (the
    // client's only, levels 1-3 each with its own) and a pack level the client has without one; the data pack's
    // name stays for a level the client does not have.
    [Test]
    public void ThePlayedClientsLevel_Wins_AndThePackFillsTheRest() {
        var played = new XmlDocument();
        played.LoadXml("""
            <ms2>
              <additional id="40600060">
                <level level="1"><Motion keepEffect="Eff_BlueLuke_Scatter_Keep" /></level>
                <level level="2"><Motion keepEffect="Eff_BlueLuke_Scatter_Keep_Lv2" /></level>
              </additional>
              <additional id="60152001">
                <level level="1"><Motion /></level>
              </additional>
            </ms2>
            """);
        var mapper = (AdditionalEffectMapper) RuntimeHelpers.GetUninitializedObject(typeof(AdditionalEffectMapper));
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(AdditionalEffectMapper).GetField("played", any)!.SetValue(mapper, PlayedClientAdditionalEffects.Read([played], _ => true));
        typeof(AdditionalEffectMapper).GetField("keepEffects", any)!.SetValue(mapper, Read("""
            <level><BasicProperty level="1" /><MotionProperty keepEffect="Eff_Laoz_Additional_ScreenMasking_1_Keep" /></level>
            <level><BasicProperty level="2" /><MotionProperty keepEffect="Eff_Laoz_Additional_ScreenMasking_2_Keep" /></level>
            """));
        MethodInfo keepEffect = typeof(AdditionalEffectMapper).GetMethod("KeepEffect", any)!;
        string? Get(int id, short level) => (string?) keepEffect.Invoke(mapper, [id, level]);

        Assert.That(Get(40600060, 1), Is.EqualTo("Eff_BlueLuke_Scatter_Keep"));
        Assert.That(Get(40600060, 2), Is.EqualTo("Eff_BlueLuke_Scatter_Keep_Lv2"));
        Assert.That(Get(60152001, 1), Is.Null, "the client's level has none");
        Assert.That(Get(60152001, 2), Is.EqualTo("Eff_Laoz_Additional_ScreenMasking_2_Keep"), "a level the client does not have");
    }

    // The same rule for <Motion scale>, how much larger a stack draws the holder.
    [Test]
    public void ThePlayedClientsScale_Wins_AndThePackFillsTheRest() {
        var played = new XmlDocument();
        played.LoadXml("""
            <ms2>
              <additional id="49016001">
                <level level="1"><Motion scale="0.5" /></level>
                <level level="2"><Motion /></level>
              </additional>
            </ms2>
            """);
        var mapper = (AdditionalEffectMapper) RuntimeHelpers.GetUninitializedObject(typeof(AdditionalEffectMapper));
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(AdditionalEffectMapper).GetField("played", any)!.SetValue(mapper, PlayedClientAdditionalEffects.Read([played], _ => true));
        MethodInfo scale = typeof(AdditionalEffectMapper).GetMethod("Scale", any)!;
        float Get(int id, short level, float pack) => (float) scale.Invoke(mapper, [id, level, pack])!;

        Assert.That(Get(49016001, 1, 0.3f), Is.EqualTo(0.5f));
        Assert.That(Get(49016001, 2, 0.3f), Is.Zero, "the client's level has none");
        Assert.That(Get(49016001, 3, 0.3f), Is.EqualTo(0.3f), "a level the client does not have");
        Assert.That(Get(49179001, 1, 1.5f), Is.EqualTo(1.5f), "an effect the client does not have");
    }
}
