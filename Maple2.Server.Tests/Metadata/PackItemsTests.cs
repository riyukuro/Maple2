using System.Xml;
using Maple2.File.Ingest.Helpers;

namespace Maple2.Server.Tests.Metadata;

public class PackItemsTests {
    [TestCase("""<environment feature="" locale=""><property skin="0" slotMax="999" /></environment>""", true)]
    [TestCase("""<environment feature="" locale=""><property rank="4" slotMax="999" /></environment>""", false)]
    // A written 1 is a rank, not a missing one.
    [TestCase("""<environment feature="" locale=""><property rank="1" /></environment>""", false)]
    [TestCase("""<environment feature="" locale=""><property /></environment><environment feature="" locale="NA"><property rank="3" /></environment>""", false)]
    // Another region's environment does not count.
    [TestCase("""<environment feature="" locale=""><property /></environment><environment feature="" locale="CN"><property rank="3" /></environment>""", true)]
    [TestCase("""<environment feature="" locale="" />""", true)]
    public void HasNoRank_OnlyWhenNoAvailableEnvironmentNamesOne(string environments, bool none) {
        var file = new XmlDocument();
        file.LoadXml($"<ms2>{environments}</ms2>");

        Assert.That(PackItems.HasNoRank(file, node => node.GetAttribute("locale") is "" or "NA"), Is.EqualTo(none));
    }
}
