using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// Published design lab projects as the storage keeps them (UgdPublishRules, GameStorage.UgdPublished): versions,
// the publish pace, browse (paging, top rated, friends, search, hidden and withdrawn entries), clears and ratings,
// reports and the hide threshold, a GM's hide and unhide, withdraw, and the project slots published entries take.
// Every time is given (a fake clock), none read from the machine.
public class DesignLabPublishTests {
    private const int Cube = 50100001;
    private static readonly DateTime T0 = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    private TestGameSession author = null!;

    [SetUp]
    public void SetUp() {
        author = new TestGameSession();
    }

    // Another account (and its character) in the same database.
    private TestGameSession Other() => new(author.Options);

    private static long Project(TestGameSession who, string name = "hall", string script = "spawn(21000029, 1, 1, 1)") {
        using GameStorage.Request db = who.Storage.Context();
        UgdProject? project = db.SaveUgdProject(who.AccountId, 0, name, script, [new UgdCube(Cube, 1, 2, 3, 0)], out UgdProjectRules.Error error);
        Assert.That(error, Is.EqualTo(UgdProjectRules.Error.None));
        return project!.Id;
    }

    private static UgdPublished Publish(TestGameSession who, long projectId, DateTime now, string description = "") {
        using GameStorage.Request db = who.Storage.Context();
        UgdPublished? published = db.PublishUgdProject(who.AccountId, projectId, "author", description, now, out UgdPublishRules.Error error);
        Assert.That(error, Is.EqualTo(UgdPublishRules.Error.None));
        return published!;
    }

    private static UgdPublishRules.Error TryPublish(TestGameSession who, long projectId, DateTime now, string? description = "") {
        using GameStorage.Request db = who.Storage.Context();
        db.PublishUgdProject(who.AccountId, projectId, "author", description, now, out UgdPublishRules.Error error);
        return error;
    }

    private static UgdBrowsePage Browse(TestGameSession who, UgdPublishRules.Sort sort = UgdPublishRules.Sort.Newest, int page = 0, string search = "") {
        using GameStorage.Request db = who.Storage.Context();
        return db.BrowseUgdPublished(who.AccountId, who.CharacterId, sort, page, search);
    }

    private static bool Clear(TestGameSession who, UgdPublished entry, DateTime now) {
        using GameStorage.Request db = who.Storage.Context();
        return db.RecordUgdClear(entry.Id, entry.Version, who.CharacterId, who.AccountId, now);
    }

    private static UgdPublishRules.Error Rate(TestGameSession who, long id, byte score, out UgdPublished? rated) {
        using GameStorage.Request db = who.Storage.Context();
        return db.RateUgdPublished(id, who.AccountId, who.CharacterId, score, T0, out rated);
    }

    private static UgdPublishRules.Error Report(TestGameSession who, long id, out bool hidden, byte reason = (byte) UgdPublishRules.Reason.Offensive) {
        using GameStorage.Request db = who.Storage.Context();
        return db.ReportUgdPublished(id, who.AccountId, who.CharacterId, reason, T0, out hidden);
    }

    private UgdPublishRules.Error Hide(long id, bool hide) {
        using GameStorage.Request db = author.Storage.Context();
        return db.HideUgdPublished(id, hide);
    }

    private static List<long> Ids(UgdBrowsePage page) => page.Entries.Select(entry => entry.Id).ToList();

    #region publish
    // A publish keeps a snapshot of the saved project: a later save does not change it until the next publish.
    [Test]
    public void Publish_KeepsASnapshot() {
        long project = Project(author, "Slime Hall", "a()");

        UgdPublished published = Publish(author, project, T0, " Clear the hall. ");
        using (GameStorage.Request db = author.Storage.Context()) {
            db.SaveUgdProject(author.AccountId, project, null, "b()", [], out _);
        }
        UgdPublished? played;
        using (GameStorage.Request db = Other().Storage.Context()) {
            played = db.GetUgdPublished(published.Id);
        }

        Assert.Multiple(() => {
            Assert.That(published.Version, Is.EqualTo(1));
            Assert.That(published.Name, Is.EqualTo("Slime Hall"));
            Assert.That(published.Description, Is.EqualTo("Clear the hall."));
            Assert.That(published.AuthorName, Is.EqualTo("author"));
            Assert.That(published.CubeCount, Is.EqualTo(1));
            Assert.That(published.RatingCount, Is.Zero);
            Assert.That(played!.Project!.Script, Is.EqualTo("a()"));
            Assert.That(played.Project.Cubes, Is.EqualTo(new[] { new UgdCube(Cube, 1, 2, 3, 0) }));
            Assert.That(played.Project.AccountId, Is.EqualTo(author.AccountId), "played as the author's project");
            Assert.That(played.Project.Id, Is.Zero, "not a project of the player's account");
        });
    }

