using System.Collections.Generic;
using System.Reflection;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The fishing mastery the server asks is the number the played client shows (its table/fish.xml and fishingspot.xml).
[NonParallelizable]
public class PlayedFishMasteryTests {
    private static FishTable.Fish Fish(int id, int mastery) => new(id, default, mastery, 50, 3, 22, 3, 60844, 15000, 10000, 2700,
        new FishTable.Range<int>(500, 800), new FishTable.Range<int>(1000, 1500), [], 7, false);

    private static FishTable.Spot Spot(int id, int min, int max) => new(id, min, max, [], 1, 103, 41000004, 0, 70, 1);

    private static XmlDocument Doc(string xml) {
        var doc = new XmlDocument();
        doc.LoadXml(xml);
        return doc;
    }

    [Test]
    public void Apply_TakesTheClientsMasteryAndNothingElse() {
        var fishes = new Dictionary<int, FishTable.Fish> { [1] = Fish(1, 2690), [2] = Fish(2, 80), [3] = Fish(3, 500) };
        var spots = new Dictionary<int, FishTable.Spot> { [2000303] = Spot(2000303, 2690, 2989), [2000419] = Spot(2000419, 2990, 3289) };

        int changed = PlayedFishMastery.Apply(
            Doc("""<ms2><fish id="1" fishMastery="1000" rank="1" /><fish id="2" fishMastery="80" /><fish id="3" /><fish id="9" fishMastery="5" /></ms2>"""),
            Doc("""<ms2><spot id="02000303" minMastery="1000" maxMastery="1189" liquidType="water" /></ms2>"""), fishes, spots);

        Assert.Multiple(() => {
            Assert.That(changed, Is.EqualTo(2));
            Assert.That(fishes[1].Mastery, Is.EqualTo(1000));
            Assert.That(fishes[1].Rarity, Is.EqualTo(3), "the rank stays the server's");
            Assert.That(fishes[2].Mastery, Is.EqualTo(80));
            Assert.That(fishes[3].Mastery, Is.EqualTo(500), "a row without the number changes nothing");
            Assert.That(fishes, Has.Count.EqualTo(3), "a fish only the client has is not added");
            Assert.That((spots[2000303].MinMastery, spots[2000303].MaxMastery), Is.EqualTo((1000, 1189)));
            Assert.That(spots[2000303].IndividualFishBoxId, Is.EqualTo(103));
            Assert.That(spots[2000419].MinMastery, Is.EqualTo(2990), "a spot the client does not list keeps the server's");
        });
    }

    [Test]
    public void Apply_WithoutAPlayedClientChangesNothing() {
        var fishes = new Dictionary<int, FishTable.Fish> { [1] = Fish(1, 2690) };
        var spots = new Dictionary<int, FishTable.Spot> { [5] = Spot(5, 1, 2) };
        Assert.That(PlayedFishMastery.Apply((XmlDocument?) null, null, fishes, spots), Is.Zero);
        Assert.That((fishes[1].Mastery, spots[5].MaxMastery), Is.EqualTo((2690, 2)));
    }

    // Needs MS2_DATA_FOLDER and MS2_PLAYED_CLIENT_XML (PlayedClientData): Assert.Ignore without them.
    [Test]
    public void ParseFish_HoldsThePlayedClientsMastery() {
        using PlayedClientData data = PlayedClientData.Open();
        var mapper = new ServerTableMapper(data.Server, data.Xml, data.Played);
        var table = (FishTable) typeof(ServerTableMapper).GetMethod("ParseFish", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mapper, null)!;
        int fishes = 0, spots = 0;
        Assert.Multiple(() => {
            foreach (XmlElement row in ClientListedRows.PlayedTable(data.Played, data.Locale, "fish.xml")!.SelectNodes("//fish")!) {
                if (FeatureLocaleFilter.FeatureEnabled(row.GetAttribute("feature")) && table.Fishes.TryGetValue(int.Parse(row.GetAttribute("id")), out FishTable.Fish? fish)) {
                    fishes++;
                    Assert.That(fish.Mastery, Is.EqualTo(int.Parse(row.GetAttribute("fishMastery"))), $"fish {fish.Id}");
                }
            }
            foreach (XmlElement row in ClientListedRows.PlayedTable(data.Played, data.Locale, "fishingspot.xml")!.SelectNodes("//spot")!) {
                if (FeatureLocaleFilter.FeatureEnabled(row.GetAttribute("feature")) && table.Spots.TryGetValue(int.Parse(row.GetAttribute("id")), out FishTable.Spot? spot)) {
                    spots++;
                    Assert.That((spot.MinMastery, spot.MaxMastery), Is.EqualTo((int.Parse(row.GetAttribute("minMastery")), int.Parse(row.GetAttribute("maxMastery")))), $"spot {spot.Id}");
                }
            }
        });
        Assert.That((fishes, spots), Is.GreaterThan((100, 100)));
    }
}
