using Maple2.Model.Common;

namespace Maple2.Model.Metadata;

public record ColorPaletteTable(IReadOnlyDictionary<int, IReadOnlyDictionary<int, ColorPaletteTable.Entry>> Entries) : Table {
    // The rows are the ones the played client shows, so a color can be compared with them (LookRules). False for a table
    // ingested before this field existed and for one of a data pack that is not the client's.
    public bool ClientRows { get; init; }

    public record Entry(Color Primary,
                        Color Secondary,
                        Color Tertiary,
                        int AchieveId,
                        int AchieveGrade) {
        // The colors a face takes instead of Primary and Tertiary (ch0_eye and ch2_eye, of the trophy palette's rows).
        public Color? EyePrimary { get; init; }
        public Color? EyeTertiary { get; init; }
    }
}
