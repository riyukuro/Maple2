using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autofac;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Manager.Field.DesignLab;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// Published projects in the room (DesignLabProjects): publish (the words check, the pace on the room's clock), play
// another account's entry whose author is not online through the same Start, the clear flow's reward and its
// refusals on a published run, rating after the clear (a party member too), reports, a GM's hide and unhide, the
// requests (Ugd subs 0x27-0x2D) and the /designlab commands.
public partial class DesignLabRoomTests {
    private const string Author = "author";

    // Another account's published project (the clear script, one cube). Its author has no session in the game.
    private UgdPublished PublishedByAnother(out TestGameSession author, string script = ClearScript, string name = "Slime Hall") {
        author = new TestGameSession(test.Options);
        using GameStorage.Request db = author.Storage.Context();
        UgdProject project = db.SaveUgdProject(author.AccountId, 0, name, script, [new UgdCube(Cube, -1, -1, 1, 0)], out _)!;
        return db.PublishUgdProject(author.AccountId, project.Id, Author, "Clear the hall.", wall.ToUniversalTime(), out _)!;
    }

    // Another account's character logged in (in no field).
    private TestGameSession LoggedIn() {
        var other = new TestGameSession(test.Options);
        other.Start();
        return other;
    }

    private void PlayPublished(UgdPublished entry) {
        room.WallClock = () => wall;
        Tick(DesignLabRoom.PlayGapMs);
        Assert.That(DesignLabProjects.PlayPublished(test.Session, NoBans, entry.Id, out _), Is.EqualTo(DesignLabProjects.Code.Ok));
    }

    private UgdPublished? Entry(long id) {
        using GameStorage.Request db = test.Session.GameStorage.Context();
        return db.GetUgdPublished(id);
    }

    private static int Listed(TestGameSession who, UgdPublishRules.Sort sort = UgdPublishRules.Sort.Newest) {
        Assert.That(DesignLabProjects.Browse(who.Session, (byte) sort, 0, "", out UgdBrowsePage? page), Is.EqualTo(DesignLabProjects.Code.Ok));
        return page!.Total;
    }

    // Publish: the room's saved project with its description; a banned word in either is refused; one publish an
    // account every PublishGap on the room's wall clock.
    [Test]
    public void Publish_WordsAndPace() {
        Lab();
        room.WallClock = () => wall;
        UgdProject hall = SaveNew("hall");
        UgdProject darn = SaveNew("darn hall");
        Func<string, bool> banned = text => text.Contains("darn");

        DesignLabProjects.Code badText = DesignLabProjects.Publish(test.Session, banned, hall.Id, "a darn run", out _);
        DesignLabProjects.Code badName = DesignLabProjects.Publish(test.Session, banned, darn.Id, "", out _);
        DesignLabProjects.Code ok = DesignLabProjects.Publish(test.Session, banned, hall.Id, "A slime run.", out UgdPublished? published);
        string notices = Notices();
        wall = wall + UgdPublishRules.PublishGap - TimeSpan.FromSeconds(1);
        DesignLabProjects.Code soon = DesignLabProjects.Publish(test.Session, banned, hall.Id, "", out _);
        string soonText = Notices();
        wall += TimeSpan.FromSeconds(1);
        DesignLabProjects.Code again = DesignLabProjects.Publish(test.Session, banned, hall.Id, "", out UgdPublished? republished);

        Assert.Multiple(() => {
            Assert.That(badText, Is.EqualTo(DesignLabProjects.Code.Description));
            Assert.That(badName, Is.EqualTo(DesignLabProjects.Code.Name));
            Assert.That(ok, Is.EqualTo(DesignLabProjects.Code.Ok));
            Assert.That(published!.AuthorName, Is.EqualTo(test.Session.PlayerName));
            Assert.That(published.Description, Is.EqualTo("A slime run."));
            Assert.That(notices, Does.Contain($"Project {hall.Id} (hall) published as {published.Id}, version 1."));
            Assert.That(soon, Is.EqualTo(DesignLabProjects.Code.TooOften));
            Assert.That(soonText, Does.Contain(UgdPublishRules.Message(UgdPublishRules.Error.TooOften)));
            Assert.That(again, Is.EqualTo(DesignLabProjects.Code.Ok));
            Assert.That(republished!.Version, Is.EqualTo(2));
            Assert.That(Entry(published.Id)!.PublishTime, Is.EqualTo(wall.ToUniversalTime()));
        });
    }

