using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;

namespace Maple2.Server.Tests.World;

// The World side of the dungeon matchmaker (r60): PartyLookup with no channel, its room calls recorded.
public class PartyLookupTests {
    private sealed class TestPartyLookup : PartyLookup {
        public int RoomId = 9000;
        public Action? WhileMakingRoom;
        public bool Throw;
        public bool Async;
        public readonly HashSet<int> FailMoveFrom = [];
        public bool FailSoloJoin;
        public readonly List<int> Made = [];
        public readonly List<FieldRequest> Requests = [];
        public readonly List<int> Destroyed = [];
        public DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public readonly List<(DungeonRecruit Recruit, List<long> Targets)> Notices = [];

        public TestPartyLookup(PartySearchLookup partySearch) : base(new ChannelClientLookup(), null!, partySearch, null!) {
            DungeonRecruits = new DungeonRecruitBoard(() => Now);
        }

        protected override void SendDungeonRecruit(PartyManager manager, DungeonRecruit recruit, List<PlayerInfo> targets) =>
            Notices.Add((recruit, targets.Select(target => target.CharacterId).ToList()));

        protected override int CreateMatchedRoom(FieldRequest request) {
            Made.Add(request.CreateDungeon.PartyId);
            Requests.Add(request);
            WhileMakingRoom?.Invoke();
            if (Throw) {
                throw new InvalidOperationException("room");
            }
            return RoomId;
        }

        protected override void DestroyMatchedRoom(int lobbyRoomId) => Destroyed.Add(lobbyRoomId);

        public readonly List<(long Leader, string Joiner)> JoinRequests = [];
        protected override void SendJoinRequest(PartyManager manager, PlayerInfo leader, string joinerName) =>
            JoinRequests.Add((leader.CharacterId, joinerName));

        public override PartyError MoveMembers(PartyManager from, PartyManager to) =>
            FailMoveFrom.Contains(from.Party.Id) ? PartyError.s_party_err_full_limit_player : base.MoveMembers(from, to);

        protected override PartyError JoinSolo(PartyManager target, PlayerInfo info) =>
            FailSoloJoin ? PartyError.s_party_err_full_limit_player : base.JoinSolo(target, info);

        public readonly List<Action> VoteTimers = [];
        protected internal override void AfterVoteTime(PartyManager manager, Action expire) => VoteTimers.Add(expire);
        protected internal override DateTime VoteClock => Now;

        protected override void RunRoomTask(Action work) {
            if (Async) {
                base.RunRoomTask(work);
            } else {
                work();
            }
        }
    }

    private long nextId = 5000;
    private PartySearchLookup partySearch = null!;
    private TestPartyLookup lookup = null!;

    [SetUp]
    public void SetUp() {
        partySearch = new PartySearchLookup(new ChannelClientLookup());
        lookup = new TestPartyLookup(partySearch);
    }

    [TearDown]
    public void TearDown() {
        lookup.Dispose();
        partySearch.Dispose();
    }

    private PlayerInfo Player() {
        long id = nextId++;
        return new PlayerInfo(new CharacterInfo(id, id, "p" + id, "", "", Gender.Male, Job.Newbie, 60), "", new AchievementInfo(), []) {
            Channel = 1,
        };
    }

    // A party of this many online members.
    private PartyManager Party(int members) {
        PlayerInfo leader = Player();
        Assert.That(lookup.Create(leader.CharacterId, out int partyId, leader), Is.EqualTo(PartyError.none));
        Assert.That(lookup.TryGet(partyId, out PartyManager? manager), Is.True);
        for (int i = 1; i < members; i++) {
            Assert.That(manager!.Join(Player()), Is.EqualTo(PartyError.none));
        }
        return manager!;
    }

    private DungeonMatchResult Start(PartyManager manager, DungeonMatchRoom room) =>
        lookup.DungeonMatch.Start(manager.Party.Id, 1, [room], manager.MemberIds());

    [Test]
    public void AMatchedRoomIsSetOnTheParty() {
        PartyManager party = Party(2);
        DungeonMatchResult result = Start(party, new DungeonMatchRoom(100, 1, 2, false));
        Assert.That(result.Outcome, Is.EqualTo(DungeonMatchOutcome.Matched));
        Assert.That(lookup.DungeonMatch.IsMatching(party.Party.Id), Is.True);

        lookup.CompleteDungeonMatch(party, result);
        Assert.That(lookup.Made, Is.EqualTo(new[] { party.Party.Id }));
        Assert.That(lookup.Destroyed, Is.Empty);
        Assert.That(party.Party.DungeonSet, Is.True);
        Assert.That(party.Party.DungeonLobbyRoomId, Is.EqualTo(9000));
        Assert.That(lookup.DungeonMatch.IsMatching(party.Party.Id), Is.False);
    }

    // A member whose enter state for the matched room blocks it (10 and above, changed while the group waited) ends
    // the search with no room made, the matching mark ended; the party may search again.
    [Test]
    public void AMatchedMemberWhoCannotEnterGetsNoRoom() {
        PartyManager party = Party(2);
        var room = new DungeonMatchRoom(100, 1, 2, false);
        DungeonMatchResult result = Start(party, room);
        party.Party.Members.Values.Last().Info.DungeonEnterLimits[100] = DungeonEnterLimit.MinLevel;

        lookup.CompleteDungeonMatch(party, result);

        Assert.That(lookup.Made, Is.Empty);
        Assert.That(party.Party.DungeonSet, Is.False);
        Assert.That(lookup.DungeonMatch.IsMatching(party.Party.Id), Is.False);
        party.Party.Members.Values.Last().Info.DungeonEnterLimits[100] = DungeonEnterLimit.Veteran;
        Assert.That(Start(party, room).Outcome, Is.EqualTo(DungeonMatchOutcome.Matched));
    }

    // rv42 MINOR 6: the party went while its room was being made: the room is destroyed.
    [Test]
    public void ARoomForAPartyGoneMeanwhileIsDestroyed() {
        PartyManager party = Party(2);
        int partyId = party.Party.Id;
        DungeonMatchResult result = Start(party, new DungeonMatchRoom(100, 1, 2, false));
        lookup.WhileMakingRoom = () => lookup.Disband(partyId);

        lookup.CompleteDungeonMatch(party, result);
        Assert.That(lookup.TryGet(partyId, out _), Is.False);
        Assert.That(lookup.Destroyed, Is.EqualTo(new[] { 9000 }));
        Assert.That(lookup.DungeonMatch.IsMatching(partyId), Is.False);
    }

    [Test]
    public void ARoomThatCouldNotBeMadeIsNotDestroyed() {
        PartyManager party = Party(2);
        DungeonMatchResult result = Start(party, new DungeonMatchRoom(100, 1, 2, false));
        lookup.RoomId = 0;
        lookup.CompleteDungeonMatch(party, result);
        Assert.That(lookup.Destroyed, Is.Empty);
        Assert.That(party.Party.DungeonSet, Is.False);
        Assert.That(lookup.DungeonMatch.IsMatching(party.Party.Id), Is.False);
    }

    // rv44 MINOR 2: a room call that throws still ends the matching mark; the party may search again.
    [Test]
    public void ARoomCallThatThrowsEndsTheMatchingMark() {
        PartyManager party = Party(2);
        var room = new DungeonMatchRoom(100, 1, 2, false);
        DungeonMatchResult result = Start(party, room);
        lookup.Throw = true;
        lookup.CompleteDungeonMatch(party, result);
        Assert.That(lookup.DungeonMatch.IsMatching(party.Party.Id), Is.False);
        Assert.That(party.Party.DungeonSet, Is.False);
        Assert.That(Start(party, room).Outcome, Is.EqualTo(DungeonMatchOutcome.Matched));
    }

