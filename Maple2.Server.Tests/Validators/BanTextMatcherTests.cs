using System;
using System.Linq;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using NUnit.Framework;

namespace Maple2.Server.Tests.Validators;

// The client keeps a table per kind of banned word and each text field checks the tables its mask names
// (CBanTextChecker::CheckTextOption). The server used to merge the tables and match every word inside the text, so a
// whole-word table's "tit" refused "title", "little" and "petition".
public class BanTextMatcherTests {
    // One word per kind, none inside another.
    private static readonly BanWordMetadata[] OneOfEach = [
        new(1, "zzbanword", BanWordKind.BanWord),
        new(2, "zzwhole", BanWordKind.BanWordAll),
        new(3, "zzugc", BanWordKind.Ugc),
        new(4, "zzstart", BanWordKind.StartWith),
        new(5, "zzreserve", BanWordKind.ReserveWord),
        new(6, "zzidall", BanWordKind.ReserveIdAll),
        new(7, "zzidany", BanWordKind.ReserveIdAny),
    ];

    private static readonly BanTextMatcher Matcher = new(OneOfEach);

    private static readonly (string Name, BanTextChecks Mask)[] Masks = [
        ("Text", BanTextChecks.Text),
        ("CharacterName", BanTextChecks.CharacterName),
        ("PetName", BanTextChecks.PetName),
        ("Market", BanTextChecks.Market),
        ("MusicTitle", BanTextChecks.MusicTitle),
    ];

    // The client masks without the length bit: mail title and text and the other 0xd8 fields, a character name 0xdf,
    // a pet name 0x91, an item name and the market 0xf8, a music title 0xd1.
    [Test]
    public void MasksAreTheClientsMasks() {
        Assert.That((uint) BanTextChecks.Text, Is.EqualTo(0xd8u));
        Assert.That((uint) BanTextChecks.CharacterName, Is.EqualTo(0xdfu & ~1u));
        Assert.That((uint) BanTextChecks.PetName, Is.EqualTo(0x91u & ~1u));
        Assert.That((uint) BanTextChecks.Market, Is.EqualTo(0xf8u));
        Assert.That((uint) BanTextChecks.MusicTitle, Is.EqualTo(0xd1u & ~1u));
    }

    // Every kind against every mask: a word of a table refuses a text only under a mask that checks the table (a
    // reserved name only as the whole text).
    [TestCase("zzbanword", BanTextChecks.BanWord)]
    [TestCase("zzwhole", BanTextChecks.BanWordAll)]
    [TestCase("zzugc", BanTextChecks.UgcBanWord)]
    [TestCase("zzstart", BanTextChecks.StartWith)]
    [TestCase("zzreserve", BanTextChecks.ReserveWord)]
    [TestCase("zzidall", BanTextChecks.ReserveIdAll)]
    [TestCase("zzidany", BanTextChecks.ReserveIdAny)]
    public void AWordRefusesOnlyUnderTheMasksThatCheckItsTable(string word, BanTextChecks table) {
        foreach ((string name, BanTextChecks mask) in Masks) {
            Assert.That(Matcher.Find(word, mask) != null, Is.EqualTo(mask.HasFlag(table)), $"{word} under {name}");
            Assert.That(Matcher.Find($"a {word} b", mask) != null, Is.EqualTo(mask.HasFlag(table) && table != BanTextChecks.ReserveIdAll), $"{word} among words under {name}");
        }
    }

    [Test]
    public void ABanWordIsRefusedInsideAText_AWholeWordOnlyAsAWord() {
        Assert.That(Matcher.Find("xxzzbanwordxx", BanTextChecks.Text), Is.EqualTo("zzbanword"));
        Assert.That(Matcher.Find("a zzwhole b", BanTextChecks.Text), Is.EqualTo("zzwhole"));
        Assert.That(Matcher.Find("zzwhole b", BanTextChecks.Text), Is.EqualTo("zzwhole"));
        Assert.That(Matcher.Find("a zzwhole", BanTextChecks.Text), Is.EqualTo("zzwhole"));
        Assert.That(Matcher.Find("zzwhole", BanTextChecks.Text), Is.EqualTo("zzwhole"));
        Assert.That(Matcher.Find("zzwholes", BanTextChecks.Text), Is.Null);
        Assert.That(Matcher.Find("xzzwhole", BanTextChecks.Text), Is.Null);
        Assert.That(Matcher.Find("a zzwhole! b", BanTextChecks.Text), Is.Null);
        Assert.That(Matcher.Find("a zzwholee b", BanTextChecks.Text), Is.Null);
    }

    // Runs of spaces leave empty tokens; they hold no word, and a table kind with no words refuses nothing.
    [Test]
    public void SeveralSpacesAndEmptyTablesAreRead() {
        Assert.That(Matcher.Find("a  zzwhole", BanTextChecks.Text), Is.EqualTo("zzwhole"));
        Assert.That(Matcher.Find("a   zzstarting", BanTextChecks.Text), Is.EqualTo("zzstart"));
        Assert.That(Matcher.Find("  ", BanTextChecks.Text), Is.Null);
        var onlyBan = new BanTextMatcher([new BanWordMetadata(1, "zzbanword", BanWordKind.BanWord)]);
        Assert.That(onlyBan.Find("a  zzwhole zzstart", BanTextChecks.Text), Is.Null);
        Assert.That(onlyBan.Find("a zzbanword", BanTextChecks.Text), Is.EqualTo("zzbanword"));
    }

