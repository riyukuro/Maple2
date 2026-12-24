using Maple2.File.Parser.MapXBlock;

namespace Maple2.File.Ingest.Helpers;

// The xblock parser gives a map without entities when it cannot read the map's file, and says so only through OnError. Not
// listened to, that map got into the database without npcs, portals and collision, and the ingest ended with "Done!".
public static class XBlockErrors {
    private const string Unreadable = "Failed to deserialize xblock";

    public static XBlockParser StopWhenUnreadable(this XBlockParser parser) {
        parser.OnError += Check;
        return parser;
    }

    // The parser also reports unknown properties and models here; those are the same on every run and lose no map.
    internal static void Check(string message) {
        if (message.StartsWith(Unreadable, StringComparison.Ordinal)) {
            throw new InvalidDataException($"{message}. The map would have no npcs, portals and collision, so nothing of this table was written. Run the ingest again; when it stops at the same map, that Exported.m2d is damaged.");
        }
    }
}