    // A republish is a new version of the same entry: its clears and ratings start again, the old ones are gone.
    [Test]
    public void Republish_NewVersion_RatingsStartAgain() {
        TestGameSession player = Other();
        long project = Project(author);
        UgdPublished first = Publish(author, project, T0);
        Assert.That(Clear(player, first, T0), Is.True);
        Assert.That(Rate(player, first.Id, 5, out _), Is.EqualTo(UgdPublishRules.Error.None));

        UgdPublished second = Publish(author, project, T0 + UgdPublishRules.PublishGap);

        Assert.Multiple(() => {
            Assert.That(second.Id, Is.EqualTo(first.Id));
            Assert.That(second.Version, Is.EqualTo(2));
            Assert.That(second.RatingCount, Is.Zero);
            Assert.That(second.Clears, Is.Zero);
            Assert.That(Rate(player, first.Id, 4, out _), Is.EqualTo(UgdPublishRules.Error.NotCleared), "a clear of the old version does not count");
            Assert.That(Clear(player, first, T0), Is.False, "the old version can no longer be cleared");
            Assert.That(Browse(player).Entries.Single().MyScore, Is.Zero);
        });
    }

    // One publish an account every PublishGap (any of its projects); other accounts are not held.
    [Test]
    public void Publish_RateLimit() {
        long one = Project(author, "one");
        long two = Project(author, "two");
        TestGameSession other = Other();
        long theirs = Project(other);
        Publish(author, one, T0);

        Assert.Multiple(() => {
            Assert.That(TryPublish(author, two, T0 + UgdPublishRules.PublishGap - TimeSpan.FromSeconds(1)), Is.EqualTo(UgdPublishRules.Error.TooOften));
            Assert.That(TryPublish(author, one, T0 + TimeSpan.FromMinutes(1)), Is.EqualTo(UgdPublishRules.Error.TooOften), "a republish too");
            Assert.That(TryPublish(other, theirs, T0 + TimeSpan.FromSeconds(1)), Is.EqualTo(UgdPublishRules.Error.None));
            Assert.That(TryPublish(author, two, T0 + UgdPublishRules.PublishGap), Is.EqualTo(UgdPublishRules.Error.None));
        });
    }

    // A withdraw does not reset the pace: the publish time stays on the row.
    [Test]
    public void Publish_RateLimit_KeptAfterWithdraw() {
        long one = Project(author, "one");
        UgdPublished published = Publish(author, one, T0);
        using (GameStorage.Request db = author.Storage.Context()) {
            Assert.That(db.WithdrawUgdPublished(author.AccountId, published.Id), Is.EqualTo(UgdPublishRules.Error.None));
        }

        Assert.That(TryPublish(author, one, T0 + TimeSpan.FromMinutes(5)), Is.EqualTo(UgdPublishRules.Error.TooOften));
    }

    [Test]
    public void Publish_Refusals() {
        long project = Project(author);
        TestGameSession other = Other();

        Assert.Multiple(() => {
            Assert.That(TryPublish(author, project, T0, new string('a', UgdPublishRules.MaxDescriptionLength + 1)), Is.EqualTo(UgdPublishRules.Error.Description));
            Assert.That(TryPublish(author, project, T0, "two\nlines"), Is.EqualTo(UgdPublishRules.Error.Description));
            Assert.That(TryPublish(other, project, T0), Is.EqualTo(UgdPublishRules.Error.NotFound), "another account's project");
            Assert.That(TryPublish(author, project + 100, T0), Is.EqualTo(UgdPublishRules.Error.NotFound));
            Assert.That(TryPublish(author, project, T0, new string('a', UgdPublishRules.MaxDescriptionLength)), Is.EqualTo(UgdPublishRules.Error.None));
        });
    }
    #endregion