    // Publish needs the own room (the outside player gets the room refusal).
    [Test]
    public void Publish_OnlyInTheOwnRoom() {
        Lab();
        UgdProject hall = SaveNew();
        TestGameSession visitor = Visitor(2);

        Assert.That(DesignLabProjects.Publish(visitor.Session, NoBans, hall.Id, "", out _), Is.EqualTo(DesignLabProjects.Code.NotYourLab));
    }

    // Another account's entry, its author offline, plays in the owner's room through Start: its cubes come in, the
    // clear pays the owner and the party member (neither is the author), records their clears and lets both rate.
    [Test]
    public void PlayPublished_OfflineAuthor_ClearPaysAndRates() {
        Lab();
        TestGameSession member = Visitor(2);
        PartyWith(member);
        UgdPublished entry = PublishedByAnother(out TestGameSession author);
        Assert.That(author.Session, Is.Null, "the author has no session in the game");

        PlayPublished(entry);
        string loaded = Notices();
        List<UgdCube> hand = Hand();
        DesignLabProjects.Code before = DesignLabProjects.Rate(member.Session, entry.Id, 5, out _);
        StartClearRun();
        long ownerMeso = Meso(test), memberMeso = Meso(member);
        test.TakeSent();
        member.TakeSent();
        Tick(61_000);
        string ownerLines = NoticesOf(test), memberLines = NoticesOf(member);
        DesignLabProjects.Code ownerRate = DesignLabProjects.Rate(test.Session, entry.Id, 5, out _);
        DesignLabProjects.Code memberRate = DesignLabProjects.Rate(member.Session, entry.Id, 2, out UgdPublished? rated);
        DesignLabProjects.Code again = DesignLabProjects.Rate(member.Session, entry.Id, 4, out _);

        Assert.Multiple(() => {
            Assert.That(loaded, Does.Contain($"Published project {entry.Id} (Slime Hall by {Author}, version 1) loaded: 1 cubes. Start runs it."));
            Assert.That(hand, Is.EqualTo(new[] { new UgdCube(Cube, -1, -1, 1, 0) }));
            Assert.That(room.Project!.AccountId, Is.EqualTo(author.AccountId));
            Assert.That(room.PublishedId, Is.EqualTo(entry.Id));
            Assert.That(before, Is.EqualTo(DesignLabProjects.Code.NotCleared));
            Assert.That(room.Finished, Is.True);
            Assert.That(Meso(test) - ownerMeso, Is.EqualTo(DesignLabRewardRules.Meso), "the owner plays another account's project");
            Assert.That(Meso(member) - memberMeso, Is.EqualTo(DesignLabRewardRules.Meso));
            Assert.That(ownerLines, Does.Contain($"/designlab rate {entry.Id} <score>"));
            Assert.That(memberLines, Does.Contain($"/designlab rate {entry.Id} <score>"));
            Assert.That(ownerRate, Is.EqualTo(DesignLabProjects.Code.Ok));
            Assert.That(memberRate, Is.EqualTo(DesignLabProjects.Code.Ok), "a party member rates outside its own room");
            Assert.That(rated!.RatingCount, Is.EqualTo(2));
            Assert.That(rated.Average100, Is.EqualTo(350));
            Assert.That(again, Is.EqualTo(DesignLabProjects.Code.AlreadyRated));
            Assert.That(Entry(entry.Id)!.Clears, Is.EqualTo(2));
        });
    }

    // The reward on a published run follows the clear flow's rules: the author playing its own entry is not paid and
    // records no clear; a second clear the same day is not paid (and records nothing new); a run under a minute is not
    // paid.
    [Test]
    public void PlayPublished_OwnEntry_NotPaid() {
        Lab();
        room.WallClock = () => wall;
        SaveNew(script: ClearScript);
        Assert.That(DesignLabProjects.Publish(test.Session, NoBans, room.Project!.Id, "", out UgdPublished? own), Is.EqualTo(DesignLabProjects.Code.Ok));
        PlayPublished(own!);
        StartClearRun();
        long meso = Meso(test);
        test.TakeSent();
        Tick(61_000);
        string lines = NoticesOf(test);

        Assert.Multiple(() => {
            Assert.That(room.Finished, Is.True);
            Assert.That(Meso(test), Is.EqualTo(meso));
            Assert.That(lines, Does.Contain(DesignLabRewardRules.Message(DesignLabRewardRules.Refusal.OwnProject)));
            Assert.That(lines, Does.Not.Contain("/designlab rate"));
            Assert.That(Entry(own!.Id)!.Clears, Is.Zero);
        });
    }

