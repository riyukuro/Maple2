namespace Maple2.Database.Model;

// A row that holds one cube on a cell of its plot or layout.
internal interface ICubeRow {
    long Id { get; set; }
    sbyte X { get; }
    sbyte Y { get; }
    sbyte Z { get; }
}
