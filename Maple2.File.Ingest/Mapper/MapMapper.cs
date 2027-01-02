using Maple2.File.IO;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Parser;
using Maple2.File.Parser.Xml.Map;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Table;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Mapper;

public class MapMapper : TypeMapper<MapMetadata> {
    // The maps a server instance row opens whose map file names a feature that is off in every locale, so the parser
    // leaves them out: 62900000, the room of InstanceField 4100000 (GameMaker), whose environment names
    // UserGeneratedDungeon_01 (99 in every locale of table/feature.xml). They are read from the pack's own map file with
    // the feature ignored; the played client's field table still decides NotInPlayedClient.
    internal static readonly int[] FeatureOffInstanceMaps = [62900000];

    private readonly M2dReader xmlReader;
    private readonly M2dReader? playedReader;
    private readonly TableParser spawnParser;
    private readonly MapParser parser;
    // The played client's own field table, spawn tags and names (MS2_PLAYED_CLIENT_XML); null without one.
    private readonly MapParser? playedParser;
    private readonly TableParser? playedSpawnParser;
    // The environment the played client keeps of each of its field table rows; empty without one.
    private readonly Dictionary<int, System.Xml.XmlElement> playedEnvironments = [];
    private static readonly System.Xml.Serialization.XmlSerializer MapDataSerializer =
        new(typeof(MapData), new System.Xml.Serialization.XmlRootAttribute("environment") { Namespace = "" });
    private int marked, packLists, lists, changedLists, survivalMaps, noEp, packNoEp, noRide, packNoRide, readFromPlayed;
    // Per metadata field: the maps whose data pack value differs from the played client's row (the client's is taken),
    // and the first few of them as "id pack->client" for the ingest log.
    private readonly SortedDictionary<string, (int Count, List<string> Examples)> playedFieldDiffs = new(StringComparer.Ordinal);

    // Per map, the entrance buff ids left out because the server has no additional effect for them (HasEffect); empty
    // without a played client.
    public Dictionary<int, int[]> DroppedEntranceBuffs { get; } = [];
    // The data pack's additional effect ids and the effects only the played client has that the effect ingest takes
    // over (HasEffect), read at the first entrance buff the pack lacks.
    private HashSet<int>? packEffects;
    private Dictionary<int, PlayedClientAdditionalEffects.Entry>? playedEffects;
    private Helpers.ClientSpecialAbility? playedAbilities;
    private Helpers.FinalStatusRows? finals;

    // Maps the played client cannot load (MS2_PLAYED_CLIENT_XML); empty when the option is not set.
    private readonly HashSet<int> notInPlayedClient = [];
    // All map ids the played client's field table has a row for; a map without a row is lacking too.
    private readonly HashSet<int> playedClientRows = [];
    // The played client's skillUseDisable list of each row (PlayedClientMaps.SkillUseDisable); empty without one.
    private readonly Dictionary<int, int[]> playedDisableSkills = [];
    // The played client's useEPSkill of each row (PlayedClientMaps.UseEpSkill); empty without one.
    private readonly Dictionary<int, bool> playedUseEp = [];
    // The played client's useRidee of each row (PlayedClientMaps.UseRidee); empty without one.
    private readonly Dictionary<int, bool> playedUseRidee = [];
    // The played client's camera hangle of each row (PlayedClientMaps.CameraHAngle); empty without one.
    private readonly Dictionary<int, float> playedCameraHAngles = [];

    // Of two available environments of a field row, the one the client keeps (CFeatureManager::SelectFeatureElement).
    private static System.Xml.XmlElement SelectEnvironment(System.Xml.XmlElement a, System.Xml.XmlElement b) =>
        Utils.PlayedNpcStats.SelectFeatureElement(a, b, feature => M2dXmlGenerator.FeatureLocaleFilter.Features.GetValueOrDefault(feature), M2dXmlGenerator.FeatureLocaleFilter.Locale);

