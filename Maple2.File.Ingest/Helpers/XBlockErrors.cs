using Maple2.File.Parser.MapXBlock;

namespace Maple2.File.Ingest.Helpers;

// The xblock parser gives a map without entities when it cannot read the map's file, and says so only through OnError. Not
// listened to, that map got into the database without npcs, portals and collision, and the ingest ended with "Done!".
// MS2_SKIP_BROKEN_MAPS=<xblock names>: the maps an operator does without, so the ingest goes on past them.
public static class XBlockErrors {
    public const string Option = "MS2_SKIP_BROKEN_MAPS";
    private const string Unreadable = "Failed to deserialize xblock";

    // The xblock names of the option, comma separated; with or without the folder and the ending the message shows them with.
    public static IReadOnlySet<string> Names(string? value) => (value ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(Path.GetFileNameWithoutExtension).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static XBlockParser StopWhenUnreadable(this XBlockParser parser, IReadOnlySet<string> skipped) {
        parser.OnError += message => Check(message, skipped);
        return parser;
    }

    // The parser also reports unknown properties and models here; those are the same on every run and lose no map.
    internal static void Check(string message, IReadOnlySet<string> skipped) {
        if (!message.StartsWith(Unreadable, StringComparison.Ordinal)) {
            return;
        }
        string[] quoted = message.Split('\'');
        string name = quoted.Length > 2 ? Path.GetFileNameWithoutExtension(quoted[1]) : string.Empty;
        if (skipped.Contains(name)) {
            Console.WriteLine($"Warning: {name} cannot be read and is in {Option}: it has no npcs, portals and collision.");
            return;
        }
        throw new InvalidDataException($"{message}. The map would have no npcs, portals and collision, so nothing of this table was written. Run the ingest again; when it stops at the same map, that Exported.m2d is damaged. " +
                                       $"To go on without the map, set {Option}={name} (more names after a comma).");
    }
}
