using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using M2dXmlGenerator;
using Maple2.Database.Context;
using Maple2.Database.Extensions;
using Maple2.Database.Model.Metadata;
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

string language = "en";

Console.OutputEncoding = System.Text.Encoding.UTF8;

bool runNavmesh = false;
bool dropData = false;

foreach (string arg in args) {
    switch (arg) {
        case "--run-navmesh":
            runNavmesh = true;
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

// The feature_setting.xml row (server type) the features are read at: MS2_FEATURE_ENV, unset = Live.
if (!FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env)) {
    Console.Error.WriteLine($"{FeatureLevels.EnvOption} is not one of {string.Join(", ", FeatureLevels.Envs)} (unset or empty = {FeatureLevels.DefaultEnv})");
    Environment.Exit(1);
}

string? ms2Root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
if (ms2Root == null) {
    throw new ArgumentException("MS2_DATA_FOLDER environment variable was not set");
}

string xmlPath = Path.Combine(ms2Root, "Xml.m2d");
string exportedPath = Path.Combine(ms2Root, "Resource/Exported.m2d");
string serverPath = Path.Combine(ms2Root, "Server.m2d");

if (!File.Exists(xmlPath)) {
    throw new FileNotFoundException($"Could not find Xml.m2d file at path: {xmlPath}\n" + DataPack.Hint);
}

// Optional: the Xml.m2d of the client that is played, when it is another version than the data folder's.
// Read from it: the client rows of the constants table (prices, the client's cooltimes and caps), and the
// field table, whose empty rows mark the maps that client cannot load.
string? playedXmlPath = Maple2.Model.Metadata.ClientPriceConstants.PackOption(Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML"));
if (playedXmlPath != null && !File.Exists(playedXmlPath)) {
    throw new FileNotFoundException($"MS2_PLAYED_CLIENT_XML is set, but there is no file at path: {playedXmlPath}");
}
// Optional: loose files read over the played client's pack (PlayedClientOverlay).
IReadOnlyList<string> playedOverlayDirs = PlayedClientOverlay.Dirs(Environment.GetEnvironmentVariable(PlayedClientOverlay.Option));
if (playedOverlayDirs.Count > 0 && playedXmlPath == null) {
    throw new ArgumentException($"{PlayedClientOverlay.Option} is set without MS2_PLAYED_CLIENT_XML: the overlay goes over the played client's pack");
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
if (serverDataDir != null) {
    string serverDataPackDir = Directory.CreateTempSubdirectory("ms2-server-").FullName;
    // The scratch pack is removed on exit, a failed run included.
    void RemoveServerDataPack() {
        try {
            Directory.Delete(serverDataPackDir, true);
        } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    AppDomain.CurrentDomain.ProcessExit += (_, _) => RemoveServerDataPack();
    AppDomain.CurrentDomain.UnhandledException += (_, _) => RemoveServerDataPack();
    serverPath = Path.Combine(serverDataPackDir, "Server.m2d");
    int serverDataFiles = Maple2.File.Ingest.Helpers.ServerDataSet.Pack(serverDataDir,
        Maple2.File.Ingest.Helpers.ServerDataSet.ReadManifest(Maple2.File.Ingest.Helpers.ServerDataSet.ManifestPath), serverPath);
    Console.WriteLine($"{Maple2.File.Ingest.Helpers.ServerDataSet.Option}: {serverDataFiles} files of the manifest's set read instead of Server.m2d");
} else if (!File.Exists(serverPath)) {
    throw new FileNotFoundException($"Could not find Server.m2d file at path: {serverPath}\n" + DataPack.Hint);
}

string? server = Environment.GetEnvironmentVariable("DB_IP");
string? port = Environment.GetEnvironmentVariable("DB_PORT");
string? database = Environment.GetEnvironmentVariable("DATA_DB_NAME");
string? user = Environment.GetEnvironmentVariable("DB_USER");
string? password = Environment.GetEnvironmentVariable("DB_PASSWORD");

if (server == null || port == null || database == null || user == null || password == null) {
    throw new ArgumentException("Database connection information was not set");
}

string worldServerDir = Path.Combine(Paths.SOLUTION_DIR, "Maple2.Server.World");

bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
bool isLinux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
bool isMac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

// check if dotnet ef is installed
Process processCheck;
if (isWindows) {
    processCheck = Process.Start("CMD.exe", "/C dotnet ef");
} else if (isLinux || isMac) {
    processCheck = Process.Start("bash", "-c \"dotnet ef\"");
} else {
    throw new PlatformNotSupportedException("Unsupported OS platform");
}
processCheck.WaitForExit();

if (processCheck.ExitCode != 0) {

    Process installEf;
    if (isWindows) {
        installEf = Process.Start("CMD.exe", "/C dotnet tool install --global dotnet-ef");
    } else if (isLinux || isMac) {
        installEf = Process.Start("bash", "-c \"dotnet tool install --global dotnet-ef\"");
    } else {
        throw new PlatformNotSupportedException("Unsupported OS platform");
    }
    installEf.WaitForExit();
    if (installEf.ExitCode != 0) {
        throw new Exception("Failed to install dotnet-ef. Please install it manually by running 'dotnet tool install --global dotnet-ef'");
    }

    if (isWindows) {
        string dotnetToolsPath = Environment.GetEnvironmentVariable("USERPROFILE") + "/.dotnet/tools";
        string currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        Environment.SetEnvironmentVariable("PATH", currentPath + ";" + dotnetToolsPath);
        Console.WriteLine($"Updated PATH to include {dotnetToolsPath}");
    } else if (isLinux || isMac) {
        string dotnetToolsPath = Environment.GetEnvironmentVariable("HOME") + "/.dotnet/tools";
        string currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        Environment.SetEnvironmentVariable("PATH", currentPath + ":" + dotnetToolsPath);
        Console.WriteLine($"Updated PATH to include {dotnetToolsPath}");
    } else {
        throw new PlatformNotSupportedException("Unsupported OS platform");
    }
}

string cmdCommand = "cd " + worldServerDir + " && dotnet ef database update";

Console.WriteLine("Migrating game database...");

Process process;
if (isWindows) {
    process = Process.Start("CMD.exe", "/C " + cmdCommand);
} else if (isLinux || isMac) {
    process = Process.Start("bash", "-c \"" + cmdCommand + "\"");
} else {
    throw new PlatformNotSupportedException("Unsupported OS platform");
}

process.WaitForExit();

if (process.ExitCode != 0) {
    throw new Exception("Failed to migrate game database.");
}

Console.WriteLine("Game Migration complete!");

string? playedMergedDir = null;
if (playedXmlPath != null && playedOverlayDirs.Count > 0) {
    playedMergedDir = Directory.CreateTempSubdirectory("ms2-played-").FullName;
    // The merged pack is a full copy of the played pack: removed on exit, a failed run included.
    string mergedDir = playedMergedDir;
    void RemoveMerged() {
        try {
            Directory.Delete(mergedDir, true);
        } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    AppDomain.CurrentDomain.ProcessExit += (_, _) => RemoveMerged();
    AppDomain.CurrentDomain.UnhandledException += (_, _) => RemoveMerged();
    string merged = Path.Combine(playedMergedDir, "Xml.m2d");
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

string dataDbConnection = $"Server={server};Port={port};Database={database};User={user};Password={password};oldguids=true";

DbContextOptions options = new DbContextOptionsBuilder()
    .UseMySql(dataDbConnection, ServerVersion.AutoDetect(dataDbConnection)).Options;

Console.WriteLine("Connecting to metadata database...");
using var metadataContext = new MetadataContext(options);

bool schemaChanged = SchemaVersionManager.ShouldRecreateDatabase(metadataContext);

if (dropData || schemaChanged) {
    Console.WriteLine("Dropping metadata database...");
    metadataContext.Database.EnsureDeleted();
    metadataContext.ChangeTracker.Clear();
}
Console.WriteLine("Ensuring metadata database is created...");
metadataContext.Database.EnsureCreated();
metadataContext.Database.ExecuteSqlRaw(@"SET GLOBAL max_allowed_packet=268435456"); // 256MB

// Store schema version after creation
SchemaVersionManager.StoreSchemaVersion(metadataContext);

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

var modelReaders = new List<PrefixedM2dReader> {
    new PrefixedM2dReader("/library/", Path.Combine(ms2Root, "Resource/Library.m2d")),
    new PrefixedM2dReader("/model/map/", Path.Combine(ms2Root, "Resource/Model/Map.m2d")),
    new PrefixedM2dReader("/model/effect/", Path.Combine(ms2Root, "Resource/Model/Effect.m2d")),
    new PrefixedM2dReader("/model/camera/", Path.Combine(ms2Root, "Resource/Model/Camera.m2d")),
    new PrefixedM2dReader("/model/tool/", Path.Combine(ms2Root, "Resource/Model/Tool.m2d")),
    new PrefixedM2dReader("/model/item/", Path.Combine(ms2Root, "Resource/Model/Item.m2d")),
    new PrefixedM2dReader("/model/npc/", Path.Combine(ms2Root, "Resource/Model/Npc.m2d")),
    new PrefixedM2dReader("/model/path/", Path.Combine(ms2Root, "Resource/Model/Path.m2d")),
    new PrefixedM2dReader("/model/character/", Path.Combine(ms2Root, "Resource/Model/Character.m2d")),
    new PrefixedM2dReader("/model/textures/", Path.Combine(ms2Root, "Resource/Model/Textures.m2d")),
};

UpdateDatabase(metadataContext, new TriggerMapper(xmlReader, playedReader));

HashSet<int> globalDropBoxes = new Maple2.File.Parser.ServerTableParser(serverReader).ParseGlobalDropItemBox().Select(entry => entry.Id).ToHashSet();
UpdateDatabase(metadataContext, new ItemMapper(xmlReader, language, false, playedReader, globalDropBoxes, serverReader));
// The locale's shops, for the NPCs whose pack shop is in no shop table (PlayedNpcShops.Select).
HashSet<int> shopIds = NpcMapper.ShopIds(serverReader);
Maple2.File.Ingest.Helpers.RebuiltNpcAi? rebuiltNpcAi = Maple2.File.Ingest.Helpers.RebuiltNpcAi.Create(rebuiltTables, xmlReader, language, playedReader);
UpdateDatabase(metadataContext, new NpcMapper(xmlReader, language, playedReader, shopIds, serverReader, rebuiltNpcAi));

var serverTableMapper = new ServerTableMapper(serverReader, xmlReader, playedReader, originalDropTable, replayAttendGift, exportedReader, serverOverlay, replayEvents, language, rebuiltTables);
UpdateDatabase(metadataContext, serverTableMapper);
UpdateDatabase(metadataContext, new AiMapper(serverReader, rebuiltNpcAi));

UpdateDatabase(metadataContext, new AdditionalEffectMapper(xmlReader, playedReader));
UpdateDatabase(metadataContext, new AnimationMapper(xmlReader, modelReaders.Single(reader => reader.PathPrefix == "/model/npc/")));
UpdateDatabase(metadataContext, new PetMapper(xmlReader, playedReader));
var mapMapper = new MapMapper(xmlReader, language, playedReader);
UpdateDatabase(metadataContext, mapMapper);
UpdateDatabase(metadataContext, new UgcMapMapper(xmlReader));
UpdateDatabase(metadataContext, new ExportedUgcMapMapper(xmlReader));
UpdateDatabase(metadataContext, new RideMapper(xmlReader, playedReader));
UpdateDatabase(metadataContext, new ScriptMapper(xmlReader, language, playedReader));
UpdateDatabase(metadataContext, new SkillMapper(xmlReader, language, playedReader));
UpdateDatabase(metadataContext, new TableMapper(xmlReader, language, playedReader, serverReader, locale));
UpdateDatabase(metadataContext, new AchievementMapper(xmlReader, playedReader));
UpdateDatabase(metadataContext, new FunctionCubeMapper(xmlReader, playedReader));
UpdateDatabase(metadataContext, new BanWordMapper(xmlReader));

NifParserHelper.ParseNif(modelReaders);

UpdateDatabase(metadataContext, new NifMapper());
UpdateDatabase(metadataContext, new NxsMeshMapper());

var index = new FlatTypeIndex(exportedReader);

var xBlockParser = new XBlockParser(exportedReader, index);
if (playedExportedPath != null && !PlayedClientOverlay.SameFile(playedExportedPath, exportedPath)) {
    // What the played client's xblocks change against the data folder's, per entity kind (PlayedXBlocks.Diff).
    using var packExportedReader = new M2dReader(exportedPath);
    var packXBlockParser = new XBlockParser(packExportedReader, new FlatTypeIndex(packExportedReader));
    Maple2.File.Ingest.Helpers.PlayedXBlocks.Census census = Maple2.File.Ingest.Helpers.PlayedXBlocks.Diff(
        packExportedReader, packXBlockParser, exportedReader, xBlockParser, mapMapper.Results.Select(map => map.XBlock));
    Maple2.File.Ingest.Helpers.PlayedXBlocks.Report(census);
    if (census.PackOnly > 0) {
        // A map xblock only the data pack has would lose its entities and navmesh; the played pack is not the one the maps name.
        throw new InvalidOperationException($"{Maple2.File.Ingest.Helpers.PlayedXBlocks.Option}: {census.PackOnly} map xblocks are only in the data pack; the played pack does not match the played field table");
    }
}

MapEntityMapper? mapEntityMapper = new MapEntityMapper(metadataContext, xBlockParser, serverReader);
UpdateDatabase(metadataContext, mapEntityMapper);

// Quests come after the map entities: with MS2_PLAYED_CLIENT_XML set, a quest whose npc stands only on maps the played
// client lacks, or whose script moves the player to one, is left out (PlayedClientQuestGuard).
QuestMapper.PlayedClientGuard? questGuard = playedReader == null ? null
    : QuestMapper.PlayedClientGuard.From(mapMapper.Results.Select(map => (map.Id, map.XBlock, map.Property.NotInPlayedClient)), mapEntityMapper.Results, serverTableMapper.Results);
// A SpawnNpc game event whose region spawn its field lacks puts no npc there (EventNpcRegions); listed, not changed.
List<string> eventNpcGaps = EventNpcRegions.Missing(mapMapper.Results.Select(map => (map.Id, map.XBlock)), mapEntityMapper.Results, serverTableMapper.Results);
if (eventNpcGaps.Count > 0) {
    Console.WriteLine($"Warning: {eventNpcGaps.Count} SpawnNpc game events name a region spawn their field lacks; their npc never stands there:".ColorYellow());
    foreach (string gap in eventNpcGaps) {
        Console.WriteLine("  " + gap);
    }
}
// The entities are many; nothing after this reads them from the mapper.
mapEntityMapper = null;
UpdateDatabase(metadataContext, new QuestMapper(xmlReader, language, playedReader, questGuard));

var mapDataMapper = new MapDataMapper(metadataContext, xBlockParser);

UpdateDatabase(metadataContext, mapDataMapper);

mapDataMapper.ReportStats();

if (runNavmesh) {
    // Only the PhysX props of the nifs are read from here on.
    NifParserHelper.KeepPhysXPropsOnly();
    _ = new NavMeshMapper(metadataContext, exportedReader, xBlockParser);
}

Console.WriteLine("Done!".ColorGreen());

void UpdateDatabase<T>(DbContext context, TypeMapper<T> mapper) where T : class {
    string? tableName = context.GetTableName<T>();
    Debug.Assert(!string.IsNullOrEmpty(tableName), $"Invalid table name: {tableName}");

    Console.Write($"Processing {tableName}... ");
    uint crc32C = mapper.Process();
    Console.Write($"Finished in {mapper.ElapsedMilliseconds}ms");
    Console.WriteLine();

    var checksum = context.Find<TableChecksum>(tableName);
    if (checksum != null) {
        if (checksum.Crc32C == crc32C) {
            Console.WriteLine($"Table {tableName} is up-to-date".ColorGreen());
            return;
        }

        checksum.Crc32C = crc32C;
        Console.WriteLine($"Table {tableName} outdated".ColorRed());
        int result = context.Database.ExecuteSqlRaw(@$"DELETE FROM `{tableName}`");
        Console.WriteLine($"Removed table {tableName} rows: {result}");
    }

    Stopwatch stopwatch = Stopwatch.StartNew();
    // Write entries to table
    foreach (T result in mapper.Results) {
        context.Add(result);
    }

    // Write checksum to table
    if (checksum == null) {
        context.Add(new TableChecksum {
            TableName = tableName,
            Crc32C = crc32C,
        });
    } else {
        context.Update(checksum);
    }

    context.SaveChanges();

    stopwatch.Stop();
    Console.WriteLine($"Wrote {mapper.Results.Count} entries to {tableName} in {stopwatch.ElapsedMilliseconds}ms");
}
