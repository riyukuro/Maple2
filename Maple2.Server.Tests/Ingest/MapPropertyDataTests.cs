using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Map;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Ingest;

// Every map row of the data pack (map/*.xml) with a property the server acts on, read as the ingest maps it
// (MapMapper) and put through the server's rule. Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d), LOCALE
// and MS2_FEATURE_ENV as the ingest takes them, and MS2_PLAYED_CLIENT_XML when the ingest uses one: the test calls
// Assert.Ignore without the data pack.
[NonParallelizable]
public class MapPropertyDataTests {
    private static (Dictionary<int, MapData> Rows, Dictionary<int, MapMetadata> Maps)? loaded;
    private static Dictionary<int, float> playedCameraHAngles = [];
    // The environment of each row of the played client's field table the client keeps; empty without MS2_PLAYED_CLIENT_XML.
    internal static Dictionary<int, System.Xml.XmlElement> PlayedEnvironments { get; private set; } = [];
    // Per data pack map, the row the ingest reads: the played client's environment where its field table has the map
    // (MapMapper.PlayedRow), else the data pack's map file. Also read by MapRideDataTests.
    internal static Dictionary<int, MapData> Sources => sources;
    private static Dictionary<int, MapData> sources = [];
    // Per map, the entrance buff ids the ingest left out for lack of a server effect (MapMapper.DroppedEntranceBuffs).
    internal static Dictionary<int, int[]> DroppedEntranceBuffs { get; private set; } = [];

    // Also read by FeatureOffInstanceMapDataTests.
    internal static (Dictionary<int, MapData> Rows, Dictionary<int, MapMetadata> Maps) Load() {
        if (loaded != null) {
            return loaded.Value;
        }
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
        Filter.Load(reader, locale, env);
        FeatureLevels.Apply();
        // The ingest reads every row at the played client's feature levels when it has one (Program.cs, KR Live 78
        // against the data folder's 56); the levels go back to the data folder's once the rows are read.
        var dataFeatures = FeatureLocaleFilter.Features;
        if (played != null && FeatureLevels.PlayedEnabled(played, locale, env, out int playedLevel) is { } playedFeatures && playedLevel > 0) {
            FeatureLocaleFilter.Features = playedFeatures;
        }
        try {
            loaded = Read(reader, played);
        } finally {
            FeatureLocaleFilter.Features = dataFeatures;
        }
        return loaded.Value;
    }

    private static (Dictionary<int, MapData> Rows, Dictionary<int, MapMetadata> Maps) Read(M2dReader reader, M2dReader? played) {
        var rows = new Dictionary<int, MapData>();
        foreach ((int id, string _, MapData data) in new MapParser(reader, "en").Parse()) {
            rows[id] = data;
        }
        var mapper = new MapMapper(reader, "en", played);
        mapper.Process();
        DroppedEntranceBuffs = mapper.DroppedEntranceBuffs;
        Maple2.File.IO.Crypto.Common.PackFileEntry? fieldEntry = played?.Files.FirstOrDefault(file => file.Name == PlayedClientMaps.FieldTable);
        System.Xml.XmlDocument? fieldTable = played != null && fieldEntry != null ? played.GetXmlDocument(fieldEntry) : null;
        Func<System.Xml.XmlElement, System.Xml.XmlElement, System.Xml.XmlElement> select =
            (a, b) => PlayedNpcStats.SelectFeatureElement(a, b, feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);
        playedCameraHAngles = fieldTable != null ? PlayedClientMaps.CameraHAngle(fieldTable, ClientListedRows.Available, select) : [];
        PlayedEnvironments = fieldTable != null ? PlayedClientMaps.Environments(fieldTable, ClientListedRows.Available, select) : [];
        sources = rows.ToDictionary(row => row.Key,
            row => PlayedEnvironments.TryGetValue(row.Key, out System.Xml.XmlElement? environment) ? MapMapper.PlayedRow(environment, row.Value) : row.Value);
        return (rows, mapper.Results.ToDictionary(map => map.Id));
    }

    // Every map with a requireQuest in the data pack (02000424 and 02000425 need quests 60110005 and 60110035): the
    // ingest keeps the quest of the row it reads, and a portal into the map takes a player only once that quest is
    // rewarded (actionkeyobject.cpp:1117-1121). The played client's rows name no requireQuest (02000424 and 02000425 have
    // enterMinLevel 50 instead, which neither the client nor the server checks): with MS2_PLAYED_CLIENT_XML its portals
    // take everyone, as the client's own check does.
    [Test]
    public void EveryRequireQuestMap_GatesItsPortals() {
        (Dictionary<int, MapData> rows, Dictionary<int, MapMetadata> maps) = Load();
        int[] ids = rows.Where(row => row.Value.property.requireQuest != 0).Select(row => row.Key).Order().ToArray();
        Assert.That(ids, Is.Not.Empty, "the data pack has requireQuest maps (02000424)");
        TestContext.Out.WriteLine($"requireQuest maps: {ids.Length} ({string.Join(", ", ids.Select(id => $"{id}={sources[id].property.requireQuest}"))})");
        Assert.Multiple(() => {
            foreach (int id in ids) {
                int quest = sources[id].property.requireQuest;
                Assert.That(maps.TryGetValue(id, out MapMetadata? map), Is.True, $"map {id} is ingested");
                Assert.That(map!.Limit.RequireQuest, Is.EqualTo(quest), $"map {id} requireQuest");
                Assert.That(FieldEntryRules.PortalQuestAllowed(PortalType.Field, id, map.Limit.RequireQuest, _ => false), Is.EqualTo(quest == 0), $"map {id} without quest {quest}");
                Assert.That(FieldEntryRules.PortalQuestAllowed(PortalType.Field, id, map.Limit.RequireQuest, q => q == quest), Is.True, $"map {id} with quest {quest}");
            }
        });
    }