    [Test]
    public void PlayPublished_SecondClearSameDay_NotPaid() {
        Lab();
        UgdPublished entry = PublishedByAnother(out _);
        PlayPublished(entry);
        StartClearRun();
        Tick(61_000);
        long paidOnce = Meso(test);
        test.TakeSent();

        wall = wall.AddHours(1);
        StartClearRun();
        Tick(61_000);
        string lines = NoticesOf(test);

        Assert.Multiple(() => {
            Assert.That(Meso(test), Is.EqualTo(paidOnce));
            Assert.That(lines, Does.Contain(DesignLabRewardRules.Message(DesignLabRewardRules.Refusal.AlreadyToday)));
            Assert.That(lines, Does.Not.Contain("/designlab rate"), "the clear is recorded once");
            Assert.That(Entry(entry.Id)!.Clears, Is.EqualTo(1));
        });
    }

    [Test]
    public void PlayPublished_TooFast_NotPaid() {
        Lab();
        UgdPublished entry = PublishedByAnother(out _, "after(59, function() finish('clear') end)");
        PlayPublished(entry);
        StartClearRun();
        long meso = Meso(test);
        test.TakeSent();
        Tick(59_000);
        string lines = NoticesOf(test);

        Assert.Multiple(() => {
            Assert.That(room.Finished, Is.True);
            Assert.That(Meso(test), Is.EqualTo(meso));
            Assert.That(lines, Does.Contain(DesignLabRewardRules.Message(DesignLabRewardRules.Refusal.TooShort)));
        });
    }

    // A held published project is not saved over (the owner's own project is not touched); a load of an own project
    // lets saves through again.
    [Test]
    public void PlayPublished_NotSaved() {
        Lab();
        UgdProject own = SaveNew("mine");
        UgdPublished entry = PublishedByAnother(out TestGameSession author);
        PlayPublished(entry);

        DesignLabProjects.Code save = DesignLabProjects.Save(test.Session, NoBans, 0, "copy", null, out _);
        DesignLabProjects.Code saveOwn = DesignLabProjects.Save(test.Session, NoBans, own.Id, null, null, out _);
        Tick(DesignLabRoom.PlayGapMs);
        DesignLabProjects.Load(test.Session, NoBans, own.Id, out _);
        DesignLabProjects.Code afterLoad = DesignLabProjects.Save(test.Session, NoBans, own.Id, null, null, out _);

        using GameStorage.Request db = test.Session.GameStorage.Context();
        Assert.Multiple(() => {
            Assert.That(save, Is.EqualTo(DesignLabProjects.Code.PublishedHeld));
            Assert.That(saveOwn, Is.EqualTo(DesignLabProjects.Code.PublishedHeld));
            Assert.That(db.ListUgdProjects(test.Session.AccountId).Select(project => project.Name), Is.EqualTo(new[] { "mine" }));
            Assert.That(db.GetUgdProject(author.AccountId, db.ListUgdProjects(author.AccountId).Single().Id)?.Script, Is.EqualTo(ClearScript));
            Assert.That(afterLoad, Is.EqualTo(DesignLabProjects.Code.Ok));
            Assert.That(room.PublishedId, Is.Zero);
        });
    }

