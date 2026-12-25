namespace Maple2.Server.Game.Util;

// What a player reads who picked a character this server cannot let in, for the reasons the client has no text for
// (its box would say "An unknown error" and a code).
public static class EntryNotices {
    public static string NoField(int mapId) {
        return $"This server cannot open the map of your character ({mapId}), nor a town to return to. " +
               "Please tell the owner of the server: its log names the reason.";
    }

    public static string NotInClient(int mapId) {
        return $"Your character is on a map this client does not have ({mapId}), and there is no town to return to. " +
               "Please tell the owner of the server: its log names the reason.";
    }
}