    public MapMapper(M2dReader xmlReader, string language, M2dReader? playedReader = null) {
        this.xmlReader = xmlReader;
        this.playedReader = playedReader;
        spawnParser = PackTables.NewParser(xmlReader, language);
        parser = new MapParser(xmlReader, language);

        Maple2.File.IO.Crypto.Common.PackFileEntry? entry = playedReader?.Files.FirstOrDefault(file => file.Name == PlayedClientMaps.FieldTable);
        if (playedReader != null && entry != null) {
            System.Xml.XmlDocument fieldTable = playedReader.GetXmlDocument(entry);
            notInPlayedClient = PlayedClientMaps.Missing(fieldTable);
            playedClientRows = PlayedClientMaps.Rows(fieldTable);
            playedDisableSkills = PlayedClientMaps.SkillUseDisable(fieldTable, Helpers.ClientListedRows.Available, SelectEnvironment);
            playedUseEp = PlayedClientMaps.UseEpSkill(fieldTable, Helpers.ClientListedRows.Available, SelectEnvironment);
            playedUseRidee = PlayedClientMaps.UseRidee(fieldTable, Helpers.ClientListedRows.Available, SelectEnvironment);
            playedCameraHAngles = PlayedClientMaps.CameraHAngle(fieldTable, Helpers.ClientListedRows.Available, SelectEnvironment);
            playedEnvironments = PlayedClientMaps.Environments(fieldTable, Helpers.ClientListedRows.Available, SelectEnvironment);
            playedParser = new MapParser(playedReader, language);
        }
        if (playedReader != null && playedReader.Files.Any(file => file.Name == PlayedSpawnTable)) {
            playedSpawnParser = PackTables.NewParser(playedReader, language);
        }
    }

    private const string PlayedSpawnTable = "table/mapspawntag.xml";

    protected override IEnumerable<MapMetadata> Map() {
        // The spawn tags and pet spawns of the played client's tables when its pack has them (it adds spawn points
        // the data folder's pack lacks, e.g. 2000018, and drops others); else the data folder's.
        TableParser spawnParser = playedSpawnParser ?? this.spawnParser;
        var pets = new Dictionary<int, Dictionary<int, int>>();
        foreach ((int mapId, IEnumerable<PetSpawnInfo> infos) in spawnParser.ParsePetSpawnInfo()) {
            pets[mapId] = infos.ToDictionary(info => info.npcID, info => info.petID);
        }

        var spawns = new Dictionary<int, IReadOnlyList<MapMetadataSpawn>>();
        foreach ((int mapId, IEnumerable<MapSpawnTag.Region> regions) in spawnParser.ParseMapSpawnTag()) {
            spawns[mapId] = regions.Select(region => new MapMetadataSpawn(
                Id: region.spawnPointID,
                MinDifficulty: region.difficultyMin,
                MaxDifficulty: region.difficulty,
                Population: region.population,
                Cooldown: region.coolTime,
                Tags: region.tag,
                PetPopulation: region.petPopulation,
                PetSpawnRate: region.petSpawnProbability,
                PetIds: pets.GetValueOrDefault(mapId, new Dictionary<int, int>()))
            ).ToList();
        }

        HashSet<int> packIds = [];
        foreach ((int id, string name, MapData data) in parser.Parse()) {
            packIds.Add(id);
            yield return Build(id, name, data, spawns);
        }
        Dictionary<int, string>? packNames = null;
        foreach (int id in FeatureOffInstanceMaps) {
            Maple2.File.IO.Crypto.Common.PackFileEntry? mapFile = xmlReader.Files.FirstOrDefault(file => file.Name == $"map/{id:D8}.xml");
            System.Xml.XmlElement? environment = mapFile == null ? null : LocaleEnvironment(xmlReader.GetXmlDocument(mapFile));
            if (environment == null || !packIds.Add(id)) {
                continue;
            }
            packNames ??= parser.ParseMapNames();
            yield return Build(id, packNames.GetValueOrDefault(id, string.Empty), ReadEnvironment(environment), spawns);
        }
        // The maps only the played client has (e.g. 2000526 to 2000529, 2200001 and 2200002): the data folder's pack (a
        // development pack) lacks them. They are read from the played client's field table (table/fielddata.xml);
        // what only the server's map files hold (useTimeEvent, the drop box, the survival element) keeps the parser's
        // default. Their xblocks are in the data folder's Exported.m2d. Of a row's environments the one the client
        // keeps is read (CFeatureManager::SelectFeatureElement), not the parser's last one.
        int playedOnly = 0;
        if (playedParser != null) {
            Dictionary<int, string> names = playedParser.ParseMapNames();
            foreach ((int id, System.Xml.XmlElement environment) in playedEnvironments.OrderBy(entry => entry.Key)) {
                if (!packIds.Add(id)) {
                    continue;
                }
                playedOnly++;
                yield return Build(id, names.GetValueOrDefault(id, string.Empty), ReadPlayedEnvironment(environment), spawns);
            }
        }
        Console.WriteLine($"maps with a survival element: {survivalMaps}");
        Console.WriteLine($"maps whose EP skills are not cast (useEPSkill 0): {noEp} (data pack: {packNoEp})");
        Console.WriteLine($"maps without rides (useRidee 0): {noRide} (data pack: {packNoRide})");
        if (playedClientRows.Count > 0) {
            Console.WriteLine($"maps: {marked} marked as not in the played client (entry refused)");
            Console.WriteLine($"maps: {playedOnly} only in the played client's field table, read from it");
            Console.WriteLine($"maps with a skillUseDisable list: {lists} ({packLists} in the data pack, {changedLists} taken from the played client)");
            Console.WriteLine($"map fields: {readFromPlayed - playedOnly} data pack maps read from the played client's field table row (and the {playedOnly} only in it); per field, the maps whose pack value differs (the client's is taken):");
            foreach ((string field, (int count, List<string> examples)) in playedFieldDiffs) {
                Console.WriteLine($"  {field}: {count} ({string.Join(", ", examples)})");
            }
            Console.WriteLine($"map fields kept from the data pack (no played row has them, only the server acts on them): {string.Join(", ", PackOnlyFields)}");
            Console.WriteLine($"map entrance buffs left out, no additional effect the server has: {DroppedEntranceBuffs.Values.Sum(ids => ids.Length)} in {DroppedEntranceBuffs.Count} maps" +
                              string.Concat(DroppedEntranceBuffs.OrderBy(entry => entry.Key).Take(8).Select(entry => $" {entry.Key}=[{string.Join(",", entry.Value)}]")));
        }
        if (playedSpawnParser != null) {
            Console.WriteLine($"map spawn tags from the played client's table: {spawns.Values.Sum(list => list.Count)} in {spawns.Count} maps");
        }
    }

