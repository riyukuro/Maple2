using System.Numerics;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Game.Util;

// Where a player opened an npc's talk or window: they stood within its talk reach (NpcTalkHandler.HandleTalk). The client
// ends the talk itself once it is out of that reach (UITalkManager::EndTalkIfNpcGone, uitalkcinematic.cpp:1612), so a
// request of the talk or the window from well beyond it is not an honest client's.
public sealed class NpcPlace(FieldPlayer player, FieldNpc npc, int talkableDistance) {
    // Beyond the talk reach and its slack: what a player pushed away or a slow line may add, six blocks.
    public const float Margin = 900f;

    private readonly Vector3 start = npc.Position;
    private readonly int serverMoves = player.ServerMoves;

    // Whether the player walked away: out of reach of the npc and of the place it stood at when the player opened it
    // (another player's close lets the npc walk on). Not when the server moved the player since then: a talk's own
    // function or a trigger does that, and the talk goes on.
    public bool Left(FieldPlayer current) {
        return ReferenceEquals(current, player) && current.ServerMoves == serverMoves
            && !npc.InTalkRange(current.Position, talkableDistance, Margin)
            && !npc.InTalkRangeOf(start, current.Position, talkableDistance, Margin);
    }

    public string Describe(FieldPlayer current) {
        return $"npc {npc.Value.Id} at {npc.Position} (at the start {start}), player at {current.Position}";
    }
}
