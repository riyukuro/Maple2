using System.IO;
using Maple2.File.Ingest.Helpers;

namespace Maple2.Server.Tests.Ingest;

// A map whose file cannot be read stops the ingest; what the parser reports on every run does not.
public class XBlockErrorsTests {
    [Test]
    public void AnUnreadableMap_StopsTheIngest_AndIsNamed() {
        Assert.That(() => XBlockErrors.Check("Failed to deserialize xblock 'xblock/02100005_bf.xblock': There is an error in XML document (1, 1)."),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("02100005_bf"));
    }

    [TestCase("Ignoring unknown property X on Y from map Z")]
    [TestCase("Ignoring unknown field X on Y")]
    [TestCase("  Inner: text")]
    public void OtherReports_DoNot(string message) {
        Assert.That(() => XBlockErrors.Check(message), Throws.Nothing);
    }
}