    private static MapData ReadEnvironment(System.Xml.XmlElement environment) {
        string xml = Sanitizer.SanitizeBool(Sanitizer.RemoveEmpty(environment.OuterXml));
        using var reader = System.Xml.XmlReader.Create(new StringReader(xml));
        return (MapData) MapDataSerializer.Deserialize(reader)!;
    }

    // The metadata fields no played field table row carries and only the server acts on; a map the data pack has keeps
    // its pack values (PlayedData).
    internal static readonly string[] PackOnlyFields = ["Drop.DropRank", "Drop.GlobalDropBoxId", "Property.UseTimeEvent", "Property.Survival"];

    // An environment of the played client's field table as the client reads it (CFieldData::vfunc_1,
    // commonfiles/fielddata.cpp:652): the parser's defaults are the client's (CFieldData::CFieldData, :543) except the map
    // level, 0 in the client and 1 in the parser: <drop maplevel> (:725) absent is level 0. The camera hangle (45 in the
    // client) is taken from PlayedClientMaps.CameraHAngle.
    internal static MapData ReadPlayedEnvironment(System.Xml.XmlElement environment) {
        MapData data = ReadEnvironment(environment);
        string level = (environment.SelectSingleNode("drop") as System.Xml.XmlElement)?.GetAttribute("maplevel") ?? "";
        data.drop.maplevel = int.TryParse(level, out int mapLevel) ? mapLevel : 0;
        return data;
    }

    // A data pack map the played client's field table has a row for: the row's selected environment (the client's values
    // of the property, ui, cashCall, camera, indoor, split and xblock elements), with the PackOnlyFields of the pack.
    // drop/@dropRank and drop/@globalDropBoxID: the client reads them (fielddata.cpp:726-727) but only compares them
    // (CFieldDataCli, fielddatacli.cpp:109-151), no played row has them, and the server rolls its global drops from the
    // box ids; the parser reads no dropRank (it looks for "droprank") and keeps 1 on every map. useTimeEvent: the client
    // does not read it. The survival element: only the server's map files have it.
    private MapData PlayedData(int id, MapData pack) {
        if (!playedEnvironments.TryGetValue(id, out System.Xml.XmlElement? environment)) {
            return pack;
        }
        readFromPlayed++;
        return PlayedRow(environment, pack);
    }

