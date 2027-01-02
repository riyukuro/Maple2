using Maple2.Tools;

namespace Maple2.File.Ingest.Helpers;

// What an import says of the navmeshes it does not build. The database has the new map at its end, the navmesh of the map
// is a file beside it and stays the old one until an import with --run-navmesh: npcs then walk through a wall that was
// added, or stop at one that is gone.
public static class OldNavmeshes {
    private const int NamesShown = 10;

    // xBlocks: the maps of the database. isCurrent: whether a navmesh with a note of its input was built from the map's
    // current data (NavmeshInput). mapsChanged: the import wrote other map rows than there were.
    public static IReadOnlyList<string> Notice(IEnumerable<string> xBlocks, string navmeshFolder, string inputFolder, Func<string, bool> isCurrent, bool mapsChanged) {
        List<string> built = xBlocks.Where(xBlock => System.IO.File.Exists(Path.Combine(navmeshFolder, $"{xBlock}.navmesh")))
            .Order(StringComparer.Ordinal).ToList();
        ILookup<bool, string> noted = built.ToLookup(xBlock => System.IO.File.Exists(Path.Combine(inputFolder, $"{xBlock}-input")));
        List<string> old = noted[true].AsParallel().AsOrdered().Where(xBlock => !isCurrent(xBlock)).ToList();

        var lines = new List<string>();
        if (old.Count > 0) {
            lines.Add($"Warning: the navmesh of {old.Count} maps was built from other data than the map has now: {string.Join(' ', old.Take(NamesShown))}"
                      + (old.Count > NamesShown ? $" and {old.Count - NamesShown} more" : string.Empty)
                      + ". Npcs walk there as in the old map until you run the ingest with --run-navmesh.");
        }
        int unknown = noted[false].Count();
        if (mapsChanged && unknown > 0) {
            lines.Add($"The map data is not the same as before, and {unknown} navmeshes have no note of what they were built from (the ones that come with the server have none)."
                      + " If you changed what stands in a map, run the ingest with --run-navmesh; the first time it builds each of these again.");
        }
        return lines;
    }

    public static IReadOnlyList<string> Notice(IEnumerable<string> xBlocks, Func<string, bool> isCurrent, bool mapsChanged) =>
        Notice(xBlocks, Paths.NAVMESH_DIR, Paths.NAVMESH_INPUT_DIR, isCurrent, mapsChanged);
}