    #region browse
    // 23 entries over 5 accounts: pages of 10, newest first; a page past the end is the last one, below 0 the first.
    [Test]
    public void Browse_Paging() {
        var made = new List<long>();
        DateTime now = T0;
        TestGameSession[] accounts = [author, Other(), Other(), Other(), Other()];
        for (int i = 0; i < 23; i++) {
            TestGameSession who = accounts[i % accounts.Length];
            made.Add(Publish(who, Project(who, $"hall {i}"), now).Id);
            now += TimeSpan.FromMinutes(3);
        }
        List<long> newest = made.AsEnumerable().Reverse().ToList();

        UgdBrowsePage first = Browse(author);
        UgdBrowsePage last = Browse(author, page: 2);
        UgdBrowsePage past = Browse(author, page: 9);
        UgdBrowsePage below = Browse(author, page: -4);

        Assert.Multiple(() => {
            Assert.That(first.Total, Is.EqualTo(23));
            Assert.That(Ids(first), Is.EqualTo(newest.Take(10)));
            Assert.That(Ids(Browse(author, page: 1)), Is.EqualTo(newest.Skip(10).Take(10)));
            Assert.That(Ids(last), Is.EqualTo(newest.Skip(20)));
            Assert.That(past.Page, Is.EqualTo(2));
            Assert.That(Ids(past), Is.EqualTo(Ids(last)));
            Assert.That(below.Page, Is.Zero);
            Assert.That(Browse(author, UgdPublishRules.Sort.Mine).Total, Is.EqualTo(5));
        });
    }

    // Top rated weighs the average toward 3 (PriorCount ratings of PriorScore): one 5 ranks below four 5s and below
    // many 4s; an entry with no rating sits at 3.
    [Test]
    public void Browse_TopRated() {
        TestGameSession[] players = Enumerable.Range(0, 6).Select(_ => Other()).ToArray();
        TestGameSession b = Other(), c = Other(), d = Other();
        UgdPublished oneFive = Publish(author, Project(author, "one five"), T0);
        UgdPublished fourFives = Publish(b, Project(b, "four fives"), T0);
        UgdPublished sixFours = Publish(c, Project(c, "six fours"), T0);
        UgdPublished none = Publish(d, Project(d, "no rating"), T0);
        void Score(UgdPublished entry, IEnumerable<TestGameSession> who, byte score) {
            foreach (TestGameSession player in who) {
                Assert.That(Clear(player, entry, T0), Is.True);
                Assert.That(Rate(player, entry.Id, score, out _), Is.EqualTo(UgdPublishRules.Error.None));
            }
        }
        Score(oneFive, players.Take(1), 5);
        Score(fourFives, players.Take(4), 5);
        Score(sixFours, players, 4);

        UgdBrowsePage top = Browse(author, UgdPublishRules.Sort.TopRated);

        Assert.Multiple(() => {
            // (20+15)/9 = 3.89, (24+15)/11 = 3.55, (5+15)/6 = 3.33, 15/5 = 3.
            Assert.That(Ids(top), Is.EqualTo(new[] { fourFives.Id, sixFours.Id, oneFive.Id, none.Id }));
            Assert.That(top.Entries[0].Average100, Is.EqualTo(500), "the listed average is the plain one");
            Assert.That(top.Entries[1].Average100, Is.EqualTo(400));
            Assert.That(top.Entries[3].Average100, Is.Zero);
        });
    }

    // Friends: the entries of the accounts of the character's accepted buddies; not a request, not the own account.
    [Test]
    public void Browse_Friends() {
        TestGameSession friend = Other(), asked = Other(), stranger = Other();
        UgdPublished friends = Publish(friend, Project(friend), T0);
        Publish(asked, Project(asked), T0);
        Publish(stranger, Project(stranger), T0);
        Publish(author, Project(author), T0);
        using (var context = new Ms2Context(author.Options)) {
            context.Buddy.Add(new Maple2.Database.Model.Buddy { OwnerId = author.CharacterId, BuddyId = friend.CharacterId, Type = BuddyType.Default, Message = "" });
            context.Buddy.Add(new Maple2.Database.Model.Buddy { OwnerId = author.CharacterId, BuddyId = asked.CharacterId, Type = BuddyType.OutRequest, Message = "" });
            context.Buddy.Add(new Maple2.Database.Model.Buddy { OwnerId = author.CharacterId, BuddyId = author.CharacterId, Type = BuddyType.Default, Message = "" });
            context.SaveChanges();
        }

        Assert.Multiple(() => {
            Assert.That(Ids(Browse(author, UgdPublishRules.Sort.Friends)), Is.EqualTo(new[] { friends.Id }));
            Assert.That(Browse(stranger, UgdPublishRules.Sort.Friends).Total, Is.Zero, "buddies are the asking character's");
        });
    }

