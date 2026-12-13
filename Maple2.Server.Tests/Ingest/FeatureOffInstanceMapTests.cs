using System.Collections.Generic;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Mapper;

namespace Maple2.Server.Tests.Ingest;

// The design lab map (62900000) is listed in the data pack under a feature that is off, so the feature filter of the
// map reader drops it; the ingest reads its map file itself and takes the first environment whose locale is on, the
// feature ignored. Synthetic map files.
[NonParallelizable]
public class FeatureOffInstanceMapTests {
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

    private static XmlDocument Map(string environments) {
        var document = new XmlDocument();
        document.LoadXml($"<ms2>{environments}</ms2>");
        return document;
    }

    [Test]
    public void LabMap_IsListed() {
        Assert.That(MapMapper.FeatureOffInstanceMaps, Does.Contain(62900000));
    }

    [Test]
    public void TakesTheEnvironmentOfTheLocale_FeatureIgnored() {
        XmlDocument map = Map("""
            <environment locale="NA" feature="DesignLab"><xblock name="na_block" /></environment>
            <environment locale="KR" feature="DesignLab"><xblock name="kr_block" /></environment>
            """);

        XmlElement? environment = MapMapper.LocaleEnvironment(map);

        Assert.That(environment, Is.Not.Null);
        Assert.That(environment!.SelectSingleNode("xblock")!.Attributes!["name"]!.Value, Is.EqualTo("kr_block"));
    }

    [Test]
    public void SkipsAnEnvironmentWithoutABlockName() {
        XmlDocument map = Map("""
            <environment locale="KR" feature="DesignLab"><xblock name="" /></environment>
            <environment feature="DesignLab"><xblock name="any_block" /></environment>
            """);

        XmlElement? environment = MapMapper.LocaleEnvironment(map);

        Assert.That(environment!.SelectSingleNode("xblock")!.Attributes!["name"]!.Value, Is.EqualTo("any_block"));
    }

    [Test]
    public void NoEnvironmentOfTheLocale_GivesNone() {
        XmlDocument map = Map("""
            <environment locale="NA" feature="DesignLab"><xblock name="na_block" /></environment>
            <environment locale="KR"><xblock name="" /></environment>
            """);

        Assert.That(MapMapper.LocaleEnvironment(map), Is.Null);
    }
}
