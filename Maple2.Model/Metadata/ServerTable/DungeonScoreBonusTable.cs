namespace Maple2.Model.Metadata;

// table/Server/DungeonScoreBonus.xml: <scoreBonus bonusId requireScore itemId count/>, what a dungeon room's clear adds
// for the score its board reached (dungeonroom.xml scoreBonusId). Entries: bonus id -> its steps, lowest score first.
public record DungeonScoreBonusTable(IReadOnlyDictionary<int, DungeonScoreBonusTable.Step[]> Entries) : ServerTable {
    // ItemId 0: mesos.
    public record Step(int RequireScore, int ItemId, int Count);
}
