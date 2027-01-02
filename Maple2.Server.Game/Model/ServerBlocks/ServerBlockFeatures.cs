using System.Collections.Immutable;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;
using Serilog;

namespace Maple2.Server.Game.Model.ServerBlocks;

// The features of this server that use the blocks (ServerBlockManager). Without one the extension is not offered, and
// nobody is sent a byte more.
public static class ServerBlockFeatures {
    private static ImmutableArray<Action<GameSession, ServerBlockManager>> features = [];

    public static bool Any => features.Length > 0;

    // At the start of the server, before players come. start runs for each player whose client knows the blocks, while
    // the character is loaded and the field is not entered yet: words sent there are in time for the field.
    public static void Register(Action<GameSession, ServerBlockManager> start) => ImmutableInterlocked.Update(ref features, all => all.Add(start));

    internal static void Unregister(Action<GameSession, ServerBlockManager> start) => ImmutableInterlocked.Update(ref features, all => all.Remove(start));

    // A feature that fails is left out for this player; it does not keep the player out.
    internal static void Start(GameSession session, ServerBlockManager blocks) {
        foreach (Action<GameSession, ServerBlockManager> start in features) {
            try {
                start(session, blocks);
            } catch (Exception ex) {
                Log.Logger.Error(ex, "Server blocks: {Feature} did not start", start.Method.DeclaringType?.Name);
            }
        }
    }
}