    // A hidden entry is played by its author or a GM, nobody else; an unknown one is not found.
    [Test]
    public void PlayPublished_Hidden() {
        Lab();
        UgdPublished entry = PublishedByAnother(out _);
        using (GameStorage.Request db = test.Session.GameStorage.Context()) {
            db.HideUgdPublished(entry.Id, true);
        }
        room.WallClock = () => wall;

        DesignLabProjects.Code player = DesignLabProjects.PlayPublished(test.Session, NoBans, entry.Id, out _);
        Tick(DesignLabRoom.PlayGapMs);
        DesignLabProjects.Code unknown = DesignLabProjects.PlayPublished(test.Session, NoBans, entry.Id + 100, out _);
        Tick(DesignLabRoom.PlayGapMs);
        test.Session.Player.Value.Account.AdminPermissions = AdminPermissions.GameMaster;
        DesignLabProjects.Code gm = DesignLabProjects.PlayPublished(test.Session, NoBans, entry.Id, out _);

        Assert.Multiple(() => {
            Assert.That(player, Is.EqualTo(DesignLabProjects.Code.Hidden));
            Assert.That(unknown, Is.EqualTo(DesignLabProjects.Code.NotFound));
            Assert.That(gm, Is.EqualTo(DesignLabProjects.Code.Ok));
        });
    }

    // Reports from HideReports accounts hide the entry; a GM's unhide lists it again. Hide and unhide need the GM
    // permission (as the GM commands do) and work anywhere.
    [Test]
    public void Report_GmHideUnhide() {
        Lab();
        UgdPublished entry = PublishedByAnother(out TestGameSession author);
        TestGameSession[] reporters = Enumerable.Range(0, UgdPublishRules.HideReports).Select(_ => LoggedIn()).ToArray();
        int before = Listed(test);
        foreach (TestGameSession reporter in reporters) {
            Assert.That(DesignLabProjects.Report(reporter.Session, entry.Id, (byte) UgdPublishRules.Reason.Broken), Is.EqualTo(DesignLabProjects.Code.Ok));
        }
        int afterReports = Listed(test);
        author.Start();
        DesignLabProjects.Code own = DesignLabProjects.Report(author.Session, entry.Id, (byte) UgdPublishRules.Reason.Broken);

        TestGameSession gm = LoggedIn();
        DesignLabProjects.Code notGm = DesignLabProjects.Hide(test.Session, entry.Id, false);
        gm.Session.Player.Value.Account.AdminPermissions = AdminPermissions.GameMaster;
        DesignLabProjects.Code unhide = DesignLabProjects.Hide(gm.Session, entry.Id, false);
        int afterUnhide = Listed(test);
        DesignLabProjects.Code hide = DesignLabProjects.Hide(gm.Session, entry.Id, true);
        int afterHide = Listed(test);
        string gmLines = NoticesOf(gm);

        Assert.Multiple(() => {
            Assert.That(before, Is.EqualTo(1));
            Assert.That(afterReports, Is.Zero);
            Assert.That(own, Is.EqualTo(DesignLabProjects.Code.OwnEntry));
            Assert.That(notGm, Is.EqualTo(DesignLabProjects.Code.NotGm));
            Assert.That(unhide, Is.EqualTo(DesignLabProjects.Code.Ok));
            Assert.That(afterUnhide, Is.EqualTo(1));
            Assert.That(hide, Is.EqualTo(DesignLabProjects.Code.Ok));
            Assert.That(afterHide, Is.Zero);
            Assert.That(Listed(author, UgdPublishRules.Sort.Mine), Is.EqualTo(1), "the author still sees it in its own list");
            Assert.That(gmLines, Does.Contain($"Published project {entry.Id} hidden."));
        });
    }

