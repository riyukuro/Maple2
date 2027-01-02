using System.Globalization;
using M2dXmlGenerator;
using Maple2.Database.Context;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Nif;
using Maple2.File.Parser.Flat;
using Maple2.File.Parser.MapXBlock;
using Maple2.File.Parser.Tools;
using Maple2.Tools;
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

string language = "en";

Console.OutputEncoding = System.Text.Encoding.UTF8;
ConsoleColors.Enable();

bool runNavmesh = false;
bool missingNavmesh = false;
bool dropData = false;

foreach (string arg in args) {
    switch (arg) {
        case "--run-navmesh":
            runNavmesh = true;
            break;
        case "--missing-navmesh":
            missingNavmesh = true;
            break;
        case "--drop-data":
            dropData = true;
            break;
    }
}

// Force Globalization to en-US because we use periods instead of commas for decimals. CurrentCulture covers only
// this thread; the parallel and pool threads take the default.
CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = new CultureInfo("en-US");

DotEnv.Load();

// The saved-item migration of the played-client item values (ItemValuesCommand), not an ingest.
if (args.Length > 0 && args[0] == Maple2.File.Ingest.ItemValues.ItemValuesCommand.Name) {
    Environment.Exit(Maple2.File.Ingest.ItemValues.ItemValuesCommand.Run(args[1..], Console.Out));
}
// The fork's server data set (ServerDataSet): manifest, extract and verify, not an ingest.
if (args.Length > 0 && args[0] == Maple2.File.Ingest.Helpers.ServerDataSet.CommandName) {
    Environment.Exit(Maple2.File.Ingest.Helpers.ServerDataSet.Run(args[1..], Console.Out));
}

// The one-time back-grant of trophy 21210001's points the played client lists (TrophyPointsCommand), not an ingest.
if (args.Length > 0 && args[0] == Maple2.File.Ingest.TrophyPoints.TrophyPointsCommand.Name) {
    Environment.Exit(Maple2.File.Ingest.TrophyPoints.TrophyPointsCommand.Run(args[1..], Console.Out));
}

// Checks of the settings (.env) without an ingest: setup.ps1 runs them before the long steps (SetupCheck).
if (args.Length > 0 && args[0] == SetupCheck.CommandName) {
    Environment.Exit(SetupCheck.Run(args[1..], Console.Out));
}

// Optional: only some of the tables (ImportTables, ImportRun).
IReadOnlySet<string>? only = ImportTables.Read(args, out string? onlyProblem);
if (onlyProblem == null && only != null && dropData) {
    onlyProblem = $"{ImportTables.Option} and --drop-data exclude each other: an empty database needs every table";
}
if (onlyProblem != null) {
    Console.Error.WriteLine(onlyProblem);
    Environment.Exit(1);
}

string? languageEnv = Environment.GetEnvironmentVariable("LANGUAGE");
if (languageEnv == null) {
    throw new ArgumentException("LANGUAGE environment variable was not set");
}
language = languageEnv.ToLower();

// The feature.xml / feature_setting.xml column the data is filtered by (Maple2.Tools.Locale, shared with the server).
if (!Locale.TryRead(out string locale, out string localeError)) {
    Console.Error.WriteLine(localeError);
    Environment.Exit(1);
}

// The client the data is for: some files are read in another way for the global one.
if (ClientVersion.Problem() is { } versionError) {
    Console.Error.WriteLine(versionError);
    Environment.Exit(1);
}

// The feature_setting.xml row (server type) the features are read at: MS2_FEATURE_ENV, unset = Live.
if (!FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env)) {
    Console.Error.WriteLine($"{FeatureLevels.EnvOption} is not one of {string.Join(", ", FeatureLevels.Envs)} (unset or empty = {FeatureLevels.DefaultEnv})");
    Environment.Exit(1);
}

// Before any pack is read: the ingest drops DATA_DB_NAME when its layout changed, so it may never be the game database,
// by its name or by what is in it. Nor may it hold the data of the other client, unless it is to be dropped.
if (!SetupCheck.MayIngest(Console.Error, dropData)) {
    Environment.Exit(1);
}

