using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// LOCALE=KR over the NA pack: the magic paths take the played client's table/magicpath.xml. A path only the client has
// is added, a path both have takes the client's moves, and a path only the pack has stays. Synthetic rows.
[NonParallelizable]
public class MagicPathClientRowsTests {
    private Dictionary<string, int> oldFeatures = null!;
    private string oldLocale = null!;

    [SetUp]
    public void SetFilter() {
        oldFeatures = FeatureLocaleFilter.Features;
        oldLocale = FeatureLocaleFilter.Locale;
        FeatureLocaleFilter.Locale = "KR";
        FeatureLocaleFilter.Features = new Dictionary<string, int>();
    }

    [TearDown]
    public void RestoreFilter() {
        FeatureLocaleFilter.Features = oldFeatures;
        FeatureLocaleFilter.Locale = oldLocale;
    }

    // 5101 is listed twice; the parser's clean-up reads ldestroyTime as destroyTime. 5001 is written with leading zeros
    // (as the NA pack writes some ids); 5003 reads the same as the client's row, written differently (-0 reads as 0).
    private const string Pack = """
        <ms2>
          <type id="005001">
            <move fireOffsetPosition="0,0,0" direction="0,1,0" vel="100.0" distance="200.0" ldestroyTime="0.3" explosionByDestroy="0" />
          </type>
          <type id="5002">
            <move fireOffsetPosition="0,0,10" direction="0,1,0" vel="300.0" distance="300.0" />
          </type>
          <type id="5003">
            <move fireOffsetPosition="0,0,0" direction="0,1,0" vel="300.0" delayTime="0.0" rotation="1" />
          </type>
          <type id="5101">
            <move direction="0,1,0" vel="1.0" />
          </type>
          <type id="5101">
            <move direction="0,1,0" vel="2.0" />
          </type>
        </ms2>
        """;

    // The client's copy leaves out the attributes at the client's own defaults (direction 0,1,0, rotation and
    // explosionByDestroy 1: the CMagicData constructor). 5001 has two moves; 5009 and 5010 are only here, 5010 twice
    // (the client keeps the last); 5002 is not listed.
    private const string Client = """
        <ms2>
          <type id="5001">
            <move fireOffsetPosition="15,15,30" vel="400" distance="450" destroyTime="0.1" lookAtType="1" />
            <move fireOffsetPosition="15,15,30" delayTime="0.3" vel="400" distance="450" destroyTime="0.1" lookAtType="1" />
          </type>
          <type id="5003">
            <move vel="300" direction="-0,1,0" />
          </type>
          <type id="5009">
            <move fireOffsetPosition="0,0,120" vel="1300" distance="350" destroyTime="0.5" controlValue0="0,0.4,130" />
          </type>
          <type id="5010">
            <move vel="1" />
          </type>
          <type id="5010">
            <move vel="5" direction="1,0,0" rotation="0" />
          </type>
        </ms2>
        """;

    private static XmlDocument Doc(string xml) {
        var doc = new XmlDocument();
        doc.LoadXml(xml);
        return doc;
    }

    [Test]
    public void MagicPaths_AddsThePathsOnlyTheClientHas() {
        MagicPathTable table = TableMapper.MagicPaths(Pack, Doc(Client), "NA", out ClientListedRows.Counts? counts);
        Assert.Multiple(() => {
            Assert.That(table.Entries.Keys, Is.EquivalentTo(new long[] { 5001, 5002, 5003, 5009, 5010, 5101 }));
            Assert.That(counts?.ClientOnlyIds, Is.EquivalentTo(new[] { "5009", "5010" }));
            // 5003 reads the same both ways: not a change.
            Assert.That(counts?.Changed, Is.EqualTo(new[] { "5001.<children>" }));
            MagicPath added = table.Entries[5009][0];
            Assert.That(added.FireOffset, Is.EqualTo(new Vector3(0, 0, 120)));
            Assert.That(added.Velocity, Is.EqualTo(1300f));
            Assert.That(added.Distance, Is.EqualTo(350f));
            Assert.That(added.ControlValue0, Is.EqualTo(new Vector3(0, 0.4f, 130)));
            // Left out: the client's defaults.
            Assert.That(added.Direction, Is.EqualTo(Vector3.UnitY));
            Assert.That(added.Rotate, Is.True);
            Assert.That(added.ExplosionByDestroy, Is.True);
            MagicPath last = table.Entries[5010][0];
            Assert.That(table.Entries[5010], Has.Count.EqualTo(1));
            Assert.That(last.Velocity, Is.EqualTo(5f));
            Assert.That(last.Direction, Is.EqualTo(Vector3.UnitX));
            Assert.That(last.Rotate, Is.False);
        });
    }

    [Test]
    public void MagicPaths_TakesTheClientsMoves() {
        MagicPathTable table = TableMapper.MagicPaths(Pack, Doc(Client), "NA", out _);
        Assert.Multiple(() => {
            Assert.That(table.Entries[5001], Has.Count.EqualTo(2));
            Assert.That(table.Entries[5001][0].FireOffset, Is.EqualTo(new Vector3(15, 15, 30)));
            Assert.That(table.Entries[5001][1].DelayTime, Is.EqualTo(0.3f));
            Assert.That(table.Entries[5001][0].DestroyTime, Is.EqualTo(0.1f));
            Assert.That(table.Entries[5001][0].ExplosionByDestroy, Is.True);
            // Only the pack has it: as it was.
            Assert.That(table.Entries[5002][0].FireOffset, Is.EqualTo(new Vector3(0, 0, 10)));
            // A duplicate the client does not list: the last row, as the client reads its own duplicates.
            Assert.That(table.Entries[5101].Single().Velocity, Is.EqualTo(2f));
        });
    }

    [Test]
    public void MagicPaths_WithoutAPlayedClient_ReadsThePack() {
        MagicPathTable table = TableMapper.MagicPaths(Pack, null, "NA", out ClientListedRows.Counts? counts);
        Assert.Multiple(() => {
            Assert.That(counts, Is.Null);
            Assert.That(table.Entries.Keys, Is.EquivalentTo(new long[] { 5001, 5002, 5003, 5101 }));
            Assert.That(table.Entries[5001][0].Velocity, Is.EqualTo(100f));
            Assert.That(table.Entries[5001][0].DestroyTime, Is.EqualTo(0.3f));
            Assert.That(table.Entries[5001][0].ExplosionByDestroy, Is.False);
        });
    }
}
