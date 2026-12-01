using System;
using System.Collections.Generic;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.File.Ingest.Utils;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Database;

// An item of a term (life termTag) lasts to that TermTag term's end: the client counts termTag as a period and its
// tooltip shows the term's end as the item's (astooltip.cpp:3137-3145). The item data's two such items are the
// played client's 30001526 ("202202_EventCoin") and 30001527 ("202203_EventCoin"); the term rows here are made up.
public class ItemTermExpiryTests {
    private const int Coin = 30001527;
    private const string Term = "202203_EventCoin";
    private const long Week = 7 * 24 * 3600;

    // The item data's row as the ingest gives it: the term's name and the end of the data's term of that name.
    private static ItemMetadata Metadata(string termTag, long termEnd, long duration = 0) =>
        TestGameSession.Metadata(Coin) with { Life = new ItemMetadataLife(duration, 0, TermTag: termTag, TermEnd: termEnd) };

    [Test]
    public void TermExpiry_IsTheTermsEndWhileAhead() {
        const long now = 1700000000;
        Assert.Multiple(() => {
            Assert.That(Item.TermExpiry(Term, now + 60, now), Is.EqualTo(now + 60));
            Assert.That(Item.TermExpiry(Term, now - 60, now), Is.EqualTo(0), "a term already ended");
            Assert.That(Item.TermExpiry(Term, 0, now), Is.EqualTo(0), "no term of that name");
            Assert.That(Item.TermExpiry("", now + 60, now), Is.EqualTo(0), "no termTag");
        });
    }

    // The client's order: usePeriod, the fixed date and the calendar come before the term.
    [Test]
    public void MadeExpiry_TakesTheTermLast() {
        const long now = 1700000000;
        Assert.Multiple(() => {
            Assert.That(Item.MadeExpiry(new ItemMetadataLife(0, 0, TermTag: Term, TermEnd: now + 60), now), Is.EqualTo(now + 60));
            Assert.That(Item.MadeExpiry(new ItemMetadataLife(Week, 0, TermTag: Term, TermEnd: now + 60), now), Is.EqualTo(now + Week));
            Assert.That(Item.MadeExpiry(new ItemMetadataLife(0, now + 10, TermTag: Term, TermEnd: now + 60), now), Is.EqualTo(now + 10));
            Assert.That(Item.MadeExpiry(new ItemMetadataLife(0, 0, 2, 1, Term, now + 60), now, TimeZoneInfo.Utc),
                Is.EqualTo(Item.CalendarExpiry(2, 1, now, TimeZoneInfo.Utc)));
        });
    }

    // The item as every path makes it new: the constructor gives it its expiry (ItemCreationPathTests walks the paths).
    [Test]
    public void MadeItemOfARunningTerm_ExpiresAtTheTermsEnd() {
        long end = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        Assert.Multiple(() => {
            Assert.That(new Item(Metadata(Term, end)).ExpiryTime, Is.EqualTo(end));
            Assert.That(new Item(Metadata(Term, end), 4, 10).ExpiryTime, Is.EqualTo(end));
        });
    }

    [Test]
    public void MadeItemOfAnEndedOrMissingTerm_HasNoExpiry() {
        Assert.Multiple(() => {
            Assert.That(new Item(Metadata(Term, 2000)).ExpiryTime, Is.EqualTo(0), "a term already ended");
            Assert.That(new Item(Metadata(Term, 0)).ExpiryTime, Is.EqualTo(0), "no term of that name");
        });
    }

    [Test]
    public void MadeItemWithAUsePeriod_KeepsIt() {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Item item = new Item(Metadata(Term, now + 3600, Week));
        Assert.That(item.ExpiryTime, Is.InRange(now + Week, now + Week + 60));
    }

    // The ingest's lookup of a term's end (ItemMetadataLife.TermEnd): the exact name, as the client's term map keys it.
    [Test]
    public void TermEnd_IsTheTermOfThatExactName() {
        var terms = new TermTagTable(new Dictionary<int, TermTagTable.Entry> {
            [198] = new(198, "202202_EventCoin", 1000, 5000),
            [200] = new(200, Term, 1000, 6000),
        });
        Assert.Multiple(() => {
            Assert.That(ItemTermTags.End(terms, Term), Is.EqualTo(6000));
            Assert.That(ItemTermTags.End(terms, Term.ToLowerInvariant()), Is.EqualTo(0));
            Assert.That(ItemTermTags.End(terms, "203001_None"), Is.EqualTo(0));
            Assert.That(ItemTermTags.End(terms, ""), Is.EqualTo(0));
        });
    }
}