    // rv44 MINOR 1: the room call runs off the effect drain; a later step's effect runs while it waits.
    [Test]
    public void ASlowRoomCallHoldsNoOtherEffect() {
        PartyManager party = Party(2);
        DungeonMatchResult result = Start(party, new DungeonMatchRoom(100, 1, 2, false));
        using var entered = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        lookup.Async = true;
        lookup.WhileMakingRoom = () => {
            entered.Set();
            gate.Wait(TimeSpan.FromSeconds(10));
        };
        lookup.CompleteDungeonMatch(party, result);
        Assert.That(entered.Wait(TimeSpan.FromSeconds(10)), Is.True);

        bool ran = false;
        lookup.DungeonMatchStep(() => PartyLookup.Defer(() => ran = true));
        Assert.That(ran, Is.True);
        Assert.That(lookup.DungeonMatch.IsMatching(party.Party.Id), Is.True);

        gate.Set();
        Assert.That(SpinWait.SpinUntil(() => party.Party.DungeonSet, TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(lookup.DungeonMatch.IsMatching(party.Party.Id), Is.False);
    }

    // rv44 MINOR 5: a group a leave leaves searching joins a group at least its size that now holds it.
    [Test]
    public void AGroupShrunkByALeaveJoinsAnother() {
        var room = new DungeonMatchRoom(100, 1, 4, false);
        PartyManager waiting = Party(2);
        Assert.That(Start(waiting, room).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        PartyManager shrinking = Party(3);
        Assert.That(Start(shrinking, room).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        Assert.That(lookup.PullDungeonMatch(shrinking).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        int shrinkingId = shrinking.Party.Id;

        long leaver = shrinking.MemberIds().First(id => id != shrinking.Party.LeaderCharacterId);
        Assert.That(shrinking.Leave(leaver), Is.EqualTo(PartyError.none));
        Assert.That(lookup.TryGet(shrinkingId, out _), Is.False);
        Assert.That(waiting.Party.Members.Count, Is.EqualTo(4));
        Assert.That(lookup.Made, Is.EqualTo(new[] { waiting.Party.Id }));
        Assert.That(waiting.Party.DungeonSet, Is.True);
    }

    // rv44 MINOR 5: a group a leave leaves searching pulls the smaller groups that now fit.
    [Test]
    public void AGroupShrunkByALeavePullsASmallerOne() {
        var room = new DungeonMatchRoom(100, 1, 5, false);
        PartyManager waiting = Party(2);
        Assert.That(Start(waiting, room).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        PartyManager shrinking = Party(4);
        Assert.That(Start(shrinking, room).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        Assert.That(lookup.PullDungeonMatch(shrinking).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        int waitingId = waiting.Party.Id;

        long leaver = shrinking.MemberIds().First(id => id != shrinking.Party.LeaderCharacterId);
        Assert.That(shrinking.Leave(leaver), Is.EqualTo(PartyError.none));
        Assert.That(lookup.TryGet(waitingId, out _), Is.False);
        Assert.That(shrinking.Party.Members.Count, Is.EqualTo(5));
        Assert.That(lookup.Made, Is.EqualTo(new[] { shrinking.Party.Id }));
    }

    private PartyResponse Search(PlayerInfo requestor, DungeonMatchRoom room) =>
        lookup.SearchDungeonMatch(requestor.CharacterId, requestor, 1, [room]);

    private PlayerInfo Leader(PartyManager manager) => manager.Party.Members[manager.Party.LeaderCharacterId].Info;

    // dungeon_random_bonus: every room the matchmaker makes is a random match room (the client's whole matchmaker is
    // the random match), whichever search brought its members.
    private void AssertMadeRandom(params int[] dungeonIds) {
        Assert.That(lookup.Requests.Select(request => (request.CreateDungeon.DungeonId, request.CreateDungeon.RandomMatch)),
            Is.EqualTo(dungeonIds.Select(id => (id, true))));
    }

    // Party 32 with no room picked: the recommended rooms.
    [Test]
    public void ARecommendedRoomsSearchMakesARandomMatchRoom() {
        DungeonMatchRoom[] rooms = [new DungeonMatchRoom(100, 1, 2, false), new DungeonMatchRoom(200, 1, 2, false)];
        PlayerInfo first = Player();
        PlayerInfo second = Player();
        Assert.That(lookup.SearchDungeonMatch(first.CharacterId, first, 1, [..rooms]).Error, Is.EqualTo(0));
        Assert.That(lookup.Made, Is.Empty);
        Assert.That(lookup.SearchDungeonMatch(second.CharacterId, second, 1, [rooms[1]]).Error, Is.EqualTo(0));
        AssertMadeRandom(200);
    }

    // Party 33: the room dialog's party search, one room, reaches World as a search for that room alone.
    [Test]
    public void APartySearchForOneRoomMakesARandomMatchRoom() {
        var room = new DungeonMatchRoom(100, 1, 2, false);
        Assert.That(Search(Player(), room).Error, Is.EqualTo(0));
        Assert.That(Search(Player(), room).Error, Is.EqualTo(0));
        AssertMadeRandom(100);
    }

    // Party 34: the party goes with the members found so far; the room is still the matchmaker's.
    [Test]
    public void ACancelMadeRoomIsARandomMatchRoom() {
        var room = new DungeonMatchRoom(100, 1, 4, false);
        PartyResponse first = Search(Player(), room);
        Assert.That(first.Error, Is.EqualTo(0));
        Assert.That(Search(Player(), room).Error, Is.EqualTo(0));
        Assert.That(lookup.Made, Is.Empty);
        Assert.That(lookup.TryGet(first.PartyId, out PartyManager? party), Is.True);

        DungeonMatchResult result = lookup.DungeonMatch.Cancel(first.PartyId, 1);
        Assert.That(result.Outcome, Is.EqualTo(DungeonMatchOutcome.Matched));
        lookup.CompleteDungeonMatch(party!, result);
        AssertMadeRandom(100);
        Assert.That(party!.Party.DungeonSet, Is.True);
    }

    // rv44 MINOR 6: a party whose move into the group it joined fails puts the group back and searches on its own.
    [Test]
    public void AFailedPartyMoveStartsTheSearchersOwnSearch() {
        var room = new DungeonMatchRoom(100, 1, 4, false);
        PartyManager target = Party(2);
        Assert.That(Start(target, room).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        PartyManager searcher = Party(2);
        lookup.FailMoveFrom.Add(searcher.Party.Id);

        PartyResponse response = Search(Leader(searcher), room);
        Assert.That(response.Error, Is.EqualTo(0));
        Assert.That(response.PartyId, Is.EqualTo(searcher.Party.Id));
        Assert.That(lookup.DungeonMatch.IsSearching(searcher.Party.Id), Is.True);
        Assert.That(lookup.DungeonMatch.IsSearching(target.Party.Id), Is.True);
        Assert.That(lookup.DungeonMatch.CountOf(target.Party.Id).Users, Is.EqualTo(2));
        Assert.That(target.Party.Members.Count, Is.EqualTo(2));
        Assert.That(lookup.Made, Is.Empty);
    }

    // rv44 MINOR 6: a solo searcher whose join fails gets a party of their own that searches.
    [Test]
    public void AFailedSoloJoinStartsTheSearchersOwnSearch() {
        var room = new DungeonMatchRoom(100, 1, 4, false);
        PartyManager target = Party(2);
        Assert.That(Start(target, room).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        lookup.FailSoloJoin = true;
        PlayerInfo solo = Player();

        PartyResponse response = Search(solo, room);
        Assert.That(response.Error, Is.EqualTo(0));
        Assert.That(lookup.TryGetByCharacter(solo.CharacterId, out PartyManager? own), Is.True);
        Assert.That(response.PartyId, Is.EqualTo(own!.Party.Id));
        Assert.That(response.PartyId, Is.Not.EqualTo(target.Party.Id));
        Assert.That(lookup.DungeonMatch.IsSearching(own.Party.Id), Is.True);
        Assert.That(lookup.DungeonMatch.CountOf(target.Party.Id).Users, Is.EqualTo(2));
        Assert.That(target.Party.Members.Count, Is.EqualTo(2));
    }

    // rv44 MINOR 6: a pulled party whose move fails searches on its own again; the puller keeps searching.
    [Test]
    public void AFailedPulledMoveSearchesOnItsOwn() {
        var room = new DungeonMatchRoom(100, 1, 4, false);
        PartyManager waiting = Party(1);
        Assert.That(Start(waiting, room).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        lookup.FailMoveFrom.Add(waiting.Party.Id);
        PartyManager puller = Party(3);

        PartyResponse response = Search(Leader(puller), room);
        Assert.That(response.PartyId, Is.EqualTo(puller.Party.Id));
        Assert.That(lookup.DungeonMatch.IsSearching(waiting.Party.Id), Is.True);
        Assert.That(lookup.DungeonMatch.CountOf(waiting.Party.Id).Users, Is.EqualTo(1));
        Assert.That(lookup.DungeonMatch.IsSearching(puller.Party.Id), Is.True);
        Assert.That(lookup.DungeonMatch.CountOf(puller.Party.Id).Users, Is.EqualTo(3));
        Assert.That(lookup.DungeonMatch.IsMatching(puller.Party.Id), Is.False);
        Assert.That(lookup.Made, Is.Empty);

        // Without the failure the same pull fills the room.
        lookup.FailMoveFrom.Clear();
        Assert.That(lookup.PullDungeonMatch(puller).Outcome, Is.EqualTo(DungeonMatchOutcome.Matched));
    }

    // rv44 MINOR 3: no join while the party is matched, nor past the set room's maxUserCount.
    [Test]
    public void AMatchedPartyTakesNoJoinUntilItsRoomIsSetWithSpace() {
        PartyManager party = Party(2);
        DungeonMatchResult result = Start(party, new DungeonMatchRoom(100, 1, 2, false));
        Assert.That(result.MaxUsers, Is.EqualTo(2));
        Assert.That(party.Join(Player()), Is.EqualTo(PartyError.s_party_err_full_limit_player));
        // The matchmaker's own join of a searcher it counted is not refused.
        Assert.That(party.Join(Player(), matchmaker: true), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Members.Count, Is.EqualTo(3));
    }

    [Test]
    public void ASetRoomTakesJoinsUpToItsMaxUserCount() {
        PartyManager party = Party(2);
        DungeonMatchResult result = Start(party, new DungeonMatchRoom(100, 1, 2, false));
        lookup.CompleteDungeonMatch(party, result);
        Assert.That(party.Party.DungeonSet, Is.True);
        Assert.That(party.Join(Player()), Is.EqualTo(PartyError.s_party_err_full_limit_player));

        // A room set by the leader (manual): joins up to its cap, then none; unset, the party's capacity again.
        PartyManager manual = Party(2);
        manual.SetDungeon(manual.Party.LeaderCharacterId, 100, true, 9001, maxUsers: 3);
        Assert.That(manual.Join(Player()), Is.EqualTo(PartyError.none));
        Assert.That(manual.Join(Player()), Is.EqualTo(PartyError.s_party_err_full_limit_player));
        manual.SetDungeon(manual.Party.LeaderCharacterId, 0, false);
        Assert.That(manual.Join(Player()), Is.EqualTo(PartyError.none));
    }

    // The finder's row count (current/max) is the World's listing, counted up by a join without approval; the client
    // shows the new count when it asks for the list again (it has no packet that changes a row it holds).
    [Test]
    public void AJoinWithoutApprovalCountsInTheNextFetch() {
        PartyManager party = Party(1);
        Assert.That(partySearch.Create(party.Party, "open", true, 10, out long listingId), Is.EqualTo(PartySearchError.none));

        (PartyError error, _) = lookup.JoinPartySearch(Player(), party.Party.Id, listingId);

        Assert.That(error, Is.EqualTo(PartyError.none));
        PartySearch row = partySearch.FetchEntries(PartySearchSort.Newest, "", 1).Single();
        Assert.That(row.MemberCount, Is.EqualTo(2));
        Assert.That(row.Size, Is.EqualTo(10));
    }

    // The client's four sort bytes (PartySearchSort): 11 least members first, 12 most, 21 oldest first, 22 newest.
    // "old" is the older listing, of a party of 3 made last; "new" the newer one, of a party of 1 made first: the
    // finder's times are the listings', not the parties'.
    [TestCase((byte) 11, "new")]
    [TestCase((byte) 12, "old")]
    [TestCase((byte) 21, "old")]
    [TestCase((byte) 22, "new")]
    public void FetchSortsByTheClientsSortValue(byte sort, string expected) {
        PartyManager old = Party(3);
        old.Party.CreationTime = 200;
        PartyManager young = Party(1);
        young.Party.CreationTime = 100;
        Assert.That(partySearch.Create(old.Party, "old", true, 10, out _), Is.EqualTo(PartySearchError.none));
        Assert.That(partySearch.Create(young.Party, "new", true, 10, out _), Is.EqualTo(PartySearchError.none));
        old.Party.Search!.CreationTime = 1100;
        young.Party.Search!.CreationTime = 1200;

        Assert.That(Enum.IsDefined(typeof(PartySearchSort), sort), Is.True);
        ICollection<PartySearch> rows = partySearch.FetchEntries((PartySearchSort) sort, "", 1);
        Assert.That(rows.Select(row => row.Name).First(), Is.EqualTo(expected));
    }

    // A listing's time is when it was made. Before, it was the party's: an old party's new listing sorted as the oldest.
    [Test]
    public void AListingHasItsOwnTime() {
        PartyManager party = Party(2);
        party.Party.CreationTime = 100;
        long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Assert.That(partySearch.Create(party.Party, "open", true, 10, out _), Is.EqualTo(PartySearchError.none));

        Assert.That(party.Party.Search!.CreationTime, Is.InRange(before, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        Assert.That(party.Party.CreationTime, Is.EqualTo(100));
    }

    // rv44 MINOR 4: the leader's own room is refused while the party searches or is matched.
    [Test]
    public void ALeadersRoomIsRefusedWhileSearchingOrMatched() {
        PartyManager party = Party(2);
        long leader = party.Party.LeaderCharacterId;
        Assert.That(Start(party, new DungeonMatchRoom(100, 1, 4, false)).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        Assert.That(party.SetDungeon(leader, 200, true, 9001, maxUsers: 4), Is.EqualTo(PartyError.s_party_err_dungeon_match_another));
        Assert.That(party.Party.DungeonSet, Is.False);
        // Unsetting is not refused.
        Assert.That(party.SetDungeon(leader, 0, false), Is.EqualTo(PartyError.none));

        PartyManager matched = Party(2);
        DungeonMatchResult result = Start(matched, new DungeonMatchRoom(100, 1, 2, false));
        Assert.That(matched.SetDungeon(matched.Party.LeaderCharacterId, 200, true, 9001), Is.EqualTo(PartyError.s_party_err_dungeon_match_another));
        lookup.CompleteDungeonMatch(matched, result);
        Assert.That(matched.Party.DungeonLobbyRoomId, Is.EqualTo(9000));
        // After the match the leader may set a room again.
        Assert.That(matched.SetDungeon(matched.Party.LeaderCharacterId, 200, true, 9001), Is.EqualTo(PartyError.none));
    }

    // rv42 MINOR 9: the Party Finder listing goes with a disbanded party and with a party that moves away.
    [Test]
    public void ADisbandRemovesThePartysListing() {
        PartyManager party = Party(3);
        partySearch.Create(party.Party, "a", false, 4, out long listingId);
        Assert.That(lookup.Disband(party.Party.Id), Is.EqualTo(PartyError.none));
        Assert.That(partySearch.TryGet(listingId, out _), Is.False);
        Assert.That(party.Party.Search, Is.Null);
    }

    // A player who recruits alone and logs out: the listing goes with the party of one, so it is not there at the relog.
    [Test]
    public void ALoneRecruitersLogoutRemovesTheListing() {
        PartyManager party = Party(1);
        partySearch.Create(party.Party, "a", false, 4, out long listingId);
        Assert.That(partySearch.TryGet(listingId, out _), Is.True);

        party.Disband(party.Party.LeaderCharacterId);

        Assert.That(partySearch.TryGet(listingId, out _), Is.False);
        Assert.That(lookup.TryGet(party.Party.Id, out _), Is.False);
    }

    [Test]
    public void AMoveRemovesTheMovedPartysListingOnly() {
        PartyManager from = Party(2);
        PartyManager to = Party(2);
        partySearch.Create(from.Party, "a", false, 4, out long fromListing);
        partySearch.Create(to.Party, "b", false, 4, out long toListing);
        Assert.That(lookup.MoveMembers(from, to), Is.EqualTo(PartyError.none));
        Assert.That(partySearch.TryGet(fromListing, out _), Is.False);
        Assert.That(partySearch.TryGet(toListing, out _), Is.True);
        Assert.That(to.Party.Search!.MemberCount, Is.EqualTo(4));
    }

    // Dispose ends every party's listing, not only the last party's.
    [Test]
    public void DisposeEndsEveryPartysListing() {
        PartyManager first = Party(2);
        PartyManager second = Party(2);
        partySearch.Create(first.Party, "a", false, 4, out _);
        partySearch.Create(second.Party, "b", false, 4, out _);
        lookup.Dispose();
        Assert.That(first.Party.Search, Is.Null);
        Assert.That(second.Party.Search, Is.Null);
    }

    // rv42 MAJOR 2: the pulled parties really move into the new group's party, and the cap holds.
    [Test]
    public void APullMovesThePartiesIn() {
        var room = new DungeonMatchRoom(100, 1, 6, false);
        PartyManager solo = Party(1);
        PartyManager two = Party(2);
        PartyManager late = Party(1);
        Start(solo, room);
        Start(two, room);
        Start(late, room);
        PartyManager three = Party(3);
        Assert.That(Start(three, room).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));

        DungeonMatchResult result = lookup.PullDungeonMatch(three);
        Assert.That(result.Outcome, Is.EqualTo(DungeonMatchOutcome.Matched));
        Assert.That(three.Party.Members.Count, Is.EqualTo(6));
        Assert.That(three.Party.Members.Keys, Is.SupersetOf(solo.MemberIds().Concat(two.MemberIds())));
        Assert.That(lookup.TryGet(solo.Party.Id, out _), Is.False);
        Assert.That(lookup.TryGet(two.Party.Id, out _), Is.False);
        // The later solo did not fit: it keeps its party and its search.
        Assert.That(lookup.TryGet(late.Party.Id, out _), Is.True);
        Assert.That(lookup.DungeonMatch.IsSearching(late.Party.Id), Is.True);
    }

    [Test]
    public void APullStopsAtTheRoomCapAndThePartyCapacity() {
        var four = new DungeonMatchRoom(100, 1, 4, false);
        PartyManager pair = Party(2);
        Start(pair, four);
        PartyManager three = Party(3);
        Start(three, four);
        Assert.That(lookup.PullDungeonMatch(three).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        Assert.That(three.Party.Members.Count, Is.EqualTo(3));
        Assert.That(pair.Party.Members.Count, Is.EqualTo(2));
        Assert.That(lookup.DungeonMatch.IsSearching(pair.Party.Id), Is.True);

        // The room holds ten, the party only four (its capacity): the pair waits.
        var ten = new DungeonMatchRoom(200, 1, 10, false);
        PartyManager otherPair = Party(2);
        Start(otherPair, ten);
        PartyManager small = Party(3);
        small.Party.Capacity = 4;
        Start(small, ten);
        Assert.That(lookup.PullDungeonMatch(small).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        Assert.That(small.Party.Members.Count, Is.EqualTo(3));
        Assert.That(lookup.TryGet(otherPair.Party.Id, out _), Is.True);
    }

    // A party with a dungeon room set is not pulled (rv42 MINOR 8).
    [Test]
    public void APartyWithADungeonSetIsNotPulled() {
        var room = new DungeonMatchRoom(100, 1, 4, false);
        PartyManager solo = Party(1);
        Start(solo, room);
        solo.Party.DungeonSet = true;
        PartyManager three = Party(3);
        Start(three, room);
        Assert.That(lookup.PullDungeonMatch(three).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        Assert.That(lookup.TryGet(solo.Party.Id, out _), Is.True);
    }

    // RoomDungeon 15/16 and Party 39/43 (r63).
    private static readonly DungeonRecruitRoom RecruitRoom = new(200, 50, 0, 4);

    private PartyResponse Recruit(PlayerInfo requestor, IReadOnlyCollection<PlayerInfo> online, DungeonRecruitRoom? room = null) =>
        lookup.StartDungeonRecruit(requestor, DungeonRecruitKind.Member, room ?? RecruitRoom, online);

    [Test]
    public void TheNoticeGoesToMembersAndToOnlinePlayersWhoCouldJoin() {
        PartyManager party = Party(2);
        PlayerInfo free = Player();
        PlayerInfo low = Player();
        low.Level = 49;
        PlayerInfo offline = Player();
        offline.Channel = -1;
        PartyManager full = Party(4);
        full.Party.Capacity = 4;
        PartyManager matching = Party(2);
        lookup.DungeonMatch.Start(matching.Party.Id, 1, [new DungeonMatchRoom(100, 1, 4, false)], matching.MemberIds());
        Assert.That(lookup.PullDungeonMatch(matching).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));
        PartyManager open = Party(2);
        PlayerInfo[] online = [Leader(party), free, low, offline, Leader(full), Leader(matching), Leader(open)];

        PartyResponse response = Recruit(Leader(party), online);

        Assert.That(response.Error, Is.EqualTo(0));
        Assert.That(response.PartyId, Is.EqualTo(party.Party.Id));
        Assert.That(lookup.Notices, Has.Count.EqualTo(1));
        Assert.That(lookup.Notices[0].Targets, Is.EquivalentTo(party.MemberIds().Append(free.CharacterId).Append(Leader(open).CharacterId)));
        Assert.That(lookup.Notices[0].Recruit.Kind, Is.EqualTo(DungeonRecruitKind.Member));
        Assert.That(DungeonRecruitRules.NeedMembers(RecruitRoom, party.Party.Members.Count), Is.EqualTo(2));
    }

    [Test]
    public void APlayerWithNoPartyRecruitsInAPartyOfOne() {
        PlayerInfo solo = Player();
        PartyResponse response = Recruit(solo, [solo]);
        Assert.That(lookup.TryGetByCharacter(solo.CharacterId, out PartyManager? made), Is.True);
        Assert.That(response.PartyId, Is.EqualTo(made!.Party.Id));
        Assert.That(made.Party.LeaderCharacterId, Is.EqualTo(solo.CharacterId));
        Assert.That(lookup.Notices[0].Targets, Is.EqualTo(new[] { solo.CharacterId }));
    }

    [Test]
    public void OnlyTheLeaderRecruits() {
        PartyManager party = Party(2);
        PlayerInfo member = party.Party.Members.Values.First(m => m.CharacterId != party.Party.LeaderCharacterId).Info;
        Assert.That(Recruit(member, []).Error, Is.EqualTo((int) PartyError.s_party_err_not_chief));
        Assert.That(lookup.Notices, Is.Empty);
    }

    [Test]
    public void ASecondNoticeInsideTheCooldownGetsTheTimeLeft() {
        PartyManager party = Party(1);
        Recruit(Leader(party), []);
        lookup.Now += TimeSpan.FromSeconds(4);

        PartyResponse again = Recruit(Leader(party), []);

        Assert.That(again.Error, Is.EqualTo(0));
        Assert.That(again.CooldownMilliseconds, Is.EqualTo(6000));
        Assert.That(lookup.Notices, Has.Count.EqualTo(1));

        lookup.Now += TimeSpan.FromSeconds(6);
        PartyResponse after = Recruit(Leader(party), []);
        Assert.That(after.CooldownMilliseconds, Is.EqualTo(0));
        Assert.That(lookup.Notices, Has.Count.EqualTo(2));
    }

    [Test]
    public void ASearchingPartyDoesNotRecruit() {
        PartyManager party = Party(1);
        lookup.DungeonMatch.Start(party.Party.Id, 1, [new DungeonMatchRoom(100, 1, 4, false)], party.MemberIds());
        Assert.That(Recruit(Leader(party), []).Error, Is.EqualTo((int) PartyError.s_party_err_dungeon_match_another));
    }

    [Test]
    public void AFullPartyDoesNotRecruit() {
        PartyManager party = Party(4);
        Assert.That(Recruit(Leader(party), []).Error, Is.EqualTo((int) PartyError.s_party_err_full_limit_player));
    }

    [Test]
    public void AJoinThroughTheLinkAddsAnOrdinaryMember() {
        PartyManager party = Party(1);
        Recruit(Leader(party), []);
        PlayerInfo joiner = Player();
        Assert.That(lookup.JoinDungeonRecruit(joiner, party.Party.Id, RecruitRoom.Id), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Members.ContainsKey(joiner.CharacterId), Is.True);
        Assert.That(lookup.DungeonRecruits.Get(party.Party.Id), Is.Not.Null);
    }

    // A helper recruit (RoomDungeon 15) is joined only through the helper link (Party 39), which checks the helper
    // reward; the member link (Party 43) is not found, and the other way round.
    [TestCase(DungeonRecruitKind.Helper, DungeonRecruitKind.Member)]
    [TestCase(DungeonRecruitKind.Member, DungeonRecruitKind.Helper)]
    public void AJoinThroughTheOtherKindsLinkIsNotFound(DungeonRecruitKind recruited, DungeonRecruitKind link) {
        PartyManager party = Party(1);
        lookup.StartDungeonRecruit(Leader(party), recruited, RecruitRoom, []);
        Assert.That(lookup.JoinDungeonRecruit(Player(), party.Party.Id, RecruitRoom.Id, link), Is.EqualTo(PartyError.s_party_err_not_found));
        Assert.That(party.Party.Members, Has.Count.EqualTo(1));
        Assert.That(lookup.JoinDungeonRecruit(Player(), party.Party.Id, RecruitRoom.Id, recruited), Is.EqualTo(PartyError.none));
    }

    [Test]
    public void AJoinerInAPartyIsRefused() {
        PartyManager party = Party(1);
        Recruit(Leader(party), []);
        PartyManager other = Party(2);
        Assert.That(lookup.JoinDungeonRecruit(Leader(other), party.Party.Id, RecruitRoom.Id), Is.EqualTo(PartyError.s_party_err_already));
        Assert.That(party.Party.Members, Has.Count.EqualTo(1));
    }

    // The join that fills the room closes the recruit, so a later one is refused as closed (31); JoinDungeonRecruit's
    // own cap branch (19) is not reached through World, only the rule is.
    [Test]
    public void AFullPartyClosesItsRecruitAndRefuses() {
        PartyManager party = Party(3);
        Recruit(Leader(party), [], new DungeonRecruitRoom(200, 50, 0, 4));
        Assert.That(lookup.JoinDungeonRecruit(Player(), party.Party.Id, 200), Is.EqualTo(PartyError.none));
        // Full: the recruit closed; a closed recruit refuses.
        Assert.That(lookup.DungeonRecruits.Get(party.Party.Id), Is.Null);
        Assert.That(lookup.JoinDungeonRecruit(Player(), party.Party.Id, 200), Is.EqualTo(PartyError.s_party_err_not_found));
        Assert.That(DungeonRecruitRules.RefusesJoin(Player(), new DungeonRecruitRoom(200, 50, 0, 4), 4), Is.EqualTo(PartyError.s_party_err_full_limit_player));
        Assert.That(party.Party.Members, Has.Count.EqualTo(4));
    }

    [Test]
    public void AJoinerBelowTheRoomsLimitsIsRefused() {
        PartyManager party = Party(1);
        Leader(party).GearScore = 1000; // the requester is held to the room too
        Assert.That(Recruit(Leader(party), [], new DungeonRecruitRoom(200, 50, 1000, 4)).Error, Is.EqualTo(0));
        PlayerInfo weak = Player();
        weak.GearScore = 999;
        Assert.That(lookup.JoinDungeonRecruit(weak, party.Party.Id, 200), Is.EqualTo(PartyError.s_party_err_lack_gear_score));
        PlayerInfo low = Player();
        low.Level = 49;
        Assert.That(lookup.JoinDungeonRecruit(low, party.Party.Id, 200), Is.EqualTo(PartyError.s_party_err_lack_level));
    }

    [Test]
    public void AJoinToAClosedOrUnknownRecruitIsRefused() {
        PartyManager party = Party(1);
        Assert.That(lookup.JoinDungeonRecruit(Player(), party.Party.Id, RecruitRoom.Id), Is.EqualTo(PartyError.s_party_err_not_found));
        Recruit(Leader(party), []);
        Assert.That(lookup.JoinDungeonRecruit(Player(), party.Party.Id, RecruitRoom.Id + 1), Is.EqualTo(PartyError.s_party_err_not_found));
        Assert.That(lookup.JoinDungeonRecruit(Player(), 999999, RecruitRoom.Id), Is.EqualTo(PartyError.s_party_err_not_found));
    }

    [Test]
    public void TheRecruitClosesAfterSixtySeconds() {
        PartyManager party = Party(1);
        Recruit(Leader(party), []);
        lookup.Now += TimeSpan.FromSeconds(59);
        Assert.That(lookup.DungeonRecruits.Get(party.Party.Id), Is.Not.Null);
        lookup.Now += TimeSpan.FromSeconds(1);
        Assert.That(lookup.JoinDungeonRecruit(Player(), party.Party.Id, RecruitRoom.Id), Is.EqualTo(PartyError.s_party_err_not_found));
    }

    [Test]
    public void TheRecruitClosesWhenTheRoomIsUnsetOrChanged() {
        PartyManager party = Party(1);
        long leaderId = party.Party.LeaderCharacterId;
        Recruit(Leader(party), []);
        Assert.That(party.SetDungeon(leaderId, RecruitRoom.Id, true), Is.EqualTo(PartyError.none));
        Assert.That(lookup.DungeonRecruits.Get(party.Party.Id), Is.Not.Null);
        Assert.That(party.SetDungeon(leaderId, RecruitRoom.Id, false), Is.EqualTo(PartyError.none));
        Assert.That(lookup.DungeonRecruits.Get(party.Party.Id), Is.Null);

        lookup.Now += TimeSpan.FromSeconds(10);
        Recruit(Leader(party), []);
        Assert.That(party.SetDungeon(leaderId, RecruitRoom.Id + 1, true), Is.EqualTo(PartyError.none));
        Assert.That(lookup.DungeonRecruits.Get(party.Party.Id), Is.Null);
    }

    [Test]
    public void TheRecruitClosesWhenThePartySearches() {
        PartyManager party = Party(1);
        Recruit(Leader(party), []);
        PartyResponse search = lookup.SearchDungeonMatch(party.Party.LeaderCharacterId, Leader(party), 1, [new DungeonMatchRoom(100, 1, 4, false)]);
        Assert.That(search.Error, Is.EqualTo(0));
        Assert.That(lookup.DungeonRecruits.Get(party.Party.Id), Is.Null);
    }

    [Test]
    public void TheRecruitClosesWhenThePartyFillsUp() {
        PartyManager party = Party(3);
        party.Party.Capacity = 4;
        Recruit(Leader(party), [], new DungeonRecruitRoom(200, 50, 0, 10));
        Assert.That(party.Join(Player()), Is.EqualTo(PartyError.none));
        Assert.That(lookup.DungeonRecruits.Get(party.Party.Id), Is.Null);
    }
    // rv46 MAJOR 1: the wait goes with the requester, not with the party, so leaving and recruiting again waits.
    [Test]
    public void ARecruitAfterLeavingThePartyStillWaits() {
        PlayerInfo solo = Player();
        PartyResponse first = Recruit(solo, [solo]);
        Assert.That(lookup.Disband(first.PartyId), Is.EqualTo(PartyError.none));
        lookup.Now += TimeSpan.FromSeconds(4);
        PartyResponse again = Recruit(solo, [solo]);
        Assert.That(again.CooldownMilliseconds, Is.EqualTo(6000));
        Assert.That(again.PartyId, Is.EqualTo(0));
        Assert.That(lookup.TryGetByCharacter(solo.CharacterId, out _), Is.False);
        Assert.That(lookup.Notices, Has.Count.EqualTo(1));

        lookup.Now += TimeSpan.FromSeconds(6);
        Assert.That(Recruit(solo, [solo]).CooldownMilliseconds, Is.EqualTo(0));
        Assert.That(lookup.Notices, Has.Count.EqualTo(2));
    }

    // A leader who recruited in one party waits in the next one too, the larger time left counting.
    [Test]
    public void ALeaderWhoDisbandsAndLeadsAnotherPartyWaits() {
        PartyManager party = Party(1);
        PlayerInfo leader = Leader(party);
        Recruit(leader, []);
        Assert.That(lookup.Disband(party.Party.Id), Is.EqualTo(PartyError.none));
        lookup.Now += TimeSpan.FromSeconds(3);
        Assert.That(lookup.Create(leader.CharacterId, out int nextId, leader), Is.EqualTo(PartyError.none));
        Assert.That(lookup.TryGet(nextId, out PartyManager? next), Is.True);
        Assert.That(next!.Join(Player()), Is.EqualTo(PartyError.none));
        Assert.That(Recruit(leader, []).CooldownMilliseconds, Is.EqualTo(7000));
        Assert.That(lookup.Notices, Has.Count.EqualTo(1));
        Assert.That(next.Party.Members, Has.Count.EqualTo(2));
    }

    // Waits past the cooldown are dropped when a notice starts.
    [Test]
    public void OldWaitsAreDropped() {
        Recruit(Player(), []);
        Recruit(Player(), []);
        Assert.That(lookup.DungeonRecruits.RequestersKept, Is.EqualTo(2));
        lookup.Now += TimeSpan.FromSeconds(10);
        Recruit(Player(), []);
        Assert.That(lookup.DungeonRecruits.RequestersKept, Is.EqualTo(1));
    }

    // rv46 MINOR 2: a party with another room set does not recruit for this one (43); for its own room it does.
    [Test]
    public void APartyWithAnotherRoomSetDoesNotRecruit() {
        PartyManager party = Party(1);
        long leaderId = party.Party.LeaderCharacterId;
        Assert.That(party.SetDungeon(leaderId, RecruitRoom.Id + 1, true), Is.EqualTo(PartyError.none));
        Assert.That(Recruit(Leader(party), []).Error, Is.EqualTo((int) PartyError.s_party_err_dungeon_match_another));
        Assert.That(lookup.Notices, Is.Empty);
        Assert.That(party.SetDungeon(leaderId, RecruitRoom.Id, true), Is.EqualTo(PartyError.none));
        Assert.That(Recruit(Leader(party), []).Error, Is.EqualTo(0));
        Assert.That(lookup.Notices, Has.Count.EqualTo(1));
    }

    // A recruit gives a party with no made room its requested room (DungeonSet false, the client's Party 0x19 with
    // false); after the cooldown a recruit for another room switches it (the client's confirm box, then its notice
    // s_party_change_help_dungeon), and the open recruit is the new room's.
    [Test]
    public void ARecruitSetsAndSwitchesThePartysRequestedRoom() {
        PartyManager party = Party(2);
        Assert.That(Recruit(Leader(party), []).Error, Is.EqualTo(0));
        Assert.Multiple(() => {
            Assert.That(party.Party.DungeonId, Is.EqualTo(RecruitRoom.Id));
            Assert.That(party.Party.DungeonSet, Is.False);
            Assert.That(lookup.DungeonRecruits.Get(party.Party.Id), Is.Not.Null);
        });

        var other = new DungeonRecruitRoom(RecruitRoom.Id + 1, 50, 0, 4);
        Assert.That(Recruit(Leader(party), [], other).CooldownMilliseconds, Is.GreaterThan(0));
        Assert.That(party.Party.DungeonId, Is.EqualTo(RecruitRoom.Id));
        lookup.Now += TimeSpan.FromSeconds(10);
        Assert.That(Recruit(Leader(party), [], other).Error, Is.EqualTo(0));
        Assert.Multiple(() => {
            Assert.That(party.Party.DungeonId, Is.EqualTo(other.Id));
            Assert.That(party.Party.DungeonSet, Is.False);
            Assert.That(lookup.DungeonRecruits.Get(party.Party.Id)?.Room.Id, Is.EqualTo(other.Id));
            Assert.That(lookup.Notices, Has.Count.EqualTo(2));
        });
    }

    // A player with no party who recruits gets a party of one whose requested room is the room.
    [Test]
    public void ARecruitWithNoPartyGivesTheNewPartyTheRoom() {
        PlayerInfo solo = Player();
        Assert.That(Recruit(solo, [solo]).Error, Is.EqualTo(0));
        Assert.That(lookup.TryGetByCharacter(solo.CharacterId, out PartyManager? made), Is.True);
        Assert.That(made!.Party.DungeonId, Is.EqualTo(RecruitRoom.Id));
        Assert.That(made.Party.DungeonSet, Is.False);
    }

    // rv46 MINOR 4: the requester is held to the room's level and gear score (17, 18), with no party of one made.
    [Test]
    public void ARequesterBelowTheRoomsLimitsDoesNotRecruit() {
        PlayerInfo low = Player();
        low.Level = 10;
        Assert.That(Recruit(low, [low]).Error, Is.EqualTo((int) PartyError.s_party_err_lack_level));
        Assert.That(lookup.TryGetByCharacter(low.CharacterId, out _), Is.False);
        PlayerInfo weak = Player();
        Assert.That(Recruit(weak, [weak], new DungeonRecruitRoom(200, 50, 1000, 4)).Error, Is.EqualTo((int) PartyError.s_party_err_lack_gear_score));
        Assert.That(lookup.Notices, Is.Empty);
    }

    // Client: PartyVoteCli::vfunc_1 keeps the vote's number and PartyVoteCli::SendParty answers with it. A ready
    // check run again after a "not ready" keeps its full time: the first check's timer does not end it.
    [Test]
    public void OldReadyCheckTimerDoesNotEndANewerCheck() {
        PartyManager party = Party(2);
        long leader = party.Party.LeaderCharacterId;
        long member = party.Party.Members.Keys.First(id => id != leader);

        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.none));
        int first = party.Party.Vote!.Id;
        Assert.That(party.ReadyCheckReply(member, first, false), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote, Is.Null);

        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.none));
        int second = party.Party.Vote!.Id;
        Assert.That(second, Is.GreaterThan(first));

        lookup.VoteTimers[0]();
        Assert.That(party.Party.Vote, Is.Not.Null);
        Assert.That(party.Party.Vote!.Id, Is.EqualTo(second));

        lookup.VoteTimers[1]();
        Assert.That(party.Party.Vote, Is.Null);
    }

    // Client: the leader's ready check (Party 0x2e) has no member count, and no party error text is meant for a
    // lone leader. With every other member offline the check starts and ends at once on the leader's answer.
    [Test]
    public void ReadyCheckWithOnlyTheLeaderOnlineEndsAtOnce() {
        PartyManager party = Party(3);
        long leader = party.Party.LeaderCharacterId;
        foreach (PartyMember member in party.Party.Members.Values.Where(member => member.CharacterId != leader)) {
            member.Info.Channel = -1;
        }

        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote, Is.Null);
        Assert.That(lookup.VoteTimers, Is.Empty);
        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.none));
    }

    // An offline member is not asked (the client takes a member who goes offline off its check): the online
    // members' answers end it.
    [Test]
    public void ReadyCheckCountsOnlyTheOnlineMembers() {
        PartyManager party = Party(3);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();
        party.Party.Members[others[1]].Info.Channel = -1;

        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.none));
        int id = party.Party.Vote!.Id;
        Assert.That(party.Party.Vote!.Voters, Is.EquivalentTo(new[] { leader, others[0] }));
        Assert.That(party.ReadyCheckReply(others[0], id, true), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote, Is.Null);
    }

    // An answer carrying an earlier vote's number is not counted in the running vote.
    [Test]
    public void AnswerToAnEarlierVoteIsNotCounted() {
        PartyManager party = Party(3);
        long leader = party.Party.LeaderCharacterId;
        long member = party.Party.Members.Keys.First(id => id != leader);

        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.none));
        int id = party.Party.Vote!.Id;
        Assert.That(party.ReadyCheckReply(member, id + 1, true), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote!.Approvals, Does.Not.Contain(member));
        Assert.That(party.ReadyCheckReply(member, id, true), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote!.Approvals, Does.Contain(member));
    }

    // One vote at a time (client error s_party_err_already_vote): a second ready check or a kick vote is refused.
    [Test]
    public void SecondVoteIsRefusedWhileOneRuns() {
        PartyManager party = Party(4);
        long leader = party.Party.LeaderCharacterId;
        long target = party.Party.Members.Keys.First(id => id != leader);

        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.none));
        int id = party.Party.Vote!.Id;
        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.s_party_err_already_vote));
        Assert.That(party.VoteKick(leader, target), Is.EqualTo(PartyError.s_party_err_already_vote));
        Assert.That(party.Party.Vote!.Id, Is.EqualTo(id));
        Assert.That(lookup.VoteTimers, Has.Count.EqualTo(1));
    }

