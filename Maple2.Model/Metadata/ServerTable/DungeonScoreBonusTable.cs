namespace Maple2.Model.Metadata;

// table/Server/DungeonScoreBonus.xml: <scoreBonus bonusId requireScore itemId count/>, what a dungeon room's clear adds
// for the score its board reached (dungeonroom.xml scoreBonusId). Entries: bonus id -> its steps, lowest score first.
public record DungeonScoreBonusTable(IReadOnlyDictionary<int, DungeonScoreBonusTable.Step[]> Entries) : ServerTable {
    // What a database without the row gives (ingested before the table was read): no room has a bonus.
    public static readonly DungeonScoreBonusTable Empty = new(new Dictionary<int, Step[]>());

    // ItemId 0 is read as mesos: inferred, the client only loads a room's bonus id (dungeonroom.cpp:390).
    public record Step(int RequireScore, int ItemId, int Count);
}