    // Search: part of the name, any case.
    [Test]
    public void Browse_Search() {
        TestGameSession other = Other();
        UgdPublished slime = Publish(author, Project(author, "Slime Hall"), T0);
        UgdPublished slimes = Publish(other, Project(other, "Two SLIMES"), T0);
        TestGameSession third = Other();
        Publish(third, Project(third, "Tower"), T0);

        Assert.Multiple(() => {
            Assert.That(Ids(Browse(author, search: UgdPublishRules.Search(" slime ")!)), Is.EquivalentTo(new[] { slime.Id, slimes.Id }));
            Assert.That(Browse(author, search: "hall").Total, Is.EqualTo(1));
            Assert.That(Browse(author, search: "castle").Total, Is.Zero);
            Assert.That(UgdPublishRules.Search(new string('a', UgdPublishRules.MaxSearchLength + 1)), Is.Null);
        });
    }

    // A hidden entry is listed nowhere but in its author's own list (marked); a withdrawn one nowhere at all.
    [Test]
    public void Browse_HiddenAndWithdrawn_NotListed() {
        TestGameSession player = Other();
        UgdPublished hidden = Publish(author, Project(author, "hidden hall"), T0);
        UgdPublished shown = Publish(player, Project(player, "shown hall"), T0);
        UgdPublished withdrawn = Publish(player, Project(player, "gone hall"), T0 + UgdPublishRules.PublishGap);
        Assert.That(Hide(hidden.Id, true), Is.EqualTo(UgdPublishRules.Error.None));
        using (GameStorage.Request db = player.Storage.Context()) {
            Assert.That(db.WithdrawUgdPublished(player.AccountId, withdrawn.Id), Is.EqualTo(UgdPublishRules.Error.None));
        }
        using (var context = new Ms2Context(author.Options)) {
            context.Buddy.Add(new Maple2.Database.Model.Buddy { OwnerId = player.CharacterId, BuddyId = author.CharacterId, Type = BuddyType.Default, Message = "" });
            context.SaveChanges();
        }

        Assert.Multiple(() => {
            Assert.That(Ids(Browse(player)), Is.EqualTo(new[] { shown.Id }));
            Assert.That(Ids(Browse(player, UgdPublishRules.Sort.TopRated)), Is.EqualTo(new[] { shown.Id }));
            Assert.That(Browse(player, UgdPublishRules.Sort.Friends).Total, Is.Zero);
            Assert.That(Browse(player, search: "hidden").Total, Is.Zero);
            Assert.That(Ids(Browse(player, UgdPublishRules.Sort.Mine)), Is.EqualTo(new[] { shown.Id }));
            Assert.That(Browse(author, UgdPublishRules.Sort.Mine).Entries.Single().Hidden, Is.True);
            Assert.That(Browse(author).Total, Is.EqualTo(1), "its own hidden entry is not in the author's Newest either");
        });
        using (GameStorage.Request db = player.Storage.Context()) {
            Assert.That(db.GetUgdPublished(withdrawn.Id), Is.Null);
            Assert.That(db.GetUgdPublished(hidden.Id)!.Hidden, Is.True, "the caller decides who plays a hidden one");
        }
    }
    #endregion

