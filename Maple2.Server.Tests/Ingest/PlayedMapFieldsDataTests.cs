using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.Parser.Xml.Map;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The map fields the ingest takes from the played client's field table (MS2_PLAYED_CLIENT_XML), against that table read
// the client's way, without the server's map parser: each attribute of the row's selected environment as
// CFieldData::vfunc_1 (commonfiles/fielddata.cpp:652-750) and CFieldDataCli::vfunc_1 (client/ms2/fielddatacli.cpp:227-230)
// read it, an absent or non-numeric value keeping the default of CFieldData::CFieldData (fielddata.cpp:543-559). Before,
// the data pack's map file gave these (02000424: enterMinLevel 0, the client 50; 00000001: map level 1, the client none;
// 66000002: limitContent 8, the client 1032). The rows are read at the played client's feature levels, as the ingest
// reads them (MapPropertyDataTests.Load). Needs the data env of MapPropertyDataTests; Assert.Ignore without the played
// client's pack.
[NonParallelizable]
public class PlayedMapFieldsDataTests {
    private sealed record Field(string Name, string Element, string Attribute, double Default, Func<MapMetadata, double> Ingested);

    private static double Flag(bool value) => value ? 1 : 0;

    // The client's default per attribute (fielddata.cpp:543-559): m_nInfinityMeratRevival, m_nHomeReturnable,
    // m_nDeathPenalty, m_nCheckClimb, m_nFallDamage and m_nUsePet start at 1, m_nMapLevel and the others at 0.
    private static readonly Field[] Fields = [
        new("continent", "property", "continentCode", 0, map => (int) map.Property.Continent),
        new("region", "property", "regionCode", 0, map => (int) map.Property.Region),
        new("category", "property", "mapCategoryCode", 0, map => map.Property.Category),
        new("mapType", "property", "mapType", 0, map => (int) map.Property.Type),
        new("bigCity", "property", "bigCity", 0, map => Flag(map.Property.BigCity)),
        new("exploreType", "property", "exploreType", 0, map => map.Property.ExploreType),
        new("tutorialType", "property", "tutorialType", 0, map => map.Property.TutorialType),
        new("revivalreturnid", "property", "revivalreturnid", 0, map => map.Property.RevivalReturnId),
        new("enterreturnid", "property", "enterreturnid", 0, map => map.Property.EnterReturnId),
        new("autoRevivalType", "property", "autoRevivalType", 0, map => (int) map.Property.AutoRevivalType),
        new("autoRevivalTime", "property", "autoRevivalTime", 0, map => map.Property.AutoRevivalTime),
        new("infinityMeratRevival", "property", "infinityMeratRevival", 1, map => Flag(map.Property.InfiniteMeretRevival)),
        new("doNotRevivalHere", "property", "doNotRevivalHere", 0, map => Flag(map.Property.NoRevivalHere)),
        new("recoveryFullHP", "property", "recoveryFullHP", 0, map => Flag(map.Property.ReviveFullHp)),
        new("homeReturnable", "property", "homeReturnable", 1, map => Flag(map.Property.HomeReturnable)),
        new("deathPenalty", "property", "deathPenalty", 1, map => Flag(map.Property.DeathPenalty)),
        new("onlyDarkTomb", "property", "onlyDarkTomb", 0, map => Flag(map.Property.OnlyDarkTomb)),
        new("pkMode", "property", "pkMode", 0, map => Flag(map.Property.PkMode)),
        new("checkFly", "property", "checkFly", 0, map => Flag(map.Limit.Fly)),
        new("checkClimb", "property", "checkClimb", 1, map => Flag(map.Limit.Climb)),
        new("limitMove", "property", "limitMove", 0, map => Flag(map.Limit.Move)),
        new("minimapPing", "property", "minimapPing", 0, map => Flag(map.Property.MinimapPing)),
        new("limitContent", "property", "limitContent", 0, map => map.Property.LimitContent),
        new("cubeSkillIntervalTime", "property", "cubeSkillIntervalTime", 0, map => map.Property.CubeSkillIntervalTime),
        new("capacity", "property", "capacity", 0, map => map.Limit.Capacity),
        new("enterMinLevel", "property", "enterMinLevel", 0, map => map.Limit.MinLevel),
        new("enterMaxLevel", "property", "enterMaxLevel", 0, map => map.Limit.MaxLevel),
        new("enterAdminLevel", "property", "enterAdminLevel", 0, map => map.Limit.EnterAdminLevel),
        new("requireQuest", "property", "requireQuest", 0, map => map.Limit.RequireQuest),
        new("maplevel", "drop", "maplevel", 0, map => map.Drop.Level),
        new("cashTaxiNotDeparture", "cashCall", "cashTaxiNotDeparture", 0, map => Flag(!map.CashCall.TaxiDeparture)),
        new("cashTaxiNotDestination", "cashCall", "cashTaxiNotDestination", 0, map => Flag(!map.CashCall.TaxiDestination)),
        new("cashCallMedicProhibit", "cashCall", "cashCallMedicProhibit", 0, map => Flag(!map.CashCall.Medic)),
        new("cashCallMarketProhibit", "cashCall", "cashCallMarketProhibit", 0, map => Flag(!map.CashCall.Market)),
        new("RecallOtherUserProhibit", "cashCall", "RecallOtherUserProhibit", 0, map => Flag(!map.CashCall.Recall)),
        new("fallDamage", "ui", "fallDamage", 1, map => Flag(map.Limit.FallDamage)),
        new("usePet", "ui", "usePet", 1, map => Flag(map.Limit.Pet)),
        new("indoorType", "indoor", "type", 0, map => map.Property.IndoorType),
    ];