    // The played client's environment with the PackOnlyFields of the data pack's map file (PlayedData).
    internal static MapData PlayedRow(System.Xml.XmlElement environment, MapData pack) {
        MapData data = ReadPlayedEnvironment(environment);
        data.drop.droprank = pack.drop.droprank;
        data.drop.globalDropBoxID = pack.drop.globalDropBoxID;
        data.property.useTimeEvent = pack.property.useTimeEvent;
        data.survival = pack.survival;
        return data;
    }

    // Counts the metadata fields of a map whose data pack value differs from the value taken (CountFieldDiffs).
    private void CountFieldDiffs(MapMetadata pack, MapMetadata taken) {
        foreach ((string field, string from, string to) in FieldDiffs(pack, taken)) {
            (int count, List<string> examples) = playedFieldDiffs.GetValueOrDefault(field, (0, []));
            if (examples.Count < 4) {
                examples.Add($"{taken.Id} {from}->{to}");
            }
            playedFieldDiffs[field] = (count + 1, examples);
        }
    }

    // The fields of the property, limit, drop and cash call records, the entrance buffs and the xblock name that differ
    // between two metadata of one map, with both values as text.
    internal static IEnumerable<(string Field, string A, string B)> FieldDiffs(MapMetadata a, MapMetadata b) {
        foreach ((string group, object x, object y) in new (string, object, object)[] {
                     ("Property", a.Property, b.Property), ("Limit", a.Limit, b.Limit), ("Drop", a.Drop, b.Drop), ("CashCall", a.CashCall, b.CashCall),
                 }) {
            foreach (System.Reflection.PropertyInfo member in x.GetType().GetProperties()) {
                if (member.GetIndexParameters().Length > 0 || member.Name == "EqualityContract") {
                    continue;
                }
                string textA = FieldText(member.GetValue(x));
                string textB = FieldText(member.GetValue(y));
                if (textA != textB) {
                    yield return ($"{group}.{member.Name}", textA, textB);
                }
            }
        }
        string buffsA = FieldText(a.EntranceBuffs);
        string buffsB = FieldText(b.EntranceBuffs);
        if (buffsA != buffsB) {
            yield return ("EntranceBuffs", buffsA, buffsB);
        }
        if (a.XBlock != b.XBlock) {
            yield return ("XBlock", a.XBlock, b.XBlock);
        }
    }

    private static string FieldText(object? value) => value switch {
        null => "none",
        string text => text,
        float number => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        System.Collections.IEnumerable list => "[" + string.Join(",", list.Cast<object?>().Select(FieldText)) + "]",
        _ => value.ToString() ?? "",
    };

    // The first environment of a map file whose locale is on, its feature ignored (FeatureOffInstanceMaps); null when
    // the file has none with an xblock name.
    internal static System.Xml.XmlElement? LocaleEnvironment(System.Xml.XmlDocument mapFile) {
        foreach (System.Xml.XmlNode node in mapFile.SelectNodes("ms2/environment")!) {
            if (node is System.Xml.XmlElement environment && M2dXmlGenerator.FeatureLocaleFilter.HasLocale(environment.GetAttribute("locale"))
                && environment.SelectSingleNode("xblock") is System.Xml.XmlElement { } xblock && xblock.GetAttribute("name").Length > 0) {
                return environment;
            }
        }
        return null;
    }

