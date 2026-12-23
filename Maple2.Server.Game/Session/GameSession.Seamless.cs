using System.Numerics;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Session;

// The channel change without a loading screen (SeamlessChannelRules).
public sealed partial class GameSession {
    private sealed record SeamlessAsk(short Channel, int MapId);

    // Written on the receive thread, taken by the Channel request behind it on the field thread.
    private SeamlessAsk? seamlessAsk;
    // When the character entered its field (EnterField); 0: not in one yet.
    private long fieldEnteredAt;

    internal void AskSeamless(short channel, int mapId) => Interlocked.Exchange(ref seamlessAsk, new SeamlessAsk(channel, mapId));

    // The map the client keeps when it asked for this very channel, else 0. An ask is good for one request.
    internal int TakeSeamlessAsk(short channel) {
        return Interlocked.Exchange(ref seamlessAsk, null) is { } ask && ask.Channel == channel ? ask.MapId : 0;
    }

    // Read after the save: a character that died while it ran has left the state the client keeps its field in.
    internal bool KeepsField(int askedMapId, long now) {
        return askedMapId != 0 && !Player.IsDead && fieldEnteredAt != 0 && Extensions.Has(ServerExtension.SeamlessChannel)
               && SeamlessChannelRules.Leaves(askedMapId, Field, Player.Position, now - fieldEnteredAt);
    }

    // The entry's RequestFieldEnter, after the word that the client keeps its field when the character stands where
    // the server it came from had it. kept: the map and the spot of a channel change that keeps the field.
    internal void SendFieldEnter((int MapId, Vector3 Position)? kept) {
        if (kept is { } stays && Extensions.Has(ServerExtension.SeamlessChannel)
            && SeamlessChannelRules.Arrives(stays.MapId, stays.Position, Field, Player.Position)) {
            Send(ExtensionPacket.SeamlessChannel(stays.MapId));
        }
        Send(FieldEnterPacket.Request(Player));
    }
}
