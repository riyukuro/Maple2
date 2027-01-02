using System.Collections.Immutable;

namespace Maple2.Server.Game.Model.ServerBlocks;

// A value a place hands over with each press: a whole number in a range, or a text of at most Most characters (Least and
// Most are then its length).
public readonly record struct ServerBlockHands(string Name, bool Text, long Least, long Most);

// A place in a window of the game that a server can fill, as the client's contract has it: what a press there brings.
// The numbers and choices of the filling itself come on top.
public sealed record ServerBlockPlace(string Name, int Version, ImmutableArray<ServerBlockHands> Hands) {
    // The HUD, and every place this server can fill. A place the client names and this table does not is not used.
    public static readonly ImmutableArray<ServerBlockPlace> All = [];
}

// A press the player can have meant: of a button that is there and on in what the player sees, with each value in its range.
public sealed record ServerBlockPress(ServerBlockPanel Panel, string Part, string Row, string Button,
                                      IReadOnlyDictionary<string, long> Numbers, IReadOnlyDictionary<string, string> Texts);