    private MapMetadata Build(int id, string name, MapData pack, Dictionary<int, IReadOnlyList<MapMetadataSpawn>> spawns) {
        // A map the played client's field table has: the client's row (PlayedData); else the data pack's map file.
        MapData data = PlayedData(id, pack);
        bool lacking = PlayedClientMaps.Lacks(playedClientRows, notInPlayedClient, id);
        if (lacking) {
            marked++;
        }
        // The client's list where it has the field (none where its row lists none or it has no row); the data pack's
        // differs (84000006 to 84000046 add 5, 8 and 9, 61000023 to 61000034 add 4) and the server refused casts the
        // client sends. Without a played client the pack's list is kept.
        int[] packDisable = pack.property.skillUseDisable ?? [];
        int[] disableSkills = playedDisableSkills.Count > 0 ? playedDisableSkills.GetValueOrDefault(id, []) : packDisable;
        packLists += packDisable.Length > 0 ? 1 : 0;
        lists += disableSkills.Length > 0 ? 1 : 0;
        changedLists += !disableSkills.SequenceEqual(packDisable) ? 1 : 0;
        // The client's useEPSkill where it has the field (1 where its row has none); the data pack's differs (0 in
        // 00000001 to 00000027, 00001001, 00009051 to 00009073, 51000002, 99999912 and others the client allows).
        // Without a played client the pack's flag is kept.
        bool useEp = playedUseEp.Count > 0 ? playedUseEp.GetValueOrDefault(id, true) : pack.ui.useEPSkill;
        noEp += useEp ? 0 : 1;
        // The client's useRidee where it has the field (1 where its <ui> has no attribute), like useEPSkill above; the data
        // pack's is 0 on maps the client lets a ride start on (2000064 and others). A map the client has no row for
        // (it cannot enter it) and a run without a played client keep the pack's flag.
        bool useRidee = playedUseRidee.TryGetValue(id, out bool playedRidee) ? playedRidee : pack.ui.useRidee;
        noRide += useRidee ? 0 : 1;
        packNoRide += pack.ui.useRidee ? 0 : 1;
        packNoEp += pack.ui.useEPSkill ? 0 : 1;
        float cameraHAngle = playedCameraHAngles.TryGetValue(id, out float playedHAngle) ? playedHAngle : pack.camera.hangle;
        MapMetadata metadata = Create(id, name, data, lacking, disableSkills, useEp, useRidee, cameraHAngle, spawns);
        if (!ReferenceEquals(data, pack)) {
            // Against the pack's map file with the values already taken from the played client above, so only the
            // fields the row now gives are counted.
            CountFieldDiffs(Create(id, name, pack, lacking, disableSkills, useEp, useRidee, cameraHAngle, spawns), metadata);
        }
        survivalMaps += HasSurvival(data.survival) ? 1 : 0;
        // With a played client, an entrance buff the server has no additional effect for is left out: BuffManager.EnterField
        // would log it as an invalid buff on every entry and add nothing.
        if (playedReader != null && metadata.EntranceBuffs.Any(buff => !HasEffect(buff.Id))) {
            DroppedEntranceBuffs[id] = metadata.EntranceBuffs.Where(buff => !HasEffect(buff.Id)).Select(buff => buff.Id).ToArray();
            metadata = metadata with { EntranceBuffs = metadata.EntranceBuffs.Where(buff => HasEffect(buff.Id)).ToArray() };
        }
        return metadata;
    }

