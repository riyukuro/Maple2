using System.Globalization;
using System.Xml;
using Maple2.File.IO;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

// The fishing mastery of a fish and of a map's fishing spot as the played client has it. The client shows both numbers
// (fish album, fishing map) from its own table/fish.xml and table/fishingspot.xml, so the server goes by them. The
// global client asks 1000 where the Korean tables ask 2690 (fish 10000039, spot 02000303). A fish or a spot the client
// does not list keeps the server's numbers.
public static class PlayedFishMastery {
    // Returns how many rows changed.
    public static int Apply(M2dReader? playedReader, string locale, IDictionary<int, FishTable.Fish> fishes, IDictionary<int, FishTable.Spot> spots) =>
        Apply(ClientListedRows.PlayedTable(playedReader, locale, "fish.xml"), ClientListedRows.PlayedTable(playedReader, locale, "fishingspot.xml"), fishes, spots);

    public static int Apply(XmlDocument? fishTable, XmlDocument? spotTable, IDictionary<int, FishTable.Fish> fishes, IDictionary<int, FishTable.Spot> spots) {
        int changed = 0;
        foreach (XmlElement row in Rows(fishTable, "fish")) {
            if (Number(row, "id") is { } id && fishes.TryGetValue(id, out FishTable.Fish? fish)
                && Number(row, "fishMastery") is { } mastery && mastery != fish.Mastery) {
                fishes[id] = fish with { Mastery = mastery };
                changed++;
            }
        }
        foreach (XmlElement row in Rows(spotTable, "spot")) {
            if (Number(row, "id") is { } id && spots.TryGetValue(id, out FishTable.Spot? spot)
                && Number(row, "minMastery") is { } min && Number(row, "maxMastery") is { } max && (min != spot.MinMastery || max != spot.MaxMastery)) {
                spots[id] = spot with { MinMastery = min, MaxMastery = max };
                changed++;
            }
        }
        return changed;
    }

    private static IEnumerable<XmlElement> Rows(XmlDocument? table, string name) =>
        table?.DocumentElement?.ChildNodes.OfType<XmlElement>().Where(row => row.Name == name && ClientListedRows.Available(row)) ?? [];

    private static int? Number(XmlElement row, string name) =>
        int.TryParse(row.GetAttribute(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : null;
}
