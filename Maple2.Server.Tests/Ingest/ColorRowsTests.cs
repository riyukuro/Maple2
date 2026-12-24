using System.Collections.Generic;
using System.Linq;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Parser.Xml.Table;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

public class ColorRowsTests {
    // Of two rows with one number the client keeps the last (CColorPaletteInfo::AddColor); the ingest stopped at them.
    [Test]
    public void ADoubledNumber_KeepsTheLastRow() {
        var palette = new ColorPalette {
            color = [
                new ColorPalette.Color { colorSN = 1, ch0 = System.Drawing.Color.FromArgb(255, 1, 2, 3) },
                new ColorPalette.Color { colorSN = 1, ch0 = System.Drawing.Color.FromArgb(255, 4, 5, 6) },
            ],
        };

        Dictionary<int, ColorPaletteTable.Entry> rows = TableMapper.ColorRows(palette);

        Assert.That(rows.Keys, Is.EqualTo(new[] { 1 }));
        Assert.That(rows.Values.Single().Primary, Is.EqualTo(new Maple2.Model.Common.Color(6, 5, 4, 255)));
    }
}
