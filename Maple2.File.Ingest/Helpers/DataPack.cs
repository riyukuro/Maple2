using Maple2.File.IO;
using Maple2.Tools;

namespace Maple2.File.Ingest.Helpers;

// The server data this fork is built and tested with (FORK.md, "Data and ingest").
public static class DataPack {
    public const string Url = "https://github.com/MS2Community/MapleStory2-XML/releases/tag/v1.3.2";

    // The setting a server owner knows: the docker files give the container another one.
    private const string Folder = "MS2_DATA_FOLDER (with docker: MS2_DOCKER_DATA_FOLDER)";

    public const string Hint = "Download Server.m2d, Server.m2h, Xml.m2d and Xml.m2h from " + Url +
                               " and put all four into the folder of " + Folder + ". Take that tag, not releases/latest: the latest release has no Server.m2d.";

    // The four files of that release.
    public static readonly string[] Files = ["Server.m2d", "Server.m2h", "Xml.m2d", "Xml.m2h"];

    // Folders the pack's Xml.m2d has and a Korean client's own has not: that one keeps the same things in itemdata,
    // npcdata and skilldata, in a layout the ingest does not read (its effects have no beginCondition either).
    private static readonly string[] XmlFolders = ["item/", "npc/", "skill/"];

    // Why the Xml.m2d of MS2_DATA_FOLDER cannot be ingested, by the names of its entries; null when it can.
    public static string? XmlProblem(IEnumerable<string> entries, string path) => XmlProblem(entries, path, ClientVersion.IsGms2);

    internal static string? XmlProblem(IEnumerable<string> entries, string path, bool global) {
        var missing = new List<string>(XmlFolders);
        foreach (string entry in entries) {
            missing.RemoveAll(folder => entry.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
            if (missing.Count == 0) {
                return null;
            }
        }
        if (global) {
            return $"{path} is not the global client's Xml.m2d (it has no {string.Join(", ", missing)} entries; a Korean client's has none), and CLIENT_VERSION is {ClientVersion.GMS2}. " +
                   "The folder of " + Folder + " needs the global client's own Xml.m2d and Xml.m2h, and Server.m2d and Server.m2h of the data pack, from " + Url + ".";
        }
        return $"{path} is not the data pack's Xml.m2d but a client's own (it has no {string.Join(", ", missing)} entries). " +
               "The folder of " + Folder + " needs all four files of the data pack: Xml.m2d, Xml.m2h, Server.m2d and Server.m2h, from " + Url +
               ". The client's own Xml.m2d (with its Xml.m2h beside it) belongs in another folder, and MS2_PLAYED_CLIENT_XML names it there.";
    }

    // Opened and closed again: Windows refuses a second open of a pack.
    public static string? XmlProblem(string path) {
        string header = System.IO.Path.ChangeExtension(path, ".m2h");
        if (!System.IO.File.Exists(header)) {
            return $"There is no file at path: {header}. " + Hint;
        }
        using var reader = new M2dReader(path);
        return XmlProblem(reader.Files.Select(file => file.Name), path);
    }

    // Why the played client's Xml.m2d is not a global client's, which CLIENT_VERSION=12 needs; null when it is one. Only a
    // Korean client's has tables of the region KR.
    public static string? KoreanClientProblem(IEnumerable<string> entries, string path) =>
        PackTables.RegionFolders(entries).Contains("KR")
            ? $"CLIENT_VERSION is {ClientVersion.GMS2} (the global client), but {path} is a Korean client's Xml.m2d. Name the global client's in MS2_PLAYED_CLIENT_XML, or leave that setting out: unset, the one in the folder of {Folder} is read."
            : null;

    public static string? KoreanClientProblem(string path) {
        using var reader = new M2dReader(path);
        return KoreanClientProblem(reader.Files.Select(file => file.Name), path);
    }

    // The packs read from the client's own Data folder, each with its .m2h: the xblocks, and the models by name prefix.
    public const string Exported = "Resource/Exported.m2d";

    public static readonly (string Prefix, string Pack)[] Models = [
        ("/library/", "Resource/Library.m2d"),
        ("/model/map/", "Resource/Model/Map.m2d"),
        ("/model/effect/", "Resource/Model/Effect.m2d"),
        ("/model/camera/", "Resource/Model/Camera.m2d"),
        ("/model/tool/", "Resource/Model/Tool.m2d"),
        ("/model/item/", "Resource/Model/Item.m2d"),
        ("/model/npc/", "Resource/Model/Npc.m2d"),
        ("/model/path/", "Resource/Model/Path.m2d"),
        ("/model/character/", "Resource/Model/Character.m2d"),
        ("/model/textures/", "Resource/Model/Textures.m2d"),
    ];

    // Every file the ingest reads under MS2_DATA_FOLDER (setup.ps1 copies the same list; SetupScriptTests compares them).
    public static IEnumerable<string> AllFiles() =>
        Files.Concat(Models.Select(model => model.Pack).Prepend(Exported).SelectMany(pack => new[] { pack, Path.ChangeExtension(pack, ".m2h") }));
}