    // Every played row's fields as the client reads them equal the ingested map's: the played-vs-ingested diff is 0.
    [Test]
    public void EveryPlayedRow_IngestsTheClientsFields() {
        (_, Dictionary<int, MapMetadata> maps) = MapPropertyDataTests.Load();
        Dictionary<int, XmlElement> environments = MapPropertyDataTests.PlayedEnvironments;
        if (environments.Count == 0) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to a pack with table/fielddata.xml");
        }
        var diffs = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        int compared = 0;
        foreach ((int id, XmlElement environment) in environments.OrderBy(entry => entry.Key)) {
            if (!maps.TryGetValue(id, out MapMetadata? map)) {
                continue;
            }
            compared++;
            foreach (Field field in Fields) {
                double client = ClientValue(environment, field.Element, field.Attribute, field.Default);
                double ingested = field.Ingested(map);
                if (Math.Abs(client - ingested) > 1e-6) {
                    Add(diffs, field.Name, $"{id} {ingested.ToString(CultureInfo.InvariantCulture)} (client {client.ToString(CultureInfo.InvariantCulture)})");
                }
            }
            // Less the ids the server has no effect for (MapMapper.DroppedEntranceBuffs, checked in DarkTear_TakesTheClientsRow).
            string buffs = string.Join(",", map.EntranceBuffs.Select(buff => $"{buff.Id}:{buff.Level}"));
            string clientBuffs = ClientBuffs(environment, MapPropertyDataTests.DroppedEntranceBuffs.GetValueOrDefault(id, []));
            if (buffs != clientBuffs) {
                Add(diffs, "enteranceBuffIDs", $"{id} {buffs} (client {clientBuffs})");
            }
            string xblock = (Child(environment, "xblock")?.GetAttribute("name") ?? "").ToLowerInvariant();
            if (xblock != map.XBlock) {
                Add(diffs, "xblock", $"{id} {map.XBlock} (client {xblock})");
            }
        }
        TestContext.Out.WriteLine($"played rows compared: {compared}, fields: {Fields.Length + 2}");
        foreach ((string field, List<string> rows) in diffs) {
            TestContext.Out.WriteLine($"  {field}: {rows.Count} ({string.Join(", ", rows.Take(6))})");
        }
        Assert.That(compared, Is.GreaterThan(1000), "the played table's rows are ingested");
        Assert.That(diffs.Keys, Is.Empty, "ingested map fields that differ from the played client's row");
    }

    // The maps without a level in the played client's row (the test fields 1-27 and 9051-9073 among them, where the data
    // pack had 1, and the DarkTear hunting maps 2000537 to 2000545, where it had 60) are ingested at level 0, as the client reads them (fielddata.cpp:725); exp and breakable drops
    // there take the character's level (CommonExpRules.FieldLevel, InteractRules.SourceLevel).
    [Test]
    public void PlayedRowWithoutMapLevel_IsLevelZero() {
        (Dictionary<int, MapData> rows, Dictionary<int, MapMetadata> maps) = MapPropertyDataTests.Load();
        Dictionary<int, XmlElement> environments = MapPropertyDataTests.PlayedEnvironments;
        if (environments.Count == 0) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to a pack with table/fielddata.xml");
        }
        int[] none = environments.Where(entry => (Child(entry.Value, "drop")?.GetAttribute("maplevel") ?? "").Length == 0 && maps.ContainsKey(entry.Key))
            .Select(entry => entry.Key).Order().ToArray();
        int[] packLevel = none.Where(id => rows.TryGetValue(id, out MapData? row) && row.drop.maplevel != 0).ToArray();
        TestContext.Out.WriteLine($"played rows without a map level: {none.Length}, with one in the data pack: {packLevel.Length} " +
            $"({string.Join(", ", packLevel.Take(40).Select(id => $"{id}={rows[id].drop.maplevel}"))})");
        Assert.That(packLevel, Is.Not.Empty, "maps the data pack gives a level the client has none for");
        Assert.That(none.Where(id => maps[id].Drop.Level != 0), Is.Empty);
    }

    // The DarkTear maps (02000537: feature level 72 in the played client, 99 in the data pack, so only the played
    // client's levels select this environment) take the client's row: Kritias, region 15, no map level, and the
    // entrance buff 90001209 at level 1, an effect only the played client has (additional/900.xml) that the effect ingest
    // takes over, so it is kept. Before (the data folder's levels): Victoria Island, region 3, level 60, no buff.
    [Test]
    public void DarkTear_TakesTheClientsRow() {
        (_, Dictionary<int, MapMetadata> maps) = MapPropertyDataTests.Load();
        if (MapPropertyDataTests.PlayedEnvironments.Count == 0) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to a pack with table/fielddata.xml");
        }
        Assert.That(maps.TryGetValue(2000537, out MapMetadata? map), Is.True, "02000537 is ingested");
        Assert.Multiple(() => {
            Assert.That(map!.Property.Continent, Is.EqualTo(Continent.Kritias));
            Assert.That((int) map.Property.Region, Is.EqualTo(15));
            Assert.That(map.Drop.Level, Is.EqualTo(0));
            Assert.That(map.EntranceBuffs, Is.EqualTo(new[] { new MapEntranceBuff(90001209, 1) }));
            Assert.That(MapPropertyDataTests.DroppedEntranceBuffs.ContainsKey(2000537), Is.False);
        });
        TestContext.Out.WriteLine($"entrance buffs left out: {MapPropertyDataTests.DroppedEntranceBuffs.Values.Sum(ids => ids.Length)} " +
                                  $"({string.Join(", ", MapPropertyDataTests.DroppedEntranceBuffs.Select(entry => $"{entry.Key}=[{string.Join(",", entry.Value)}]"))})");
    }

    // The fields no played row carries (MapMapper.PackOnlyFields) keep the data pack's values on every map read from a
    // played row: the global drop boxes (on more than 600 KR maps, the hunting maps' field drops), the drop rank,
    // useTimeEvent and the survival element.
    [Test]
    public void PlayedRow_KeepsThePackOnlyFields() {
        (Dictionary<int, MapData> rows, Dictionary<int, MapMetadata> maps) = MapPropertyDataTests.Load();
        Dictionary<int, XmlElement> environments = MapPropertyDataTests.PlayedEnvironments;
        if (environments.Count == 0) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to a pack with table/fielddata.xml");
        }
        Assert.That(MapMapper.PackOnlyFields, Is.EqualTo(new[] { "Drop.DropRank", "Drop.GlobalDropBoxId", "Property.UseTimeEvent", "Property.Survival" }),
            "every pack-only field is compared below");
        int[] ids = environments.Keys.Where(id => rows.ContainsKey(id) && maps.ContainsKey(id)).Order().ToArray();
        int dropMaps = ids.Count(id => maps[id].Drop.GlobalDropBoxId.Length > 0);
        TestContext.Out.WriteLine($"played rows of data pack maps: {ids.Length}, with global drop boxes: {dropMaps}");
        Assert.Multiple(() => {
            foreach (int id in ids) {
                MapData pack = rows[id];
                MapMetadata map = maps[id];
                Assert.That(map.Drop.GlobalDropBoxId, Is.EqualTo(pack.drop.globalDropBoxID ?? []), $"{id} globalDropBoxID");
                Assert.That(map.Drop.DropRank, Is.EqualTo(pack.drop.droprank), $"{id} droprank");
                Assert.That(map.Property.UseTimeEvent, Is.EqualTo(pack.property.useTimeEvent), $"{id} useTimeEvent");
                Assert.That(map.Property.Survival?.UserDrop, Is.EqualTo(MapMapper.HasSurvival(pack.survival) ? pack.survival.userDrop : null), $"{id} survival");
            }
            Assert.That(dropMaps, Is.GreaterThan(600), "maps with global drop boxes");
        });
    }

    // A client QueryIntAttribute / QueryFloatAttribute: the attribute's number, else the default.
    private static double ClientValue(XmlElement environment, string element, string attribute, double fallback) {
        string raw = Child(environment, element)?.GetAttribute(attribute) ?? "";
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : fallback;
    }

    // enteranceBuffIDs with enteranceBuffLevels, paired in order (fielddata.cpp:712-713), less the ids left out.
    private static string ClientBuffs(XmlElement environment, int[] leftOut) {
        XmlElement? property = Child(environment, "property");
        int[] ids = Numbers(property?.GetAttribute("enteranceBuffIDs"));
        int[] levels = Numbers(property?.GetAttribute("enteranceBuffLevels"));
        return string.Join(",", ids.Zip(levels, (id, level) => (id, level)).Where(buff => !leftOut.Contains(buff.id)).Select(buff => $"{buff.id}:{buff.level}"));
    }

    private static int[] Numbers(string? list) =>
        (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();

    private static XmlElement? Child(XmlElement environment, string name) =>
        environment.ChildNodes.OfType<XmlElement>().FirstOrDefault(child => child.Name == name);

    private static void Add(SortedDictionary<string, List<string>> diffs, string field, string row) {
        if (!diffs.TryGetValue(field, out List<string>? rows)) {
            diffs[field] = rows = [];
        }
        rows.Add(row);
    }
}
