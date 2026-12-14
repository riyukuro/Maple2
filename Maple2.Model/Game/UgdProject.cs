namespace Maple2.Model.Game;

// A cube of a design lab project: a housing cube item at a room cell, turned 0-3 quarter turns (0, 90, 180, 270).
public readonly record struct UgdCube(int ItemId, sbyte X, sbyte Y, sbyte Z, byte Turns) {
    public float Rotation => Turns * 90f;
}

// A design lab project an account keeps (UgdProjectRules): the cubes its owner placed by hand and the script the room
// runs on Start. A listed project (GameStorage ListUgdProjects) carries its counts only: Script is empty and Cubes is
// empty, CubeCount and ScriptBytes say what it holds.
public class UgdProject {
    public long Id { get; init; }
    public long AccountId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Script { get; init; } = string.Empty;
    public IReadOnlyList<UgdCube> Cubes { get; init; } = [];
    public int CubeCount { get; init; }
    public int ScriptBytes { get; init; }
    // 1 when created, one more on each save.
    public int Version { get; init; }
    public DateTime CreationTime { get; init; }
    public DateTime LastModified { get; init; }
}