    // Each published request answers with its sub and code, its payload on Ok.
    [Test]
    public void Requests_Published_AnswerEachSub() {
        Lab();
        room.WallClock = () => wall;
        UgdProject hall = SaveNew(script: ClearScript);
        UgdPublished other = PublishedByAnother(out _);
        test.TakeSent();

        Request(UgdSub.Publish, writer => {
            writer.WriteLong(hall.Id);
            writer.WriteUnicodeString("Mine.");
        });
        List<string> publish = Replies();
        Request(UgdSub.Browse, writer => {
            writer.WriteByte((byte) UgdPublishRules.Sort.Newest);
            writer.WriteInt(0);
            writer.WriteUnicodeString("slime");
        });
        List<string> browse = Replies();
        Request(UgdSub.Browse, writer => {
            writer.WriteByte(99);
            writer.WriteInt(0);
            writer.WriteUnicodeString("");
        });
        List<string> browseUnknown = Replies();
        Tick(DesignLabRoom.PlayGapMs);
        Request(UgdSub.PlayPublished, writer => writer.WriteLong(other.Id));
        List<string> play = Replies();
        Request(UgdSub.Rate, writer => {
            writer.WriteLong(other.Id);
            writer.WriteByte(5);
        });
        List<string> rate = Replies();
        Request(UgdSub.Report, writer => {
            writer.WriteLong(other.Id);
            writer.WriteByte((byte) UgdPublishRules.Reason.Spam);
        });
        List<string> report = Replies();
        UgdPublished mine = Entry(other.Id + 1)!;
        Request(UgdSub.Rate, writer => {
            writer.WriteLong(mine.Id);
            writer.WriteByte(5);
        });
        List<string> rateOwn = Replies();
        Request(UgdSub.Withdraw, writer => writer.WriteLong(mine.Id));
        List<string> withdraw = Replies();
        Request(UgdSub.Hide, writer => {
            writer.WriteLong(other.Id);
            writer.WriteBool(true);
        });
        List<string> hide = Replies();

        string id = Convert.ToHexString(BitConverter.GetBytes(other.Id));
        UgdBrowsePage page;
        using (GameStorage.Request db = test.Session.GameStorage.Context()) {
            page = db.BrowseUgdPublished(test.Session.AccountId, test.Session.CharacterId, UgdPublishRules.Sort.Newest, 0, "slime");
        }
        Assert.Multiple(() => {
            Assert.That(publish, Is.EqualTo(new[] { "1D01" + "2700" + "00" + Convert.ToHexString(BitConverter.GetBytes(mine.Id)) + "01000000" }));
            Assert.That(browse, Is.EqualTo(new[] { Hex(UgdPacket.Browse(DesignLabProjects.Code.Ok, 0, page)) }));
            Assert.That(browse[0], Does.StartWith("1D01" + "2800" + "00" + "00" + "00000000" + "01000000" + "01000000" + id + "01000000"
                + "0A00" + Convert.ToHexString(Encoding.Unicode.GetBytes("Slime Hall"))));
            Assert.That(play, Is.EqualTo(new[] { "1D01" + "2900" + "00" + id + "01000000" }));
            Assert.That(browseUnknown.Single(), Does.StartWith("1D01" + "2800" + "00" + "00"), "an unknown sort is answered as newest");
            Assert.That(rate, Is.EqualTo(new[] { "1D01" + "2A00" + "0D" }), "not cleared");
            Assert.That(rateOwn, Is.EqualTo(new[] { "1D01" + "2A00" + "10" }), "the author's own entry");
            Assert.That(report, Is.EqualTo(new[] { "1D01" + "2B00" + "00" + id }));
            Assert.That(withdraw, Is.EqualTo(new[] { "1D01" + "2C00" + "00" + Convert.ToHexString(BitConverter.GetBytes(mine.Id)) }));
            Assert.That(hide, Is.EqualTo(new[] { "1D01" + "2D00" + "14" }), "not a GM");
        });
    }

    // The browse answer: one entry's fields in order (rated, cleared, hidden in the own list).
    [Test]
    public void Browse_Packet_Fields() {
        var entry = new UgdPublished {
            Id = 7, Version = 2, Name = "ab", Description = "c", AuthorName = "d", CubeCount = 3, ScriptBytes = 4, RatingCount = 2,
            RatingSum = 9, Clears = 5, Hidden = true, Cleared = true, MyScore = 4,
            PublishTime = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc),
        };

        string hex = Hex(UgdPacket.Browse(DesignLabProjects.Code.Ok, 3, new UgdBrowsePage([entry], 11, 1)));

