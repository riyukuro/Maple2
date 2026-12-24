namespace Maple2.File.Ingest.Helpers;

// The server data this fork is built and tested with (FORK.md, "Data and ingest").
public static class DataPack {
    public const string Url = "https://github.com/MS2Community/MapleStory2-XML/releases/tag/v1.3.2";

    public const string Hint = "Download Server.m2d, Server.m2h, Xml.m2d and Xml.m2h from " + Url +
                               " and put all four into MS2_DATA_FOLDER. Take that tag, not releases/latest: the latest release has no Server.m2d.";

    // The four files of that release.
    public static readonly string[] Files = ["Server.m2d", "Server.m2h", "Xml.m2d", "Xml.m2h"];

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