    [Test]
    public void AStartWordIsRefusedAtTheStartOfAWord() {
        Assert.That(Matcher.Find("zzstart", BanTextChecks.Text), Is.EqualTo("zzstart"));
        Assert.That(Matcher.Find("zzstarting", BanTextChecks.Text), Is.EqualTo("zzstart"));
        Assert.That(Matcher.Find("a zzstarting b", BanTextChecks.Text), Is.EqualTo("zzstart"));
        Assert.That(Matcher.Find("a xzzstart b", BanTextChecks.Text), Is.Null);
        Assert.That(Matcher.Find("azzstart", BanTextChecks.Text), Is.Null);
    }

    [Test]
    public void AReservedNameIsRefusedAsTheWholeName_AReservedPartInsideAny() {
        Assert.That(Matcher.Find("ZZIDALL", BanTextChecks.CharacterName), Is.EqualTo("zzidall"));
        Assert.That(Matcher.Find("zzidallx", BanTextChecks.CharacterName), Is.Null);
        Assert.That(Matcher.Find("xzzidany1", BanTextChecks.CharacterName), Is.EqualTo("zzidany"));
    }

    [Test]
    public void WordsMatchWithoutCase_AndTagsAreNotRead() {
        Assert.That(Matcher.Find("xZzBanWordx", BanTextChecks.Text), Is.EqualTo("zzbanword"));
        Assert.That(Matcher.Find("zzban<b>word", BanTextChecks.Text), Is.Null);
        Assert.That(Matcher.Find("hello <A zzbanword>x</A> world", BanTextChecks.Text), Is.Null);
        Assert.That(Matcher.Find("<b>zzbanword</b>", BanTextChecks.Text), Is.EqualTo("zzbanword"));
    }

    [Test]
    public void TheLongestWordAtTheFirstPlaceIsNamed() {
        var matcher = new BanTextMatcher([
            new BanWordMetadata(1, "bad", BanWordKind.BanWord),
            new BanWordMetadata(2, "badword", BanWordKind.BanWord),
            new BanWordMetadata(3, "word", BanWordKind.BanWord),
        ]);
        Assert.That(matcher.Find("awordbadword", BanTextChecks.Text), Is.EqualTo("word"));
        Assert.That(matcher.Find("badwording", BanTextChecks.Text), Is.EqualTo("badword"));
    }

    [Test]
    public void NoChecksOrNoTextRefuseNothing() {
        Assert.That(Matcher.Find("zzbanword", BanTextChecks.None), Is.Null);
        Assert.That(Matcher.Find("", BanTextChecks.Market), Is.Null);
    }

    // The ordinary words that held a short whole-word entry ("tit") inside them.
    [TestCase("title")]
    [TestCase("little")]
    [TestCase("petition")]
    [TestCase("a clean title")]
    [TestCase("Little Titles")]
    public void AWholeWordEntryDoesNotRefuseTheLongerWordsHoldingIt(string text) {
        var matcher = new BanTextMatcher([new BanWordMetadata(1, "tit", BanWordKind.BanWordAll)]);
        foreach ((string name, BanTextChecks mask) in Masks) {
            Assert.That(matcher.Find(text, mask), Is.Null, $"{text} under {name}");
        }
        Assert.That(matcher.Find("a tit b", BanTextChecks.Text), Is.EqualTo("tit"));
        Assert.That(matcher.Find("TIT", BanTextChecks.Text), Is.EqualTo("tit"));
    }

    // Entries read as the client's LoadWords reads them.
    [TestCase("word", "word")]
    [TestCase("word,replacement", "word")]
    [TestCase("a,b,c", null)]
    [TestCase("", null)]
    public void TheClientsEntryForms(string entry, string? word) {
        Assert.That(Maple2.File.Ingest.Mapper.BanWordMapper.Word(entry), Is.EqualTo(word));
    }

    [TestCase("string/en/banword.xml", BanWordKind.BanWord)]
    [TestCase("string/kr/banwordall.xml", BanWordKind.BanWordAll)]
    [TestCase("string/kr_latest/ugcbanword.xml", BanWordKind.Ugc)]
    [TestCase("string/jp/startwithword.xml", BanWordKind.StartWith)]
    [TestCase("string/cn/reserveword.xml", BanWordKind.ReserveWord)]
    [TestCase("string/de/reserveidall.xml", BanWordKind.ReserveIdAll)]
    [TestCase("string/pt/reserveidany.xml", BanWordKind.ReserveIdAny)]
    [TestCase("en/banword.xml", BanWordKind.BanWord)]
    public void TheTableFilesAreRead(string entry, BanWordKind kind) {
        Assert.That(Maple2.File.Ingest.Mapper.BanWordMapper.TableKind(entry, out BanWordKind read), Is.True);
        Assert.That(read, Is.EqualTo(kind));
    }

    [TestCase("string/en/banword.txt")]
    [TestCase("string/en/otherword.xml")]
    [TestCase("table/en/banword.xml")]
    [TestCase("banword.xml")]
    public void OtherFilesAreNotRead(string entry) {
        Assert.That(Maple2.File.Ingest.Mapper.BanWordMapper.TableKind(entry, out _), Is.False);
    }
}