// Held until the process ends; before anything reads what the database holds.
using ImportLock? importLock = ImportLock.Take(DatabaseSettings.ServerConnection(), DatabaseSettings.Name(DatabaseSettings.DataVariable)!, out string? lockProblem);
if (importLock == null) {
    Console.Error.WriteLine(lockProblem);
    Environment.Exit(1);
}

string dataDbConnection = DatabaseSettings.Connection(DatabaseSettings.DataVariable);

DbContextOptions options = new DbContextOptionsBuilder()
    .UseMySql(dataDbConnection, ServerVersion.AutoDetect(dataDbConnection),
        // Emptying a big table (map-entity: over 260,000 rows) takes longer than the usual 30 seconds on a busy machine.
        mySql => mySql.CommandTimeout(600)).Options;

Console.WriteLine("Connecting to metadata database...");
using var metadataContext = new MetadataContext(options);

bool schemaChanged = SchemaVersionManager.ShouldRecreateDatabase(metadataContext);
if (only != null && schemaChanged) {
    Console.Error.WriteLine($"{ImportTables.Option} needs a database a full import of this version has filled, and {metadataContext.Database.GetDbConnection().Database} is none. " +
                            "Nothing was changed; run the import once without it.");
    Environment.Exit(1);
}

string? ms2Root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
if (ms2Root == null) {
    throw new ArgumentException("MS2_DATA_FOLDER environment variable was not set");
}

string xmlPath = Path.Combine(ms2Root, "Xml.m2d");
string exportedPath = Path.Combine(ms2Root, DataPack.Exported);
string serverPath = Path.Combine(ms2Root, "Server.m2d");

if (!File.Exists(xmlPath)) {
    throw new FileNotFoundException($"Could not find Xml.m2d file at path: {xmlPath}\n" + DataPack.Hint);
}
// Before a database is touched: with the client's own Xml.m2d the ingest ended in a null reference in one of its mappers.
if (DataPack.XmlProblem(xmlPath) is { } xmlProblem) {
    Console.Error.WriteLine(xmlProblem);
    Environment.Exit(1);
}