    // Every map whose survival element lists entrance buffs (the Maple Survival maps): the buffs the server puts on at
    // entry (MapMetadata.EntranceBuffs, BuffManager.EnterField) hold each of them at its level, so the survival list
    // needs no field of its own.
    [Test]
    public void EverySurvivalEntranceBuff_IsAnEntranceBuff() {
        (Dictionary<int, MapData> rows, Dictionary<int, MapMetadata> maps) = Load();
        int[] ids = rows.Where(row => row.Value.survival?.enteranceBuffIDs is { Length: > 0 }).Select(row => row.Key).Order().ToArray();
        Assert.That(ids, Is.Not.Empty, "the data pack has survival maps with entrance buffs (82000000)");
        TestContext.Out.WriteLine($"survival entrance buff maps: {ids.Length} ({string.Join(", ", ids)})");
        Assert.Multiple(() => {
            foreach (int id in ids) {
                MapData data = rows[id];
                var expected = data.survival.enteranceBuffIDs.Zip(data.survival.enteranceBuffLevels, (skillId, level) => new MapEntranceBuff(skillId, level));
                Assert.That(maps[id].EntranceBuffs, Is.SupersetOf(expected), $"map {id}");
            }
        });
    }

    // Every map with a cubeSkillIntervalTime (35 maps in KR, 36 in NA, from 0.2 to 1 second): the ingest keeps the seconds, and
    // the map's cube skills tick at that interval instead of the global one (fielddata.cpp:695-720).
    [Test]
    public void EveryCubeSkillIntervalMap_TicksAtItsInterval() {
        (Dictionary<int, MapData> rows, Dictionary<int, MapMetadata> maps) = Load();
        int[] ids = sources.Where(row => row.Value.property.cubeSkillIntervalTime != 0).Select(row => row.Key).Order().ToArray();
        Assert.That(ids, Is.Not.Empty, "the data pack has maps with a cubeSkillIntervalTime (02000311)");
        TestContext.Out.WriteLine($"cubeSkillIntervalTime maps: {ids.Length} ({string.Join(", ", ids.Select(id => $"{id}={sources[id].property.cubeSkillIntervalTime}"))})");
        TimeSpan global = TimeSpan.FromSeconds(10);
        Assert.Multiple(() => {
            foreach (int id in ids) {
                float seconds = sources[id].property.cubeSkillIntervalTime;
                Assert.That(maps.TryGetValue(id, out MapMetadata? map), Is.True, $"map {id} is ingested");
                Assert.That(map!.Property.CubeSkillIntervalTime, Is.EqualTo(seconds), $"map {id} cubeSkillIntervalTime");
                Assert.That(CubeSkillRules.Interval(map.Property.CubeSkillIntervalTime, global),
                    Is.EqualTo(TimeSpan.FromMilliseconds(Math.Round(Math.Max(seconds, CubeSkillRules.MinIntervalSeconds) * 1000d))), $"map {id} cube skill interval");
            }
        });
        int[] plain = sources.Keys.Where(id => sources[id].property.cubeSkillIntervalTime == 0 && maps.ContainsKey(id)).ToArray();
        Assert.That(plain.Where(id => CubeSkillRules.Interval(maps[id].Property.CubeSkillIntervalTime, global) != global), Is.Empty,
            "maps without a cubeSkillIntervalTime tick at the global interval");
    }

    // Every map keeps its camera hangle (default 45, e.g. 2000023 = 45 and 52000033 = 0; CFieldData::m_fCameraHAngle,
    // commonfiles/fielddata.cpp:558, 733), taken from the played client's field table when MS2_PLAYED_CLIENT_XML is set.
    [Test]
    public void EveryMapCameraHAngle_IsIngested() {
        (Dictionary<int, MapData> rows, Dictionary<int, MapMetadata> maps) = Load();
        Assert.That(maps[2000023].Property.CameraHAngle, Is.EqualTo(45f));
        Assert.That(maps[52000033].Property.CameraHAngle, Is.EqualTo(0f));
        int nonDefault = maps.Values.Count(map => map.Property.CameraHAngle != PlayedClientMaps.DefaultCameraHAngle);
        Assert.That(nonDefault, Is.GreaterThan(0), "the data pack has maps with non-default camera hangle");
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML"))) {
            Assert.That(playedCameraHAngles, Is.Not.Empty, "played client field table loaded");
        }
        int[] overrides = rows
            .Where(row => playedCameraHAngles.TryGetValue(row.Key, out float angle) && angle != row.Value.camera.hangle)
            .Select(row => row.Key)
            .Order()
            .ToArray();
        TestContext.Out.WriteLine($"camera hangle != 45 maps: {nonDefault} / {maps.Count}, played table: {playedCameraHAngles.Count}, overrides: {overrides.Length} ({string.Join(", ", overrides)})");
        Assert.Multiple(() => {
            foreach ((int id, MapData data) in rows) {
                float expected = playedCameraHAngles.TryGetValue(id, out float playedAngle) ? playedAngle : data.camera.hangle;
                Assert.That(maps[id].Property.CameraHAngle, Is.EqualTo(expected), $"map {id} camera hangle");
            }
            foreach ((int id, MapMetadata map) in maps) {
                if (!rows.ContainsKey(id) && playedCameraHAngles.TryGetValue(id, out float playedAngle)) {
                    Assert.That(map.Property.CameraHAngle, Is.EqualTo(playedAngle), $"played-only map {id} camera hangle");
                }
            }
        });
    }
}
