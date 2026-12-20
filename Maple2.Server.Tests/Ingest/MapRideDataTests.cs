using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.IO;
using Maple2.File.Parser.Xml.Map;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// Whether a map allows a ride (MapMetadata.Limit.Ride) as the ingest maps it, against the played client's field table
// (CFieldDataCli::vfunc_1, fielddatacli.cpp:229: useRidee of the selected environment's <ui>, 1 when absent,
// fielddata.cpp:549). The data pack's map xml has 0 on maps the client's row leaves at the default (2000064 and others),
// which refused rides the client offers. Needs MS2_DATA_FOLDER, MS2_PLAYED_CLIENT_XML, LOCALE and MS2_FEATURE_ENV as the
// ingest takes them; the tests call Assert.Ignore without them.
[NonParallelizable]
public class MapRideDataTests {
    // The client's flag of each field it has a row for, from the environment the client keeps (as the ingest selects it).
    // Ignores the test without a played client pack that has the field table; call it before MapPropertyDataTests.Load().
    private static Dictionary<int, bool> ClientFlags() {
        string? path = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to the played client's Xml.m2d");
        }
        using var played = new M2dReader(path!);
        Maple2.File.IO.Crypto.Common.PackFileEntry? entry = played.Files.FirstOrDefault(file => file.Name == PlayedClientMaps.FieldTable);
        if (entry == null) {
            Assert.Ignore($"MS2_PLAYED_CLIENT_XML has no {PlayedClientMaps.FieldTable}");
        }
        XmlDocument table = played.GetXmlDocument(entry!);
        return PlayedClientMaps.UseRidee(table, Maple2.File.Ingest.Helpers.ClientListedRows.Available,
            (a, b) => Maple2.File.Ingest.Utils.PlayedNpcStats.SelectFeatureElement(a, b,
                feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale));
    }

    // Every map the client has a row for: the ingested flag is the client's. Of the maps the data pack refuses a ride on,
    // only those the client allows change, and no map the pack allows changes. On KR the client's row for 02000064 has no
    // useRidee, so it flips.
    [Test]
    public void EveryMapWithAClientRow_TakesTheClientsRideFlag() {
        Dictionary<int, bool> client = ClientFlags();
        (Dictionary<int, MapData> rows, Dictionary<int, MapMetadata> maps) = MapPropertyDataTests.Load();
        var wrong = new List<string>();
        var flipped = new List<int>();
        int checkedMaps = 0, noRide = 0;
        foreach ((int id, MapMetadata map) in maps.OrderBy(entry => entry.Key)) {
            // A map only the played client has (no pack row) has no pack flag to compare with.
            bool inPack = rows.TryGetValue(id, out MapData? row);
            bool pack = inPack && row!.ui.useRidee;
            if (!client.TryGetValue(id, out bool want)) {
                if (inPack && map.Limit.Ride != pack) {
                    wrong.Add($"{id}: no client row, ride {map.Limit.Ride}, the pack's {pack}");
                }
                continue;
            }
            checkedMaps++;
            noRide += map.Limit.Ride ? 0 : 1;
            if (map.Limit.Ride != want) {
                wrong.Add($"{id}: ride {map.Limit.Ride}, the client's {want}");
            }
            if (inPack && map.Limit.Ride != pack) {
                flipped.Add(id);
                if (pack || !map.Limit.Ride) {
                    wrong.Add($"{id}: the pack's {pack} became {map.Limit.Ride} (only false to true is a client correction)");
                }
            }
        }
        TestContext.Out.WriteLine($"locale {FeatureLocaleFilter.Locale}: {checkedMaps} maps with a client row, {noRide} without a ride, " +
            $"{flipped.Count} changed from the pack's flag: {string.Join(", ", flipped)}");
        Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(40)));
        Assert.That(checkedMaps, Is.GreaterThan(1000));
        if (FeatureLocaleFilter.Locale == "KR") {
            Assert.That(maps[2000064].Limit.Ride, Is.True, "02000064 (Queenstown): the client's row has no useRidee");
            // The 34 maps the client's rows leave at the default while the pack has 0: nothing else changes.
            int[] expected = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 17, 18, 20, 21, 22, 23, 24, 25, 26, 27, 1001,
                9051, 9052, 9053, 9054, 9071, 9072, 9073, 2000064];
            Assert.That(flipped, Is.EqualTo(expected));
        } else if (FeatureLocaleFilter.Locale == "NA") {
            Assert.That(maps[2000064].Limit.Ride, Is.False, "02000064: the NA environment of the client's row has useRidee 0");
            Assert.That(flipped, Does.Not.Contain(2000064));
        }
    }

    // Where the client's row says 0, the flag stays false (the maps both sides refuse a ride on), and the map's other
    // limits are those of the row the ingest reads: the played client's where it has the map (MapMapper.PlayedRow), else
    // the pack's.
    [Test]
    public void ClientRideOff_StaysOffAndOtherLimitsAreTheRowsRead() {
        Dictionary<int, bool> client = ClientFlags();
        (Dictionary<int, MapData> rows, Dictionary<int, MapMetadata> maps) = MapPropertyDataTests.Load();
        int[] off = client.Where(entry => !entry.Value && maps.ContainsKey(entry.Key)).Select(entry => entry.Key).Order().ToArray();
        Assert.That(off, Is.Not.Empty, "the client has maps with useRidee 0");
        var wrong = new List<string>();
        foreach (int id in off) {
            if (maps[id].Limit.Ride) {
                wrong.Add($"{id}: ride on, the client's row says 0");
            }
        }
        foreach ((int id, MapMetadata map) in maps) {
            if (!rows.ContainsKey(id)) {
                continue;
            }
            MapData row = MapPropertyDataTests.Sources[id];
            if (map.Limit.Pet != row.ui.usePet || map.Limit.FallDamage != row.ui.fallDamage || map.Limit.Fly != row.property.checkFly
                || map.Limit.Climb != row.property.checkClimb) {
                wrong.Add($"{id}: a limit other than ride and dash differs from the row read");
            }
        }
        TestContext.Out.WriteLine($"locale {FeatureLocaleFilter.Locale}: {off.Length} maps with useRidee 0 in the client's rows");
        Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(40)));
    }
}
