using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;

namespace Maple2.Server.Tests.World;

// The party finder listing on the World side: one per party, and it goes with the party a channel loads.
public class PartySearchListingTests {
    private PartySearchLookup lookup = null!;

    [SetUp]
    public void SetUp() {
        lookup = new PartySearchLookup(new ChannelClientLookup());
    }

    [TearDown]
    public void TearDown() {
        lookup.Dispose();
    }

    // The client's cancel (PartySearch 1) names no listing, so a second listing for the same party would stay in
    // everyone's list after the cancel removed the other one.
    [Test]
    public void ASecondListingForAPartyIsRefused() {
        var party = new Party(5, 10, 20, "leader");

        Assert.That(lookup.Create(party, "first", false, 10, out long first), Is.EqualTo(PartySearchError.none));
        Assert.That(lookup.Create(party, "second", false, 10, out long second),
            Is.EqualTo(PartySearchError.s_partysearch_err_server_already_register));

        Assert.That(second, Is.EqualTo(0));
        Assert.That(party.Search!.Id, Is.EqualTo(first));
        Assert.That(lookup.TryGetByPartyId(5, out PartySearchManager? listing), Is.True);
        Assert.That(listing!.PartySearch.Name, Is.EqualTo("first"));

        Assert.That(lookup.Remove(first), Is.EqualTo(PartySearchError.none));
        Assert.That(lookup.TryGetByPartyId(5, out _), Is.False, "the cancel leaves no listing behind");
        Assert.That(party.Search, Is.Null);
    }

    // A page whose offset passes what an int holds is an empty one, not the first page.
    [Test]
    public void APageFarOut_IsEmpty() {
        var party = new Party(5, 10, 20, "leader");
        Assert.That(lookup.Create(party, "first", false, 10, out _), Is.EqualTo(PartySearchError.none));
        Assert.Multiple(() => {
            Assert.That(lookup.FetchEntries(PartySearchSort.Newest, "", 1), Has.Count.EqualTo(1));
            Assert.That(lookup.FetchEntries(PartySearchSort.Newest, "", 0), Has.Count.EqualTo(1));
            Assert.That(lookup.FetchEntries(PartySearchSort.Newest, "", 2), Is.Empty);
            Assert.That(lookup.FetchEntries(PartySearchSort.Newest, "", int.MaxValue), Is.Empty);
        });
    }

    private long List(int partyId, long created = 1000) {
        var party = new Party(partyId, partyId + 10, partyId + 20, "leader" + partyId);
        Assert.That(lookup.Create(party, "come", false, 10, out long id), Is.EqualTo(PartySearchError.none));
        party.Search!.CreationTime = created;
        party.Search.MemberCount = 1;
        return id;
    }

    private long[] Page(PartySearchSort sort, int page, params long[] shown) =>
        lookup.FetchEntries(sort, "", page, shown).Select(entry => entry.Id).ToArray();

    // Listings equal in the sort (of one second, or of one size) stand in the order they were made, newest first under
    // "newest": the table they come from has no order, so pages of equal listings overlapped.
    [TestCase(PartySearchSort.Newest, false)]
    [TestCase(PartySearchSort.Oldest, true)]
    [TestCase(PartySearchSort.LeastMembers, true)]
    [TestCase(PartySearchSort.MostMembers, true)]
    public void EqualListings_KeepTheirOrder(PartySearchSort sort, bool ascending) {
        long[] ids = Enumerable.Range(1, 60).Select(i => List(i)).ToArray();
        // Rows taken out and put in again change the table's own order.
        foreach (long id in ids.Where(id => id % 3 == 0)) {
            Assert.That(lookup.Remove(id), Is.EqualTo(PartySearchError.none));
        }
        ids = ids.Where(id => id % 3 != 0).Concat(Enumerable.Range(100, 40).Select(i => List(i))).ToArray();

        long[] all = Enumerable.Range(1, 7).SelectMany(page => Page(sort, page)).ToArray();

        Assert.That(all, Is.EqualTo(ascending ? ids.OrderBy(id => id) : ids.OrderByDescending(id => id)));
    }

    // Between two pages the first page's listing goes and a new one comes: the second page goes on after what was shown.
    [Test]
    public void TheNextPage_GoesOnAfterTheShownListings() {
        long[] ids = Enumerable.Range(1, 30).Select(i => List(i, 1000 + i)).ToArray();
        long[] first = Page(PartySearchSort.Newest, 1);
        Assert.That(first, Is.EqualTo(ids.Reverse().Take(12)));

        long newer = List(50, 5000);
        long second = List(51, 5001);
        Assert.That(Page(PartySearchSort.Newest, 2, first), Is.EqualTo(new[] { second, newer }.Concat(ids.Reverse().Skip(12).Take(10))));

        Assert.That(lookup.Remove(first[0]), Is.EqualTo(PartySearchError.none));
        Assert.That(lookup.Remove(first[1]), Is.EqualTo(PartySearchError.none));
        Assert.That(lookup.Remove(newer), Is.EqualTo(PartySearchError.none));
        Assert.That(lookup.Remove(second), Is.EqualTo(PartySearchError.none));
        Assert.That(Page(PartySearchSort.Newest, 2, first), Is.EqualTo(ids.Reverse().Skip(12).Take(12)));
        // A first page is a new search.
        Assert.That(Page(PartySearchSort.Newest, 1, first), Is.EqualTo(ids.Reverse().Skip(2).Take(12)));
    }

    [Test]
    public void APartyListsAgainAfterItsCancel() {
        var party = new Party(5, 10, 20, "leader");
        Assert.That(lookup.Create(party, "first", false, 10, out long first), Is.EqualTo(PartySearchError.none));
        Assert.That(lookup.Remove(first), Is.EqualTo(PartySearchError.none));

        Assert.That(lookup.Create(party, "again", true, 4, out long again), Is.EqualTo(PartySearchError.none));
        Assert.That(again, Is.Not.EqualTo(first));
    }

    // A member's session made again (map change through migration, channel change, relog) loads the party from
    // World's PartyInfo; the listing must be in it, or the owner's client forgets it.
    [Test]
    public void ThePartyInfoCarriesTheListing() {
        var party = new Party(5, 10, 20, "leader");
        party.Members.TryAdd(20, new PartyMember {
            PartyId = 5,
            Info = new PlayerInfo(new CharacterInfo(10, 20, "leader", "", "", Gender.Male, Job.Newbie, 60), "", new AchievementInfo(), []),
            JoinTime = 1,
        });
        Assert.That(lookup.Create(party, "come", false, 10, out long listingId), Is.EqualTo(PartySearchError.none));

        PartyInfo info = WorldService.PartyInfoOf(party, 0);

        Assert.That(info.PartySearch, Is.Not.Null);
        Assert.That(info.PartySearch.Id, Is.EqualTo(listingId));
        Assert.That(info.PartySearch.Name, Is.EqualTo("come"));
        Assert.That(info.PartySearch.Size, Is.EqualTo(10));
        Assert.That(info.PartySearch.MemberCount, Is.EqualTo(1));
        Assert.That(info.PartySearch.LeaderCharacterId, Is.EqualTo(20));

        Assert.That(lookup.Remove(listingId), Is.EqualTo(PartySearchError.none));
        Assert.That(WorldService.PartyInfoOf(party, 0).PartySearch, Is.Null);
    }
}