    // Whether the server has an additional effect of this id: the data pack's additionaleffect/<id>.xml, or an effect only
    // the played client has (its additional/<nnn>.xml) that the effect ingest takes over (SkillMapper.PlayedOnlyTakenOver,
    // the rule AdditionalEffectMapper applies). 90001209, the entrance buff of the DarkTear maps 2000537 to 2000545,
    // is one: the pack's folder ends at 90001208.
    private bool HasEffect(int id) {
        PackReads.NoteNames(xmlReader, "additionaleffect");
        packEffects ??= xmlReader.Files.Select(file => file.Name)
            .Where(name => name.StartsWith("additionaleffect/", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .Select(name => int.TryParse(name["additionaleffect/".Length..^".xml".Length], out int effectId) ? effectId : 0)
            .Where(effectId => effectId != 0).ToHashSet();
        if (packEffects.Contains(id) || playedReader == null) {
            return packEffects.Contains(id);
        }
        playedEffects ??= PlayedClientAdditionalEffects.Read(playedReader.Files.Where(file => PlayedClientAdditionalEffects.IsAdditionalFile(file.Name))
            .Select(file => playedReader.GetXmlDocument(file)), Helpers.ClientListedRows.Available);
        playedAbilities ??= new Helpers.ClientSpecialAbility(playedReader, xmlReader);
        finals ??= new Helpers.FinalStatusRows(xmlReader);
        return playedEffects.TryGetValue(id, out PlayedClientAdditionalEffects.Entry? entry)
               && SkillMapper.PlayedOnlyTakenOver(id, entry, playedAbilities, finals);
    }

    private static MapMetadata Create(int id, string name, MapData data, bool lacking, int[] disableSkills, bool useEp, bool useRidee, float cameraHAngle,
                                      Dictionary<int, IReadOnlyList<MapMetadataSpawn>> spawns) {
        return new MapMetadata(
            Id: id,
            Name: name,
            XBlock: data.xblock.name.ToLower(),
            Property: new MapMetadataProperty(
                Continent: (Continent) data.property.continentCode,
                Region: (MapRegion) data.property.regionCode,
                Category: data.property.mapCategoryCode,
                Type: (MapType) data.property.mapType,
                BigCity: data.property.bigCity,
                ExploreType: data.property.exploreType,
                TutorialType: data.property.tutorialType,
                RevivalReturnId: data.property.revivalreturnid,
                EnterReturnId: data.property.enterreturnid,
                AutoRevivalType: (AutoReviveType) data.property.autoRevivalType,
                AutoRevivalTime: data.property.autoRevivalTime,
                InfiniteMeretRevival: data.property.infinityMeratRevival,
                NoRevivalHere: data.property.doNotRevivalHere,
                ReviveFullHp: data.property.recoveryFullHP,
                UseTimeEvent: data.property.useTimeEvent,
                HomeReturnable: data.property.homeReturnable,
                DeathPenalty: data.property.deathPenalty,
                OnlyDarkTomb: data.property.onlyDarkTomb,
                PkMode: data.property.pkMode,
                CanFly: data.property.checkFly,
                CanClimb: data.property.checkClimb,
                IndoorType: data.indoor.type,
                MinimapPing: data.property.minimapPing,
                NotInPlayedClient: lacking,
                LimitContent: data.property.limitContent,
                CubeSkillIntervalTime: data.property.cubeSkillIntervalTime,
                CameraHAngle: cameraHAngle) {
                // The parser gives every map a survival object; only the 6 maps whose xml has the element
                // carry values, so an all-zero object is a map without one.
                Survival = !HasSurvival(data.survival) ? null : new MapMetadataSurvival(
                    UserDrop: data.survival.userDrop,
                    UserAdditionalDrop: data.survival.userAdditionalDrop,
                    PlusInven: data.survival.plusInven,
                    PlusInvenBasic: data.survival.plusInven_Basic,
                    PlusInvenZero: data.survival.plusInven_Zero),
            },
            Limit: new MapMetadataLimit(
                Capacity: data.property.capacity,
                MinLevel: data.property.enterMinLevel,
                MaxLevel: data.property.enterMaxLevel,
                RequireQuest: data.property.requireQuest,
                DisableSkills: disableSkills,
                Climb: data.property.checkClimb,
                Fly: data.property.checkFly,
                Move: data.property.limitMove,
                FallDamage: data.ui.fallDamage,
                Dash: useEp,
                Ride: useRidee,
                Pet: data.ui.usePet,
                EnterAdminLevel: data.property.enterAdminLevel),
            Drop: new MapMetadataDrop(
                Level: data.drop.maplevel,
                DropRank: data.drop.droprank,
                GlobalDropBoxId: data.drop.globalDropBoxID),
            Spawns: spawns.GetValueOrDefault(id, new List<MapMetadataSpawn>()),
            CashCall: new MapMetadataCashCall(
                TaxiDeparture: !data.cashCall.cashTaxiNotDeparture,
                TaxiDestination: !data.cashCall.cashTaxiNotDestination,
                Medic: !data.cashCall.cashCallMedicProhibit,
                Market: !data.cashCall.cashCallMarketProhibit,
                Recall: !data.cashCall.RecallOtherUserProhibit),
            // The survival element's enteranceBuffIDs are the property list on every survival map of the KR and NA packs
            // (MapPropertyDataTests), so this list covers them.
            EntranceBuffs: data.property.enteranceBuffIDs.Zip(data.property.enteranceBuffLevels,
                    (skillId, level) => new MapEntranceBuff(skillId, level)).ToArray());
    }

    public static bool HasSurvival(Maple2.File.Parser.Xml.Map.Survival? survival) {
        return survival != null && (survival.userDrop != 0 || survival.userAdditionalDrop != 0 || survival.plusInven != 0
            || survival.plusInven_Basic != 0 || survival.plusInven_Zero != 0);
    }
}
