namespace Maple2.Server.Game.Util;

// Moves on a server with an instanced-content Game server (INSTANCED_CONTENT or --instanced), the one the World
// sends homes and dungeon rooms to. The player comes in from a channel of the list and goes back to it. A server
// without such a Game server (onInstancedGame false everywhere) moves as before: these rules change nothing there.
public static class InstancedGameRules {
    // A field change on the instanced Game server (a portal, a warp, a return or a revive in a home) to a map that is
    // no instance field is not opened there: the player goes back to a channel of the list (GameSession.Migrate).
    // Dungeon room fields are moved between by the dungeon's own lobby (PrepareFieldInternal). An arrival (no field
    // yet: the World sent the player here) or a move into a room is opened here: the World chose this server for it.
    public static bool FieldChangeMigrates(bool onInstancedGame, bool arrival, bool instanceField, int roomId) {
        return onInstancedGame && !arrival && !instanceField && roomId == 0;
    }

    // The channel a move to a map that is no instance field asks the World for. From the instanced Game server: the
    // channel the player came from (ReturnChannel), not exact, so that a channel that is not active gives the first
    // active one. Anywhere else, or with no channel recorded: none, the World picks as before.
    public static int? ReturnChannelRequest(bool onInstancedGame, bool targetInstanced, short returnChannel) {
        return onInstancedGame && !targetInstanced && returnChannel > 0 ? returnChannel : null;
    }

    // The ReturnChannel a move into an instance field (a home, a dungeon room) records: the channel the player is on.
    // On the instanced Game server (a dungeon entered from a home) it keeps the one recorded on the way in: the
    // instanced channel is no channel to go back to.
    public static short ReturnChannelOnEntry(bool onInstancedGame, short channel, short returnChannel) {
        return onInstancedGame ? returnChannel : channel;
    }

    // The channel a line for one channel (the home OX quiz promote) goes to when sent from here. On the instanced Game
    // server the sessions here are no channel's: the line goes to the channel the sender came from (ReturnChannel),
    // through the World. Anywhere else, or with no channel recorded: none, the line goes to this server's sessions.
    public static short? ChannelLineTarget(bool onInstancedGame, short returnChannel) {
        return onInstancedGame && returnChannel > 0 ? returnChannel : null;
    }
}
