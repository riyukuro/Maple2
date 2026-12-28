using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Ingest;

// The items' names in the players' languages: what the ingest keeps of the packs and what a search finds. The names are
// made up.
public class ItemNameTableTests {
    private const string Hat = "\ubaa8\uc790"; // "hat" in Korean

    [TestCase("Red Hat", "red hat", true)]
    [TestCase("Red Hat", "REDHAT", true)]
    [TestCase("Red Hat", "d h", true)]
    [TestCase("RedHat", "red hat", true)]
    [TestCase("Red  Hat", " hat ", true)]
    [TestCase("Red Hat", "hats", false)]
    [TestCase("Red Hat", "hat red", false)]
    [TestCase("aab", "ab", true)]
    [TestCase("", "a", false)]
    [TestCase("", " ", true)]
    [TestCase("\ube68\uac04 " + Hat, Hat, true)]
    public void ANameHoldsTheText(string name, string text, bool holds) {
        Assert.That(ItemNameTable.Holds(name, text), Is.EqualTo(holds));
    }

    // A search asks every offer, so a text is stripped once: 30,000 spaces in it cost each name nothing.
    [Test]
    public void ALongTextIsComparedByItsLettersOnly() {
        string spaces = new(' ', 30_000);
        Assert.That(ItemNameTable.Letters($"{spaces}re\t{spaces}D hat\u3000"), Is.EqualTo("reDhat"));
        Assert.That(ItemNameTable.Letters(spaces), Is.Empty);
        Assert.That(ItemNameTable.Holds("Red Hat", ItemNameTable.Letters($"{spaces}re{spaces}D hat")), Is.True);
    }

    [Test]
    public void TheTableKeepsTheOtherNamesInTheirOrder() {
        ItemNameTable table = ItemNameTable.Of(
            new Dictionary<int, string> { [1] = "Red Hat", [2] = "Blue Hat", [4] = "" },
            [
                new Dictionary<int, string> { [1] = "red hat", [2] = "Hat, blue", [3] = "Green Hat", [4] = " " },
                new Dictionary<int, string> { [1] = Hat, [2] = "HAT, BLUE", [4] = Hat },
            ]);

        Assert.That(table.Names, Is.EquivalentTo(new Dictionary<int, string[]> { [1] = [Hat], [2] = ["Hat, blue"], [3] = ["Green Hat"], [4] = [Hat] }));
        Assert.That(ItemNameTable.Of(new Dictionary<int, string>(), []), Is.SameAs(ItemNameTable.Empty));
    }

    // An item the metadata's language does not name goes by the played client's name; the others keep theirs.
    [Test]
    public void AnItemWithoutANameTakesTheClients() {
        var table = new ItemNameTable(new Dictionary<int, string[]> { [1] = [Hat, "x"] });
        ItemMetadata item = TestGameSession.Metadata(1, EquipSlot.CP);

        Assert.Multiple(() => {
            Assert.That(table.Named(item with { Name = null }).Name, Is.EqualTo(Hat));
            Assert.That(table.Named(item with { Name = "" }).Name, Is.EqualTo(Hat));
            Assert.That(table.Named(item with { Name = "Hat" }).Name, Is.EqualTo("Hat"));
            Assert.That(table.Named(item with { Id = 2, Name = null }).Name, Is.Null);
            Assert.That(table.HasText(item with { Name = null }, "X"), Is.True);
            Assert.That(ItemNameTable.Empty.HasText(item with { Name = null }, "X"), Is.False);
        });
    }

    // The ingest's order: the played client's names, then the data pack's, each language in turn; a language the region's
    // players do not use is left out, and so are the names of the ingest's own language.
    [TestCase("KR", new[] { "P1", "K1" }, new[] { "K2" })]
    [TestCase("NA", new[] { "D1" }, null)]
    public void TheIngestReadsThePlayersLanguages(string locale, string[] first, string[]? second) {
        string root = Directory.CreateTempSubdirectory("ms2-item-name-test-").FullName;
        try {
            string Pack(string name, params (string Folder, (int Id, string Name)[] Items)[] files) {
                string dir = Path.Combine(root, name);
                foreach ((string folder, (int Id, string Name)[] items) in files) {
                    string file = Path.Combine(dir, "string", folder, "itemname.xml");
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    System.IO.File.WriteAllText(file, "<ms2>" + string.Concat(items.Select(item => $"<key id=\"{item.Id}\" name=\"{item.Name}\" class=\"\" />")) + "</ms2>");
                }
                string m2d = Path.Combine(root, $"{name}.m2d");
                PlayedClientOverlay.Create(PlayedClientOverlay.Files([dir]), m2d);
                return m2d;
            }
            string data = Pack("data", ("en", [(1, "E1"), (2, "E2")]), ("kr", [(1, "K1"), (2, "K2")]), ("de", [(1, "D1"), (2, "e 2")]), ("jp", [(1, "J1")]));
            string played = Pack("played", ("kr", [(1, "P1"), (2, "E2")]));
            using var dataReader = new M2dReader(data);
            using var playedReader = new M2dReader(played);
            var mapper = new TableMapper(dataReader, "en", playedReader, null, locale);
            MethodInfo parse = typeof(TableMapper).GetMethod("ParseItemNames", BindingFlags.NonPublic | BindingFlags.Instance)!;

            var table = (ItemNameTable) parse.Invoke(mapper, null)!;

            Assert.That(table.Names[1], Is.EqualTo(first));
            Assert.That(table.Names.GetValueOrDefault(2), Is.EqualTo(second));
        } finally {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void TheTableIsStoredAndReadBack() {
        Table table = new ItemNameTable(new Dictionary<int, string[]> { [1] = [Hat] });

        var read = (ItemNameTable) JsonSerializer.Deserialize<Table>(JsonSerializer.Serialize(table))!;

        Assert.That(read.Names[1], Is.EqualTo(new[] { Hat }));
    }
}