        Assert.That(hex, Is.EqualTo("1D01" + "2800" + "00" + "03" + "01000000" + "0B000000" + "01000000"
            + "0700000000000000" + "02000000" + "0200" + "61006200" + "0100" + "6300" + "0100" + "6400"
            + "03000000" + "04000000" + "02000000" + "C201" + "05000000"
            + Convert.ToHexString(BitConverter.GetBytes(new DateTimeOffset(entry.PublishTime).ToUnixTimeSeconds()))
            + "01" + "01" + "04"));
    }

    // A published request cut short is dropped.
    [Test]
    public void Requests_Published_Short_AreDropped() {
        Lab();
        Request(UgdSub.Publish, writer => writer.WriteLong(1));
        Request(UgdSub.Browse, writer => writer.WriteByte(0));
        Request(UgdSub.PlayPublished, writer => writer.WriteInt(1));
        Request(UgdSub.Rate, writer => writer.WriteLong(1));
        Request(UgdSub.Report, writer => writer.WriteLong(1));
        Request(UgdSub.Withdraw, writer => writer.WriteInt(1));
        Request(UgdSub.Hide, writer => writer.WriteLong(1));

        Assert.That(test.TakeSent(), Is.Empty);
    }

    // A browse page number below 1 is the first page, also the lowest int.
    [Test]
    public void Commands_Browse_LowPageIsTheFirst() {
        Lab();
        var builder = new ContainerBuilder();
        builder.RegisterType<DesignLabCommand>().As<GameCommand>().InstancePerDependency();
        var router = new CommandRouter(test.Session, builder.Build());
        router.RegisterCommands();
        for (int i = 0; i <= UgdPublishRules.PageSize; i++) {
            PublishedByAnother(out _);
        }
        test.TakeSent();

        router.Invoke("designlab browse 0");
        string zero = Notices();
        router.Invoke($"designlab browse {int.MinValue}");
        string lowest = Notices();
        router.Invoke("designlab browse 2");
        string second = Notices();

        Assert.Multiple(() => {
            Assert.That(zero, Does.Contain("Published projects, page 1 of 2"));
            Assert.That(lowest, Does.Contain("Published projects, page 1 of 2"));
            Assert.That(second, Does.Contain("Published projects, page 2 of 2"));
        });
    }

    // The /designlab published commands: publish, browse, play, rate, report, unpublish, hide, unhide.
    [Test]
    public void Commands_Published() {
        Lab();
        room.WallClock = () => wall;
        var builder = new ContainerBuilder();
        builder.RegisterType<DesignLabCommand>().As<GameCommand>().InstancePerDependency();
        var router = new CommandRouter(test.Session, builder.Build());
        router.RegisterCommands();
        UgdProject hall = SaveNew("My Hall", ClearScript);
        UgdPublished other = PublishedByAnother(out _);
        test.TakeSent();

        router.Invoke($"designlab publish {hall.Id} Four slimes.");
        UgdPublished mine = Entry(other.Id + 1)!;
        router.Invoke("designlab browse");
        string newest = Notices();
        router.Invoke("designlab browse mine 1 hall");
        string own = Notices();
        Tick(DesignLabRoom.PlayGapMs);
        router.Invoke($"designlab play {other.Id}");
        long held = room.PublishedId;
        StartClearRun();
        Tick(61_000);
        test.TakeSent();
        router.Invoke($"designlab rate {other.Id} 4");
        string rated = Notices();
        router.Invoke($"designlab report {other.Id} 3");
        string reported = Notices();
        router.Invoke($"designlab hide {other.Id}");
        string notGm = Notices();
        test.Session.Player.Value.Account.AdminPermissions = AdminPermissions.GameMaster;
        router.Invoke($"designlab hide {other.Id}");
        bool hidden = Entry(other.Id)!.Hidden;
        router.Invoke($"designlab unhide {other.Id}");
        bool unhidden = !Entry(other.Id)!.Hidden;
        router.Invoke($"designlab unpublish {mine.Id}");

        Assert.Multiple(() => {
            Assert.That(mine.Description, Is.EqualTo("Four slimes."));
            Assert.That(newest, Does.Contain("Published projects, page 1 of 1 (2):"));
            Assert.That(newest, Does.Contain($"{other.Id} Slime Hall by {Author} v1: 1 cube, no ratings, 0 clears"));
            Assert.That(own, Does.Contain($"{mine.Id} My Hall by {test.Session.PlayerName} v1"));
            Assert.That(own, Does.Not.Contain("Slime Hall"));
            Assert.That(held, Is.EqualTo(other.Id));
            Assert.That(rated, Does.Contain($"You rated published project {other.Id} 4. It has 1 rating, average 4.00."));
            Assert.That(reported, Does.Contain($"Published project {other.Id} reported."));
            Assert.That(notGm, Does.Contain(DesignLabProjects.Message(DesignLabProjects.Code.NotGm)));
            Assert.That(hidden, Is.True);
            Assert.That(unhidden, Is.True);
            Assert.That(Entry(mine.Id), Is.Null, "withdrawn");
        });
    }
}