// Optional: the Xml.m2d of the client that is played, when it is another version than the data folder's.
// Read from it: the client rows of the constants table (prices, the client's cooltimes and caps), and the
// field table, whose empty rows mark the maps that client cannot load.
// Unset with CLIENT_VERSION=12: the data folder's own, which is that client's.
string? playedXmlPath = Maple2.Model.Metadata.ClientPriceConstants.PackOption(Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML"))
    ?? (ClientVersion.IsGms2 ? xmlPath : null);
if (playedXmlPath != null && !File.Exists(playedXmlPath)) {
    throw new FileNotFoundException($"MS2_PLAYED_CLIENT_XML is set, but there is no file at path: {playedXmlPath}");
}
if (ClientVersion.IsGms2 && DataPack.KoreanClientProblem(playedXmlPath!) is { } koreanClient) {
    Console.Error.WriteLine(koreanClient);
    Environment.Exit(1);
}
// Optional: loose files read over the played client's pack (PlayedClientOverlay).
IReadOnlyList<string> playedOverlayDirs = PlayedClientOverlay.Dirs(Environment.GetEnvironmentVariable(PlayedClientOverlay.Option));
if (playedOverlayDirs.Count > 0 && playedXmlPath == null) {
    throw new ArgumentException($"{PlayedClientOverlay.Option} is set without MS2_PLAYED_CLIENT_XML: the overlay goes over the played client's pack");
}
if (PackLanguages.Problem(xmlPath, playedXmlPath, PlayedClientOverlay.Files(playedOverlayDirs).Keys, language) is { } languageProblem) {
    Console.Error.WriteLine(languageProblem + " Nothing was changed.");
    Environment.Exit(1);
}
// Optional: the Resource/Exported.m2d of the client that is played; the map entities, map data and navmesh are read
// from its xblocks instead of the data folder's (PlayedXBlocks).
string? playedExportedPath = Maple2.File.Ingest.Helpers.PlayedXBlocks.Path(Environment.GetEnvironmentVariable(Maple2.File.Ingest.Helpers.PlayedXBlocks.Option));
if (playedExportedPath != null && playedXmlPath == null) {
    throw new ArgumentException($"{Maple2.File.Ingest.Helpers.PlayedXBlocks.Option} is set without MS2_PLAYED_CLIENT_XML: the played client's field table names the xblocks");
}
if (playedExportedPath != null && !File.Exists(playedExportedPath)) {
    throw new FileNotFoundException($"{Maple2.File.Ingest.Helpers.PlayedXBlocks.Option} is set, but there is no file at path: {playedExportedPath}");
}
if (playedExportedPath != null) {
    // An Exported pack holds the xblocks and the flat types they name; anything else (a Xml.m2d, another pack) is refused
    // before the database is touched.
    using var playedExportedCheck = new M2dReader(playedExportedPath);
    foreach (string folder in new[] { "xblock/", "flat/" }) {
        if (!playedExportedCheck.Files.Any(file => file.Name.StartsWith(folder))) {
            throw new ArgumentException($"{Maple2.File.Ingest.Helpers.PlayedXBlocks.Option} is not an Exported pack: no {folder} entries in {playedExportedPath}");
        }
    }
}

// Optional: read the server pack's original (KMS) drop table instead of today's (ServerDropTable).
bool originalDropTable = Maple2.File.Ingest.Helpers.ServerDropTable.UseOriginal(Environment.GetEnvironmentVariable(Maple2.File.Ingest.Helpers.ServerDropTable.Option));
// Optional: keep one ended attendance gift event, moved to start on the ingest day (AttendGiftReplay).
bool replayAttendGift = Maple2.File.Ingest.Helpers.AttendGiftReplay.Enabled(Environment.GetEnvironmentVariable(Maple2.File.Ingest.Helpers.AttendGiftReplay.Option));
// Optional: keep the ended events of the listed ids, moved to start on the ingest day (EventReplay).
int[] replayEvents = Maple2.File.Ingest.Helpers.EventReplay.Ids(Environment.GetEnvironmentVariable(Maple2.File.Ingest.Helpers.EventReplay.Option));
// Optional: a directory of server pack files read instead of the pack's (ServerOverlay).
var serverOverlay = Maple2.File.Ingest.Helpers.ServerOverlay.FromEnvironment();
if (serverOverlay.Root != null) {
    Console.WriteLine($"{Maple2.File.Ingest.Helpers.ServerOverlay.Option}: {serverOverlay.Root}");
}
// Optional: the server tables built from the fork's own rules instead of read from the server pack (RebuiltTables).
var rebuiltTables = Maple2.File.Ingest.Helpers.RebuiltTables.Parse(Environment.GetEnvironmentVariable(Maple2.File.Ingest.Helpers.RebuiltTables.Option));
if (rebuiltTables.Any) {
    Console.WriteLine($"{Maple2.File.Ingest.Helpers.RebuiltTables.Option}: {rebuiltTables} built by the fork instead of read from the server pack");
}

if (!File.Exists(exportedPath)) {
    throw new FileNotFoundException($"Could not find Exported.m2d file at path: {exportedPath}\n" +
                                    "Exported.m2d is in the Data/Resource folder of a MapleStory 2 client: MS2_DATA_FOLDER is (a copy of) the client's Data folder.");
}

// Optional: the fork's server data set read instead of Server.m2d (ServerDataSet), packed into a scratch pack.
string? serverDataDir = Maple2.File.Ingest.Helpers.ServerDataSet.Dir(Environment.GetEnvironmentVariable(Maple2.File.Ingest.Helpers.ServerDataSet.Option), locale);
Maple2.File.Ingest.Helpers.ScratchFolder? serverDataPack = null;
if (serverDataDir != null) {
    serverDataPack = new Maple2.File.Ingest.Helpers.ScratchFolder("ms2-server-");
    serverPath = Path.Combine(serverDataPack.Path, "Server.m2d");
    int serverDataFiles = Maple2.File.Ingest.Helpers.ServerDataSet.Pack(serverDataDir,
        Maple2.File.Ingest.Helpers.ServerDataSet.ReadManifest(Maple2.File.Ingest.Helpers.ServerDataSet.ManifestPath), serverPath);
    Console.WriteLine($"{Maple2.File.Ingest.Helpers.ServerDataSet.Option}: {serverDataFiles} files of the manifest's set read instead of Server.m2d");
} else if (!File.Exists(serverPath)) {
    throw new FileNotFoundException($"Could not find Server.m2d file at path: {serverPath}\n" + DataPack.Hint);
}

// The skills that a server pack changes, checked before a database is touched.
var skillProblems = new List<string>();
PackSkills? packSkills = PackSkills.Read(xmlPath, playedXmlPath, PlayedClientOverlay.Files(playedOverlayDirs).Keys.ToArray(), locale, env,
    Environment.GetEnvironmentVariable, skillProblems);
if (skillProblems.Count > 0) {
    Console.Error.WriteLine("The changed skills cannot be imported, nothing was changed:\n  " + string.Join("\n  ", skillProblems));
    Environment.Exit(1);
}
if (packSkills != null) {
    Console.WriteLine(packSkills);
}
// The items it changes in the data folder: with a played client their values go before that client's.
var itemProblems = new List<string>();
PackItemChanges? packItems = playedXmlPath == null ? null : PackItemChanges.Read(xmlPath, Environment.GetEnvironmentVariable, itemProblems);
if (itemProblems.Count > 0) {
    Console.Error.WriteLine("The changed items cannot be imported, nothing was changed:\n  " + string.Join("\n  ", itemProblems));
    Environment.Exit(1);
}

// The migrations of the game database (GAME_DB_NAME) run in the World server's project.
if (only == null) {
    DotnetTool.EnsureEf();
    Console.WriteLine("Migrating game database...");
    if (DotnetTool.Run(Path.Combine(Paths.SOLUTION_DIR, "Maple2.Server.World"), "ef", "database", "update") != 0) {
        throw new Exception("Failed to migrate game database.");
    }

    Console.WriteLine("Game Migration complete!");
} else {
    Console.WriteLine($"{ImportTables.Option}: the game database is left alone; a full import, or the World server's project, migrates it.");
}

Maple2.File.Ingest.Helpers.ScratchFolder? playedMerged = null;
if (playedXmlPath != null && playedOverlayDirs.Count > 0) {
    // The merged pack is a full copy of the played pack.
    playedMerged = new Maple2.File.Ingest.Helpers.ScratchFolder("ms2-played-");
    string merged = Path.Combine(playedMerged.Path, "Xml.m2d");
    PlayedClientOverlay.Counts counts = PlayedClientOverlay.Merge(playedXmlPath, PlayedClientOverlay.Files(playedOverlayDirs), merged);
    Console.WriteLine($"{PlayedClientOverlay.Option}: {string.Join(';', playedOverlayDirs)} over {playedXmlPath} " +
                      $"({counts.Replaced} replaced, {counts.Added.Count} added)");
    PackTables.PlayedOverlayNames = counts.Added.ToHashSet();
    playedXmlPath = merged;
}
// A pack is opened once: M2dReader maps the file for reading and writing, and Windows refuses a second open of it ("used by
// another process"), also from this process. Linux allows it.
using var xmlReader = new M2dReader(xmlPath);
using var exportedReader = new M2dReader(Maple2.File.Ingest.Helpers.PlayedXBlocks.ExportedPath(exportedPath, playedExportedPath));
using var serverReader = new M2dReader(serverPath);
using M2dReader? playedReader = playedXmlPath == null ? null
    : PlayedClientOverlay.SameFile(playedXmlPath, xmlPath) ? xmlReader : new M2dReader(playedXmlPath);
serverDataPack?.ReadBy(serverReader);
if (playedReader != null) {
    playedMerged?.ReadBy(playedReader);
}

// What each table is made from (PackReads): watched from the first read on.
using var reads = new PackReads();
reads.Watch(xmlReader, "Xml", xmlPath);
if (playedReader != null) {
    reads.Watch(playedReader, "Played", playedXmlPath!);
}
reads.Watch(serverReader, "Server", serverPath);
reads.Watch(exportedReader, "Exported", PlayedXBlocks.ExportedPath(exportedPath, playedExportedPath));
if (serverOverlay.Root != null) {
    reads.WatchFolder(ServerOverlay.ReadsLabel, serverOverlay.Root);
}

if (dropData || schemaChanged) {
    Console.WriteLine("Dropping metadata database...");
    metadataContext.Database.EnsureDeleted();
    metadataContext.ChangeTracker.Clear();
}
if (only == null) {
    Console.WriteLine("Ensuring metadata database is created...");
    metadataContext.Database.EnsureCreated();
}
using (var packetConnection = new MySqlConnection(dataDbConnection)) {
    packetConnection.Open();
    if (PacketSize.Raise(packetConnection) is { } packetWarning) {
        Console.WriteLine(packetWarning.ColorYellow());
    }
}

if (only == null) {
    // Store schema version after creation
    SchemaVersionManager.StoreSchemaVersion(metadataContext);
    MetadataClientVersion.Store(metadataContext, ClientVersion.Number);
}

Console.WriteLine("Starting data ingestion...");

// Filter Xml results based on feature settings.
Filter.Load(xmlReader, locale, env);
// The client turns off a feature with no level for the locale; the parser's filter keeps it (FeatureLevels).
FeatureLevels.Apply();
// With a played client, its own feature tables decide: the client reads feature.xml and feature_setting.xml from its
// pack (CFeatureManager::Init), and its levels differ from the data folder's (KR Live is 78 there, 56 here).
if (playedReader != null) {
    Dictionary<string, int>? playedFeatures = FeatureLevels.PlayedEnabled(playedReader, locale, env, out int playedLevel);
    if (playedFeatures == null) {
        Console.WriteLine($"The played client's pack has no {FeatureLevels.FeatureTable}; features follow the data folder's.");
    } else if (playedLevel == 0) {
        Console.Error.WriteLine($"The played client's {FeatureLevels.FeatureSettingTable} has no {env} level for {locale}, so that client turns every feature off. " +
                                "Run with the played client's LOCALE, or without MS2_PLAYED_CLIENT_XML.");
        Environment.Exit(1);
    } else {
        FeatureLocaleFilter.Features = playedFeatures;
        Console.WriteLine($"Features: the played client's tables at {env} {locale} = {playedLevel}, {playedFeatures.Count} on.");
    }
}
PackTables.Load(xmlReader, locale);
Console.WriteLine($"Rows filtered for {locale}; table/<region> files read from {PackTables.Locale}.");
if (playedReader != null && PackTables.PlayedLocaleWarning(PackTables.RegionFolders(PackTables.PlayedNames(playedReader)), locale) is { } playedLocaleWarning) {
    Console.WriteLine(playedLocaleWarning);
}

// new TriggerGenerator(xmlReader).Generate();

List<PrefixedM2dReader> modelReaders = DataPack.Models.Select(model => new PrefixedM2dReader(model.Prefix, Path.Combine(ms2Root, model.Pack))).ToList();

foreach ((PrefixedM2dReader reader, (string prefix, string pack)) in modelReaders.Zip(DataPack.Models.Select(model => (model.Prefix, model.Pack)))) {
    reads.Watch(reader, "Model" + prefix.TrimEnd('/'), Path.Combine(ms2Root, pack), byExtension: true);
}
// The data folder's own xblocks, compared with the played client's (PlayedXBlocks.Diff).
using M2dReader? packExportedReader = playedExportedPath == null || PlayedClientOverlay.SameFile(playedExportedPath, exportedPath) ? null : new M2dReader(exportedPath);
if (packExportedReader != null) {
    reads.Watch(packExportedReader, "DataExported", exportedPath);
}
// Optional: the maps the ingest goes on without when their xblock cannot be read (XBlockErrors).
IReadOnlySet<string> skippedMaps = XBlockErrors.Names(Environment.GetEnvironmentVariable(XBlockErrors.Option));

// From here on every pack is read inside a step: what a mapper takes, and what several share (PackReads.Once), is then
// known as that table's source.
bool hadMaps = metadataContext.MapMetadata.Any();
using var run = new ImportRun(metadataContext, reads, () => ImportSettings.Of(reads, language, locale, ClientVersion.Number), only,
    AttendGiftReplay.IngestNow(), Console.Out);
AppDomain.CurrentDomain.UnhandledException += (_, _) => {
    if (run.Stopped() is { } stopped) {
        Console.WriteLine();
        Console.WriteLine(stopped.ColorRed());
    }
};
var facts = new ImportFacts(metadataContext, playedReader != null, packSkills, packItems);

run.Step(() => new TriggerMapper(xmlReader, playedReader));
run.Step(() => new ItemMapper(xmlReader, language, false, playedReader, GlobalDropBoxes(), serverReader) { PackChanges = packItems }, facts.PackItems);
if (run.Ran("item")) {
    facts.Item.Made();
    facts.ItemSkill.Made();
}
if (rebuiltTables.Has(RebuiltTables.NpcAi) || rebuiltTables.Has(RebuiltTables.NpcAiNamed)) {
    run.Tie("npc", "ai");
}
run.Step(() => new NpcMapper(xmlReader, language, playedReader, ShopIds(), serverReader, NpcAi()));
if (run.Ran("npc")) {
    facts.Npc.Made();
}

run.Step(() => new ServerTableMapper(serverReader, xmlReader, playedReader, originalDropTable, replayAttendGift, exportedReader, serverOverlay, replayEvents, language, rebuiltTables),
    facts.Item);
run.Step(() => new AiMapper(serverReader, NpcAi()));

run.Step(() => new AdditionalEffectMapper(xmlReader, playedReader));
run.Step(() => new AnimationMapper(xmlReader, modelReaders.Single(reader => reader.PathPrefix == "/model/npc/")));
run.Step(() => new PetMapper(xmlReader, playedReader));
run.Step(() => new MapMapper(xmlReader, language, playedReader));
run.Step(() => new UgcMapMapper(xmlReader));
run.Step(() => new ExportedUgcMapMapper(xmlReader));
run.Step(() => new RideMapper(xmlReader, playedReader));
run.Step(() => new ScriptMapper(xmlReader, language, playedReader));
run.Step(() => new SkillMapper(xmlReader, language, playedReader, packSkills), facts.ItemSkill, facts.PackSkills);
run.Step(() => new TableMapper(xmlReader, language, playedReader, serverReader, locale));
run.Step(() => new AchievementMapper(xmlReader, playedReader));
run.Step(() => new FunctionCubeMapper(xmlReader, playedReader));
run.Step(() => new BanWordMapper(xmlReader));

run.Step(() => {
    ReadNifs();
    return new NifMapper();
});
run.Step(() => {
    ReadNifs();
    return new NxsMeshMapper();
});

run.Step(() => {
    ReadNifs();
    XBlockParser parser = XBlocks(exportedReader);
    if (packExportedReader != null) {
        // What the played client's xblocks change against the data folder's, per entity kind (PlayedXBlocks.Diff).
        PlayedXBlocks.Census census = PlayedXBlocks.Diff(packExportedReader, XBlocks(packExportedReader), exportedReader, parser,
            metadataContext.MapMetadata.AsNoTracking().OrderBy(map => map.Id).Select(map => map.XBlock).ToList());
        PlayedXBlocks.Report(census);
        if (census.PackOnly > 0) {
            // A map xblock only the data pack has would lose its entities and navmesh; the played pack is not the one the maps name.
            throw new InvalidOperationException($"{PlayedXBlocks.Option}: {census.PackOnly} map xblocks are only in the data pack; the played pack does not match the played field table");
        }
    }
    return new MapEntityMapper(metadataContext, parser, serverReader);
}, facts.Npc, facts.MapXBlock);

if (run.Ran("map") || run.Ran("map-entity") || run.Ran("server-table")) {
    // A SpawnNpc game event whose region spawn its field lacks puts no npc there (EventNpcRegions); listed, not changed.
    List<string> eventNpcGaps = facts.EventNpcGaps();
    if (eventNpcGaps.Count > 0) {
        Console.WriteLine($"Warning: {eventNpcGaps.Count} SpawnNpc game events name a region spawn their field lacks; their npc never stands there:".ColorYellow());
        foreach (string gap in eventNpcGaps) {
            Console.WriteLine("  " + gap);
        }
    }
}
// Quests come after the map entities: with MS2_PLAYED_CLIENT_XML set, a quest whose npc stands only on maps the played
// client lacks, or whose script moves the player to one, is left out (PlayedClientQuestGuard).
run.Step(() => new QuestMapper(xmlReader, language, playedReader, facts.Guard), facts.QuestGuard == null ? [] : [facts.QuestGuard]);
// The entities are many; nothing after this reads them.
facts.Forget();

MapDataMapper? mapDataMapper = null;
run.Step(() => {
    ReadNifs();
    return mapDataMapper = new MapDataMapper(metadataContext, XBlocks(exportedReader));
}, facts.MapXBlock);
mapDataMapper?.ReportStats();

run.Finish();

if (!runNavmesh && (run.Ran("map-entity") || run.Ran("map-data"))) {
    // The models are read already: both steps need them.
    var input = new Lazy<NavmeshInput>(() => new NavmeshInput(exportedReader));
    foreach (string line in OldNavmeshes.Notice(metadataContext.MapMetadata.Select(map => map.XBlock).ToHashSet(), xBlock => input.Value.IsCurrent(xBlock),
                 hadMaps && (run.Changed("map-entity") || run.Changed("map-data")))) {
        Console.WriteLine(line.ColorYellow());
    }
}
if (runNavmesh || missingNavmesh) {
    Console.WriteLine("The database is done. The navmeshes come now; if this is stopped, run the ingest again with the same navmesh option, and it goes on with the maps that are left.");
    ReadNifs();
    // Only the PhysX props of the nifs are read from here on.
    NifParserHelper.KeepPhysXPropsOnly();
    _ = new NavMeshMapper(metadataContext, exportedReader, XBlocks(exportedReader), missingOnly: !runNavmesh);
}

Console.WriteLine("Done!".ColorGreen());

HashSet<int> GlobalDropBoxes() => PackReads.Once(serverReader, "global-drop-boxes",
    () => new Maple2.File.Parser.ServerTableParser(serverReader).ParseGlobalDropItemBox().Select(entry => entry.Id).ToHashSet());

// The locale's shops, for the NPCs whose pack shop is in no shop table (PlayedNpcShops.Select).
HashSet<int> ShopIds() => PackReads.Once(serverReader, "shop-ids", () => NpcMapper.ShopIds(serverReader));

RebuiltNpcAi? NpcAi() => PackReads.Once(xmlReader, "rebuilt-npc-ai", () => RebuiltNpcAi.Create(rebuiltTables, xmlReader, language, playedReader));

void ReadNifs() => PackReads.Once(modelReaders, "nif", () => {
    NifParserHelper.ParseNif(modelReaders);
    return true;
});

XBlockParser XBlocks(M2dReader reader) {
    // The parser reads a type or a block when it is asked for, and keeps it: the next table would not show as a reader.
    PackReads.Note(reader, "flat");
    PackReads.Note(reader, "xblock");
    return PackReads.Once(reader, "xblocks", () => new XBlockParser(reader, new FlatTypeIndex(reader)).StopWhenUnreadable(skippedMaps));
}