    #region clears and ratings
    // Rating needs a clear of the current version, once per character; the author's own account records no clear.
    [Test]
    public void Rate_OnlyAfterAClear_OncePerCharacter() {
        TestGameSession player = Other(), second = Other();
        UgdPublished entry = Publish(author, Project(author), T0);

        UgdPublishRules.Error before = Rate(player, entry.Id, 4, out _);
        bool cleared = Clear(player, entry, T0);
        bool again = Clear(player, entry, T0);
        UgdPublishRules.Error rated = Rate(player, entry.Id, 4, out UgdPublished? afterFirst);
        UgdPublishRules.Error twice = Rate(player, entry.Id, 5, out _);
        Clear(second, entry, T0);
        Rate(second, entry.Id, 1, out UgdPublished? afterSecond);

        Assert.Multiple(() => {
            Assert.That(before, Is.EqualTo(UgdPublishRules.Error.NotCleared));
            Assert.That(cleared, Is.True);
            Assert.That(again, Is.False, "one clear row a character");
            Assert.That(rated, Is.EqualTo(UgdPublishRules.Error.None));
            Assert.That(afterFirst!.RatingCount, Is.EqualTo(1));
            Assert.That(afterFirst.Average100, Is.EqualTo(400));
            Assert.That(twice, Is.EqualTo(UgdPublishRules.Error.AlreadyRated));
            Assert.That(afterSecond!.RatingCount, Is.EqualTo(2));
            Assert.That(afterSecond.Average100, Is.EqualTo(250));
            Assert.That(Clear(author, entry, T0), Is.False, "the author's own account");
            Assert.That(Rate(author, entry.Id, 5, out _), Is.EqualTo(UgdPublishRules.Error.OwnEntry));
            Assert.That(Browse(player).Entries.Single().MyScore, Is.EqualTo(4));
            Assert.That(Browse(player).Entries.Single().Clears, Is.EqualTo(2));
        });
    }

    [TestCase(0)]
    [TestCase(6)]
    public void Rate_ScoreOutOfRange(int score) {
        TestGameSession player = Other();
        UgdPublished entry = Publish(author, Project(author), T0);
        Clear(player, entry, T0);

        Assert.That(Rate(player, entry.Id, (byte) score, out _), Is.EqualTo(UgdPublishRules.Error.Score));
    }
    #endregion

    #region reports and hiding
    // HideReports distinct accounts hide the entry; one account reports once; the author cannot report its own.
    [Test]
    public void Report_HidesAtTheThreshold() {
        TestGameSession[] players = Enumerable.Range(0, UgdPublishRules.HideReports).Select(_ => Other()).ToArray();
        UgdPublished entry = Publish(author, Project(author), T0);
        var hiddenAfter = new List<bool>();

        foreach (TestGameSession player in players) {
            Assert.That(Report(player, entry.Id, out bool hidden), Is.EqualTo(UgdPublishRules.Error.None));
            hiddenAfter.Add(hidden);
        }

        Assert.Multiple(() => {
            Assert.That(hiddenAfter, Is.EqualTo(Enumerable.Repeat(false, UgdPublishRules.HideReports - 1).Append(true)));
            Assert.That(Report(Other(), entry.Id, out bool hiddenAgain), Is.EqualTo(UgdPublishRules.Error.None));
            Assert.That(hiddenAgain, Is.False, "a report on an entry hidden already does not hide it");
            Assert.That(Report(players[0], entry.Id, out _), Is.EqualTo(UgdPublishRules.Error.AlreadyReported));
            Assert.That(Report(author, entry.Id, out _), Is.EqualTo(UgdPublishRules.Error.OwnEntry));
            Assert.That(Report(Other(), entry.Id, out _, 0), Is.EqualTo(UgdPublishRules.Error.Reason));
            Assert.That(Report(Other(), entry.Id, out _, 6), Is.EqualTo(UgdPublishRules.Error.Reason));
            Assert.That(Browse(players[0]).Total, Is.Zero);
        });
    }

    // A second report from the same account does not count toward the threshold.
    [Test]
    public void Report_SameAccountTwice_CountsOnce() {
        TestGameSession player = Other();
        UgdPublished entry = Publish(author, Project(author), T0);
        Report(player, entry.Id, out _);
        Report(player, entry.Id, out _);
        Report(Other(), entry.Id, out bool hidden);

        Assert.That(hidden, Is.False);
    }