    // A kick vote started by a member who is not the leader removes the target once it passes, and ends: a later
    // answer kicks no one and a new vote can start.
    [Test]
    public void PassedKickVoteRemovesTheTargetAndEnds() {
        PartyManager party = Party(4);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();
        long starter = others[0], target = others[1], voter = others[2];

        Assert.That(party.VoteKick(starter, target), Is.EqualTo(PartyError.none));
        int id = party.Party.Vote!.Id;
        Assert.That(party.ReadyCheckReply(voter, id, true), Is.EqualTo(PartyError.none));

        Assert.That(party.Party.Members.ContainsKey(target), Is.False);
        Assert.That(party.Party.Vote, Is.Null);
        Assert.That(party.ReadyCheckReply(leader, id, true), Is.EqualTo(PartyError.s_party_err_not_found));
        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote!.Id, Is.GreaterThan(id));

        // The kick vote's timer, run late, leaves the new ready check alone.
        lookup.VoteTimers[0]();
        Assert.That(party.Party.Vote, Is.Not.Null);
    }

    // A member who leaves during a ready check is taken off it: once everyone left has answered, the check ends
    // instead of running out its time.
    [Test]
    public void ReadyCheckEndsWhenTheLastUnansweredMemberLeaves() {
        PartyManager party = Party(3);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();

        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.none));
        int id = party.Party.Vote!.Id;
        Assert.That(party.ReadyCheckReply(others[0], id, true), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote, Is.Not.Null);

        Assert.That(party.Leave(others[1]), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote, Is.Null);
        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.none));
    }

    // The same for a member the leader kicks; an answer the member gave is taken off with them.
    [Test]
    public void KickedMemberIsTakenOffTheReadyCheck() {
        PartyManager party = Party(4);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();

        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.none));
        int id = party.Party.Vote!.Id;
        Assert.That(party.ReadyCheckReply(others[0], id, false), Is.EqualTo(PartyError.none));
        Assert.That(party.Kick(leader, others[0]), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote!.Voters, Does.Not.Contain(others[0]));
        Assert.That(party.Party.Vote!.Disapprovals, Does.Not.Contain(others[0]));

        Assert.That(party.ReadyCheckReply(others[1], id, true), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote, Is.Not.Null);
        Assert.That(party.Kick(leader, others[2]), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote, Is.Null);
    }

    // A kick vote whose target leaves ends, so the party can vote again.
    [Test]
    public void KickVoteEndsWhenItsTargetLeaves() {
        PartyManager party = Party(4);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();

        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.none));
        Assert.That(party.Leave(others[2]), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote, Is.Not.Null);
        Assert.That(party.Leave(others[1]), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote, Is.Null);
        Assert.That(party.StartReadyCheck(leader), Is.EqualTo(PartyError.none));
    }

    // Only a voter's answer to this vote counts: the client sends the vote's number (partyvotecli.cpp:168-175), and a
    // kick vote's target never gets the vote.
    [Test]
    public void KickVoteCountsOnlyAVotersAnswerToThisVote() {
        PartyManager party = Party(4);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();

        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.none));
        int id = party.Party.Vote!.Id;
        Assert.That(party.ReadyCheckReply(others[1], id, true), Is.EqualTo(PartyError.none));
        Assert.That(party.ReadyCheckReply(others[2], 0, true), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote!.Approvals, Is.EqualTo(new[] { others[0] }));
        Assert.That(party.Party.Members.ContainsKey(others[1]), Is.True);

        Assert.That(party.ReadyCheckReply(others[2], id, true), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Members.ContainsKey(others[1]), Is.False);
    }

    // A member's menu offers the kick vote on the leader too (uipartydialog.cpp:2949-2953): once it passes the party
    // is handed over and the old leader removed.
    [Test]
    public void PassedKickVoteAgainstTheLeaderHandsOverAndKicks() {
        PartyManager party = Party(4);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();

        Assert.That(party.VoteKick(others[0], leader), Is.EqualTo(PartyError.none));
        Assert.That(party.ReadyCheckReply(others[1], party.Party.Vote!.Id, true), Is.EqualTo(PartyError.none));

        Assert.That(party.Party.Members.ContainsKey(leader), Is.False);
        Assert.That(party.Party.LeaderCharacterId, Is.Not.EqualTo(leader));
        Assert.That(party.Party.Members.ContainsKey(party.Party.LeaderCharacterId), Is.True);
        Assert.That(party.Party.Vote, Is.Null);
    }

    // A kick vote that can no longer pass ends at once, so the party can vote again before its time runs out.
    [Test]
    public void KickVoteThatCanNoLongerPassEndsAtOnce() {
        PartyManager party = Party(4);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();

        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.none));
        int id = party.Party.Vote!.Id;
        Assert.That(party.ReadyCheckReply(leader, id, false), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote, Is.Not.Null);
        Assert.That(party.ReadyCheckReply(others[2], id, false), Is.EqualTo(PartyError.none));

        Assert.That(party.Party.Vote, Is.Null);
        Assert.That(party.Party.Members.ContainsKey(others[1]), Is.True);
        lookup.Now += PartyManager.KickVoteWait;
        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.none));
    }

    // A member whose kick vote removed no one waits before the next one; the others may start theirs. Before, one
    // member could open a vote again as soon as the last one failed.
    [Test]
    public void KickVoteAfterAFailedOneWaits() {
        PartyManager party = Party(4);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();
        void Fail() {
            int id = party.Party.Vote!.Id;
            foreach (long voter in party.Party.Vote.Voters.ToArray()) {
                if (party.Party.Vote != null && !party.Party.Vote.Approvals.Contains(voter)) {
                    party.ReadyCheckReply(voter, id, false);
                }
            }
            Assert.That(party.Party.Vote, Is.Null);
        }

        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.none));
        Fail();
        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.s_party_err_vote_cooldown));
        Assert.That(party.VoteKick(others[0], others[2]), Is.EqualTo(PartyError.s_party_err_vote_cooldown), "another target waits too");
        Assert.That(party.Party.Vote, Is.Null);

        Assert.That(party.VoteKick(others[2], others[1]), Is.EqualTo(PartyError.none), "another member's first vote");
        Fail();

        lookup.Now += PartyManager.KickVoteWait - TimeSpan.FromSeconds(1);
        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.s_party_err_vote_cooldown));
        lookup.Now += TimeSpan.FromSeconds(1);
        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.none));

        // The waits that are over are not kept.
        var starts = (System.Collections.IDictionary) typeof(PartyManager)
            .GetField("kickVoteStarts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(party)!;
        Assert.That(starts.Keys, Is.EqualTo(new[] { others[0] }));
    }

    // A vote that removed its target leaves no wait: the next one may start at once.
    [Test]
    public void KickVoteAfterAPassedOneStartsAtOnce() {
        PartyManager party = Party(5);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();

        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.none));
        int id = party.Party.Vote!.Id;
        foreach (long voter in party.Party.Vote.Voters.ToArray()) {
            if (party.Party.Vote != null && voter != others[0]) {
                party.ReadyCheckReply(voter, id, true);
            }
        }
        Assert.That(party.Party.Members.ContainsKey(others[1]), Is.False);

        Assert.That(party.VoteKick(others[0], others[2]), Is.EqualTo(PartyError.none));
    }

    // The same when a voter leaves: it is taken off the kick vote, and a vote left unable to pass ends.
    [Test]
    public void KickVoteEndsWhenAVoterLeavesItUnableToPass() {
        PartyManager party = Party(4);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();

        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.none));
        Assert.That(party.ReadyCheckReply(leader, party.Party.Vote!.Id, false), Is.EqualTo(PartyError.none));
        Assert.That(party.Leave(others[2]), Is.EqualTo(PartyError.none));

        Assert.That(party.Party.Vote, Is.Null);
        Assert.That(party.Party.Members.ContainsKey(others[1]), Is.True);
    }

    // An offline member is not a kick vote's voter: they never get the vote. The online voters' no ends it at once.
    [Test]
    public void KickVoteSkipsOfflineVotersAndEndsWhenOnlineVotersReject() {
        PartyManager party = Party(4);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();
        party.Party.Members[others[2]].Info.Channel = -1;

        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote!.Voters, Is.EquivalentTo(new[] { others[0], leader }));
        Assert.That(party.Party.Vote!.VotesNeeded, Is.EqualTo(2));
        Assert.That(party.ReadyCheckReply(leader, party.Party.Vote!.Id, false), Is.EqualTo(PartyError.none));

        Assert.That(party.Party.Vote, Is.Null);
        Assert.That(party.Party.Members.ContainsKey(others[1]), Is.True);
    }

    // With the starter the only online voter the vote could never be answered: it is refused.
    [Test]
    public void KickVoteWithOnlyOneOnlineVoterIsRefused() {
        PartyManager party = Party(4);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();
        party.Party.Members[leader].Info.Channel = -1;
        party.Party.Members[others[2]].Info.Channel = -1;

        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.s_party_err_vote_need_more_people));
        Assert.That(party.Party.Vote, Is.Null);
    }

    // A voter who logs out without an answer is taken off the vote; a vote left unable to pass ends.
    [Test]
    public void LogoutDropsAnUnansweredKickVoterAndEndsAVoteUnableToPass() {
        PartyManager party = Party(4);
        long leader = party.Party.LeaderCharacterId;
        long[] others = party.Party.Members.Keys.Where(id => id != leader).ToArray();

        Assert.That(party.VoteKick(others[0], others[1]), Is.EqualTo(PartyError.none));
        Assert.That(party.ReadyCheckReply(leader, party.Party.Vote!.Id, false), Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Vote, Is.Not.Null);
        party.Party.Members[others[2]].Info.Channel = -1;
        party.Disband(others[2]);

        Assert.That(party.Party.Vote, Is.Null);
        Assert.That(party.Party.Members.ContainsKey(others[1]), Is.True);
    }

    // Party 0x17, the party finder's Join (partymanager.cpp:774-796).
    private static PartySearch List(PartyManager manager, int size, bool noApproval) {
        manager.Party.Search = new PartySearch(77, "listing", size) {
            PartyId = manager.Party.Id,
            NoApproval = noApproval,
            LeaderName = manager.Party.LeaderName,
        };
        return manager.Party.Search;
    }

    // With approval: the leader gets 0x2c with the joiner's name, the joiner 0x20 with the leader's; nobody joins yet.
    [Test]
    public void AJoinToAListingWithApprovalAsksTheLeader() {
        PartyManager party = Party(2);
        PartySearch search = List(party, 4, noApproval: false);
        PlayerInfo joiner = Player();

        (PartyError error, string leaderName) = lookup.JoinPartySearch(joiner, party.Party.Id, search.Id);
        Assert.Multiple(() => {
            Assert.That(error, Is.EqualTo(PartyError.s_party_request_invite));
            Assert.That(leaderName, Is.EqualTo(Leader(party).Name));
            Assert.That(lookup.JoinRequests, Is.EqualTo(new[] { (Leader(party).CharacterId, joiner.Name) }));
            Assert.That(party.Party.Members, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public void AJoinToAListingWithoutApprovalJoins() {
        PartyManager party = Party(1);
        PartySearch search = List(party, 4, noApproval: true);
        PlayerInfo joiner = Player();

        Assert.That(lookup.JoinPartySearch(joiner, party.Party.Id, search.Id).Error, Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Members.ContainsKey(joiner.CharacterId), Is.True);
        Assert.That(lookup.JoinRequests, Is.Empty);
    }

    // The listing gone, changed or full meanwhile: its own error, and the leader is not asked.
    [Test]
    public void AJoinToAListingGoneOrFullMeanwhileIsRefused() {
        PartyManager party = Party(2);
        PartySearch search = List(party, 3, noApproval: false);

        Assert.Multiple(() => {
            Assert.That(lookup.JoinPartySearch(Player(), 999999, search.Id).Error, Is.EqualTo(PartyError.s_party_err_not_found));
            Assert.That(lookup.JoinPartySearch(Player(), party.Party.Id, search.Id + 1).Error, Is.EqualTo(PartyError.s_party_err_wrong_recruit));
        });
        Assert.That(party.Join(Player()), Is.EqualTo(PartyError.none));
        Assert.That(lookup.JoinPartySearch(Player(), party.Party.Id, search.Id).Error, Is.EqualTo(PartyError.s_party_err_full_limit_player));
        party.Party.Search = null;
        Assert.That(lookup.JoinPartySearch(Player(), party.Party.Id, search.Id).Error, Is.EqualTo(PartyError.s_party_err_invalid_recruit));

        // The leader went offline: the listing is out of date.
        PartyManager other = Party(2);
        PartySearch otherSearch = List(other, 4, noApproval: false);
        Leader(other).Channel = -1;
        Assert.That(lookup.JoinPartySearch(Player(), other.Party.Id, otherSearch.Id).Error, Is.EqualTo(PartyError.s_party_err_wrong_recruit));
        Assert.That(lookup.JoinRequests, Is.Empty);
    }

    // A player in a party is refused; the client shows s_party_err_already.
    [Test]
    public void AJoinerInAPartyIsRefusedByTheListing() {
        PartyManager party = Party(1);
        PartySearch search = List(party, 4, noApproval: false);
        PartyManager other = Party(2);
        Assert.That(lookup.JoinPartySearch(Leader(other), party.Party.Id, search.Id).Error, Is.EqualTo(PartyError.s_party_err_already));
        Assert.That(lookup.JoinRequests, Is.Empty);
    }

    // The joiner's answer (OnPartyResultMessage, partymanager.cpp:1370): result byte 0x20 and the leader's name;
    // the leader's line (partymanager.cpp:1434): 0x2c and the joiner's name.
    [Test]
    public void TheJoinAnswersAreTheClientsPackets() {
        string Hex(string text) => System.Convert.ToHexString(System.BitConverter.GetBytes((short) text.Length)
            .Concat(System.Text.Encoding.Unicode.GetBytes(text)).ToArray());
        string op = System.Convert.ToHexString(System.BitConverter.GetBytes((short) Maple2.Server.Core.Constants.SendOp.Party));
        Assert.Multiple(() => {
            Assert.That(System.Convert.ToHexString(Maple2.Server.Game.Packets.PartyPacket.Error(PartyError.s_party_request_invite, "Lead").ToArray()),
                Is.EqualTo(op + "00" + "20" + Hex("Lead")));
            Assert.That(System.Convert.ToHexString(Maple2.Server.Game.Packets.PartyPacket.JoinRequest("Asker").ToArray()),
                Is.EqualTo(op + "2C" + Hex("Asker")));
        });
    }

    // A player alone in a party (a listing, a recruit, or a party whose others left) counts as one with no party in the
    // client (CPartyManager::IsInParty is more than one member), which offers them both joins. The own party goes with
    // its listing, recruit and match search. Before, both joins were refused as already in a party.
    [TestCase(true)]
    [TestCase(false)]
    public void AJoinFromAPartyOfOneReplacesIt(bool finder) {
        PartyManager party = Party(2);
        PartyManager own = Party(1);
        PlayerInfo joiner = Leader(own);
        Assert.That(partySearch.Create(own.Party, "own", false, 4, out long ownListing), Is.EqualTo(PartySearchError.none));
        Recruit(joiner, []);
        Assert.That(lookup.DungeonRecruits.Get(own.Party.Id), Is.Not.Null);

        PartyError error;
        if (finder) {
            Assert.That(partySearch.Create(party.Party, "open", true, 10, out long listing), Is.EqualTo(PartySearchError.none));
            error = lookup.JoinPartySearch(joiner, party.Party.Id, listing).Error;
        } else {
            Recruit(Leader(party), []);
            error = lookup.JoinDungeonRecruit(joiner, party.Party.Id, RecruitRoom.Id);
        }

        Assert.That(error, Is.EqualTo(PartyError.none));
        Assert.That(party.Party.Members.ContainsKey(joiner.CharacterId), Is.True);
        Assert.That(lookup.TryGet(own.Party.Id, out _), Is.False);
        Assert.That(lookup.TryGetByCharacter(joiner.CharacterId, out PartyManager? now) ? now!.Party.Id : 0, Is.EqualTo(party.Party.Id));
        Assert.That(partySearch.TryGet(ownListing, out _), Is.False);
        Assert.That(lookup.DungeonRecruits.Get(own.Party.Id), Is.Null);
    }

    [Test]
    public void AJoinFromASearchingPartyOfOneEndsItsSearch() {
        PartyManager party = Party(2);
        PartySearch search = List(party, 4, noApproval: true);
        PartyManager own = Party(1);
        Assert.That(Start(own, new DungeonMatchRoom(100, 1, 4, false)).Outcome, Is.EqualTo(DungeonMatchOutcome.Searching));

        Assert.That(lookup.JoinPartySearch(Leader(own), party.Party.Id, search.Id).Error, Is.EqualTo(PartyError.none));

        Assert.That(lookup.DungeonMatch.IsSearching(own.Party.Id), Is.False);
        Assert.That(lookup.TryGet(own.Party.Id, out _), Is.False);
    }

    // A refused join costs nothing: the own party stays with its listing.
    [TestCase("gone", PartyError.s_party_err_not_found)]
    [TestCase("changed", PartyError.s_party_err_wrong_recruit)]
    [TestCase("closed", PartyError.s_party_err_invalid_recruit)]
    [TestCase("full", PartyError.s_party_err_full_limit_player)]
    [TestCase("leader offline", PartyError.s_party_err_wrong_recruit)]
    [TestCase("own", PartyError.s_party_err_already)]
    public void ARefusedListingJoinKeepsThePartyOfOne(string why, PartyError expected) {
        PartyManager party = Party(2);
        PartySearch search = List(party, why == "full" ? 2 : 4, noApproval: why != "leader offline");
        PartyManager own = Party(1);
        Assert.That(partySearch.Create(own.Party, "own", true, 4, out long ownListing), Is.EqualTo(PartySearchError.none));
        int partyId = party.Party.Id;
        long searchId = search.Id;
        switch (why) {
            case "gone":
                Assert.That(lookup.Disband(partyId), Is.EqualTo(PartyError.none));
                break;
            case "changed":
                searchId++;
                break;
            case "closed":
                party.Party.Search = null;
                break;
            case "leader offline":
                Leader(party).Channel = -1;
                break;
            case "own":
                (partyId, searchId) = (own.Party.Id, ownListing);
                break;
        }

        Assert.That(lookup.JoinPartySearch(Leader(own), partyId, searchId).Error, Is.EqualTo(expected));

        Assert.That(lookup.TryGetByCharacter(Leader(own).CharacterId, out PartyManager? kept) ? kept!.Party.Id : 0, Is.EqualTo(own.Party.Id));
        Assert.That(partySearch.TryGet(ownListing, out _), Is.True);
        Assert.That(lookup.JoinRequests, Is.Empty);
    }

    [Test]
    public void ARefusedRecruitJoinKeepsThePartyOfOne() {
        PartyManager party = Party(2);
        Recruit(Leader(party), [], new DungeonRecruitRoom(200, 50, 0, 4));
        PartyManager own = Party(1);
        PlayerInfo joiner = Leader(own);

        Assert.That(lookup.JoinDungeonRecruit(joiner, party.Party.Id, 201), Is.Not.EqualTo(PartyError.none), "another room");
        Assert.That(lookup.JoinDungeonRecruit(joiner, 999999, 200), Is.EqualTo(PartyError.s_party_err_not_found));
        Assert.That(lookup.JoinDungeonRecruit(joiner, own.Party.Id, 200), Is.EqualTo(PartyError.s_party_err_already), "the own party");
        Assert.That(party.Join(Player()), Is.EqualTo(PartyError.none));
        Assert.That(party.Join(Player()), Is.EqualTo(PartyError.none));
        Assert.That(lookup.JoinDungeonRecruit(joiner, party.Party.Id, 200), Is.Not.EqualTo(PartyError.none), "full");

        Assert.That(lookup.TryGetByCharacter(joiner.CharacterId, out PartyManager? kept) ? kept!.Party.Id : 0, Is.EqualTo(own.Party.Id));
        Assert.That(party.Party.Members.ContainsKey(joiner.CharacterId), Is.False);
    }

    // A listing with approval: the joiner's own party and its listing stay while the leader has not answered.
    [Test]
    public void AJoinThatWaitsForTheLeaderKeepsThePartyOfOne() {
        PartyManager party = Party(2);
        PartySearch search = List(party, 4, noApproval: false);
        PartyManager own = Party(1);
        Assert.That(partySearch.Create(own.Party, "own", true, 4, out long ownListing), Is.EqualTo(PartySearchError.none));

        Assert.That(lookup.JoinPartySearch(Leader(own), party.Party.Id, search.Id).Error, Is.EqualTo(PartyError.s_party_request_invite));

        Assert.That(lookup.JoinRequests, Is.EqualTo(new[] { (Leader(party).CharacterId, Leader(own).Name) }));
        Assert.That(lookup.TryGetByCharacter(Leader(own).CharacterId, out PartyManager? kept) ? kept!.Party.Id : 0, Is.EqualTo(own.Party.Id));
        Assert.That(partySearch.TryGet(ownListing, out _), Is.True);
    }

    // Both threads wait for the step, so the joins run one right after the other in either order.
    private void AtOnce(params Action[] joins) {
        Thread[] threads = joins.Select(join => new Thread(() => join())).ToArray();
        lookup.DungeonMatchStep(() => {
            foreach (Thread thread in threads) {
                thread.Start();
                SpinWait.SpinUntil(() => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0, 5000);
            }
        });
        Assert.That(threads.All(thread => thread.Join(5000)), Is.True);
    }

    // Two players for the last place: one joins, the other keeps their own party.
    [Test]
    public void TwoJoinsForTheLastPlace_OneKeepsItsParty() {
        PartyManager party = Party(2);
        PartySearch search = List(party, 3, noApproval: true);
        PartyManager[] own = [Party(1), Party(1)];
        PlayerInfo[] joiners = own.Select(Leader).ToArray();
        var errors = new PartyError[2];

        AtOnce(() => errors[0] = lookup.JoinPartySearch(joiners[0], party.Party.Id, search.Id).Error,
            () => errors[1] = lookup.JoinPartySearch(joiners[1], party.Party.Id, search.Id).Error);

        Assert.That(errors.Count(error => error == PartyError.none), Is.EqualTo(1));
        Assert.That(party.Party.Members, Has.Count.EqualTo(3));
        int refused = errors[0] == PartyError.none ? 1 : 0;
        Assert.That(party.Party.Members.ContainsKey(joiners[refused].CharacterId), Is.False);
        Assert.That(lookup.TryGetByCharacter(joiners[refused].CharacterId, out PartyManager? kept) ? kept!.Party.Id : 0, Is.EqualTo(own[refused].Party.Id));
        Assert.That(lookup.TryGet(own[1 - refused].Party.Id, out _), Is.False);
    }

    // One player's two joins at once: into one party only.
    [Test]
    public void TwoJoinsOfOnePlayer_JoinOneParty() {
        PartyManager[] parties = [Party(1), Party(1)];
        PartySearch[] searches = parties.Select(party => List(party, 4, noApproval: true)).ToArray();
        PartyManager own = Party(1);
        PlayerInfo joiner = Leader(own);
        var errors = new PartyError[2];

        AtOnce(() => errors[0] = lookup.JoinPartySearch(joiner, parties[0].Party.Id, searches[0].Id).Error,
            () => errors[1] = lookup.JoinPartySearch(joiner, parties[1].Party.Id, searches[1].Id).Error);

        Assert.That(errors, Is.EquivalentTo(new[] { PartyError.none, PartyError.s_party_err_already }));
        Assert.That(parties.Count(party => party.Party.Members.ContainsKey(joiner.CharacterId)), Is.EqualTo(1));
        Assert.That(lookup.TryGet(own.Party.Id, out _), Is.False);
    }
}
