using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Server.Game.Manager.Field;
using Serilog;

namespace Maple2.Server.Game.Util;

/// <summary>
/// What the maps need besides the program: rows in the metadata database (the ingest) and a navmesh file each (a git
/// submodule, or the ingest with --run-navmesh; the build copies them beside the program). A server without them
/// started as any other and refused every entry.
/// </summary>
public static class MapFilesCheck {
    // 2 and 3 are taken by GAME_CHANNEL (Program).
    public const int EXIT_CODE = 4;
    private const int NAMED_MAPS = 5;
    // Below it are the client's own scenes (login 1, character select 2, gamemode 1001) and test maps: nobody enters them.
    private const int FIRST_PLAYED_MAP = 1_000_000;
    // Test maps of the global client with nothing to stand on: the ingest can build no navmesh of them, so a warning that
    // names them would never end.
    private static readonly int[] MAPS_WITHOUT_FLOOR = [99999915, 99999988, 99999997];

    public readonly record struct Map(int Id, string XBlock, bool NotInPlayedClient);

    /// <summary>
    /// Looks once at the start. False: no map can be entered, so the server must not open its port.
    /// </summary>
    public static bool Run(MapMetadataStorage maps, MapEntityStorage entities, ILogger logger) {
        return Run(maps.GetXBlocks().Select(map => new Map(map.Id, map.XBlock, map.NotInPlayedClient)).ToList(),
            entities.GetXBlocks(), Navigation.MeshFolder, logger);
    }

    public static bool Run(IReadOnlyCollection<Map> maps, IReadOnlySet<string> withEntities, string meshFolder, ILogger logger) {
        if (maps.Count == 0 || withEntities.Count == 0) {
            logger.Error("The metadata database has no {Rows}, so no map can be entered: the ingest did not run or did not finish. " +
                         "Run it to its end (setup.bat on Windows, else Maple2.File.Ingest; the last lines say why it stops) and start the servers again. " +
                         "The ingest and the servers must use the same .env (DATA_DB_NAME)", maps.Count == 0 ? "maps" : "map entities");
            return false;
        }

        // One listing of the folder, not one look per map.
        HashSet<string> meshes = MeshesIn(meshFolder);
        if (meshes.Count == 0) {
            logger.Error("There are no navigation meshes in {Folder}, so no map can be entered. " +
                         "Get them into the source folder Maple2.Server.Game/Navmeshes: with a git clone by \"git submodule update --init\"; " +
                         "with a ZIP download (it leaves the folder empty) by setup.bat without -NoNavmesh, or by Maple2.File.Ingest --run-navmesh (some hours). " +
                         "Then build Maple2.Server.Game again, which copies them beside the server (start.bat builds; with docker: docker compose build)", meshFolder);
            return false;
        }

        // A map without entities, or one that is not in the played client, has no field whatever files are there: the
        // data's own gap, nothing the owner can do.
        List<string> missing = maps
            .Where(map => map.Id >= FIRST_PLAYED_MAP && !MAPS_WITHOUT_FLOOR.Contains(map.Id) && !map.NotInPlayedClient && withEntities.Contains(map.XBlock) && !meshes.Contains(map.XBlock))
            .Select(map => map.XBlock)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        if (missing.Count > 0) {
            logger.Warning("{Count} maps have no navigation mesh in {Folder} and cannot be entered: {Maps}{More}. " +
                           "Maple2.File.Ingest --missing-navmesh builds them (minutes); then build Maple2.Server.Game again",
                missing.Count, meshFolder, string.Join(", ", missing.Take(NAMED_MAPS)), missing.Count > NAMED_MAPS ? ", ..." : "");
        }
        return true;
    }

    private static HashSet<string> MeshesIn(string folder) {
        // As the file system itself compares names.
        var names = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (Directory.Exists(folder)) {
            foreach (string file in Directory.EnumerateFiles(folder, "*.navmesh")) {
                names.Add(Path.GetFileNameWithoutExtension(file));
            }
        }
        return names;
    }
}