    // A GM's hide and unhide: an unhide marks the reports reviewed, so it takes HideReports new reports to hide again.
    // The author cannot withdraw a hidden entry, nor clear its reports by a republish.
    [Test]
    public void Hide_Unhide() {
        UgdPublished entry = Publish(author, Project(author), T0);
        TestGameSession reporter = Other();
        Report(reporter, entry.Id, out _);

        UgdPublishRules.Error hide = Hide(entry.Id, true);
        Report(Other(), entry.Id, out bool reportedWhileHidden);
        int listedHidden = Browse(reporter).Total;
        UgdPublishRules.Error withdraw;
        using (GameStorage.Request db = author.Storage.Context()) {
            withdraw = db.WithdrawUgdPublished(author.AccountId, entry.Id);
        }
        UgdPublished republished = Publish(author, entry.ProjectId, T0 + UgdPublishRules.PublishGap);
        int listedRepublished = Browse(reporter).Total;
        UgdPublishRules.Error unhide = Hide(entry.Id, false);
        int listedUnhidden = Browse(reporter).Total;
        Report(Other(), entry.Id, out bool hiddenAgain1);
        Report(Other(), entry.Id, out bool hiddenAgain2);
        Report(Other(), entry.Id, out bool hiddenAgain3);

        Assert.Multiple(() => {
            Assert.That(hide, Is.EqualTo(UgdPublishRules.Error.None));
            Assert.That(reportedWhileHidden, Is.False, "a report on a GM-hidden entry does not hide it");
            Assert.That(listedHidden, Is.Zero);
            Assert.That(withdraw, Is.EqualTo(UgdPublishRules.Error.Hidden));
            Assert.That(republished.Hidden, Is.True, "a republish keeps it hidden");
            Assert.That(listedRepublished, Is.Zero);
            Assert.That(unhide, Is.EqualTo(UgdPublishRules.Error.None));
            Assert.That(listedUnhidden, Is.EqualTo(1));
            Assert.That(hiddenAgain1 || hiddenAgain2, Is.False, "the reviewed report no longer counts");
            Assert.That(hiddenAgain3, Is.True);
            Assert.That(Hide(entry.Id + 100, true), Is.EqualTo(UgdPublishRules.Error.NotFound));
        });
    }
    #endregion

    #region withdraw and slots
    // Withdraw: the author's own live entry only; it is listed nowhere and its payload is dropped; a republish of the
    // project brings it back.
    [Test]
    public void Withdraw() {
        TestGameSession other = Other();
        UgdPublished entry = Publish(author, Project(author), T0);
        UgdPublishRules.Error notTheirs, own, twice;
        using (GameStorage.Request db = other.Storage.Context()) {
            notTheirs = db.WithdrawUgdPublished(other.AccountId, entry.Id);
        }
        using (GameStorage.Request db = author.Storage.Context()) {
            own = db.WithdrawUgdPublished(author.AccountId, entry.Id);
            twice = db.WithdrawUgdPublished(author.AccountId, entry.Id);
        }
        int listed = Browse(author, UgdPublishRules.Sort.Mine).Total;
        UgdPublished back = Publish(author, entry.ProjectId, T0 + UgdPublishRules.PublishGap);

        Assert.Multiple(() => {
            Assert.That(notTheirs, Is.EqualTo(UgdPublishRules.Error.NotFound));
            Assert.That(own, Is.EqualTo(UgdPublishRules.Error.None));
            Assert.That(twice, Is.EqualTo(UgdPublishRules.Error.NotFound));
            Assert.That(listed, Is.Zero);
            Assert.That(back.Id, Is.EqualTo(entry.Id));
            Assert.That(back.Version, Is.EqualTo(2));
            Assert.That(Browse(other).Total, Is.EqualTo(1));
        });
    }

    // A published entry whose project was deleted keeps taking a project slot until it is withdrawn.
    [Test]
    public void Slots_PublishedEntriesCount() {
        var projects = Enumerable.Range(0, UgdProjectRules.MaxProjects).Select(i => Project(author, $"p{i}")).ToList();
        UgdPublished entry = Publish(author, projects[0], T0);
        UgdProjectRules.Error full, freed;
        using (GameStorage.Request db = author.Storage.Context()) {
            Assert.That(db.DeleteUgdProject(author.AccountId, projects[0]), Is.EqualTo(UgdProjectRules.Error.None));
            db.SaveUgdProject(author.AccountId, 0, "sixth", "", [], out full);
            Assert.That(db.WithdrawUgdPublished(author.AccountId, entry.Id), Is.EqualTo(UgdPublishRules.Error.None));
            db.SaveUgdProject(author.AccountId, 0, "sixth", "", [], out freed);
        }

        Assert.Multiple(() => {
            Assert.That(full, Is.EqualTo(UgdProjectRules.Error.Full));
            Assert.That(freed, Is.EqualTo(UgdProjectRules.Error.None));
        });
    }
    #endregion
}
