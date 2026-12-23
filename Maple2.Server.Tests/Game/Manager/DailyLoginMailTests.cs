using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Manager;

// The daily login mail (DailyLoginReward): the row's items in one system mail with the row's text, once a day.
public class DailyLoginMailTests {
    private const int EventId = 7301;
    private const int MailText = 171228005;
    private const int Ticket = 20000011;
    private const int Bonus = 20000012;

    private static TestGameSession Test(int minLevel = 0) {
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(Ticket), TestGameSession.Metadata(Bonus));
        test.AddEvent(EventId, GameEventType.DailyLoginReward, new DailyLoginReward(MailText, [
            new RewardItem(Ticket, 1, 15),
            new RewardItem(Bonus, 1, 1),
        ], minLevel));
        return test;
    }

    // The account's stored values of the event.
    private static Dictionary<GameEventUserValueType, string> StoredAccountValues(TestGameSession test) {
        using var db = test.Storage.Context();
        return db.GetAccountEventValues(test.AccountId).Where(value => value.EventId == EventId)
            .ToDictionary(value => value.Type, value => value.Value);
    }

    private static void StoreAccountMark(TestGameSession test, long expiry) {
        var mark = new GameEventUserValue(GameEventUserValueType.DailyLoginRewardGiven, expiry, EventId);
        mark.SetValue("1");
        using var db = test.Storage.Context();
        Assert.That(db.SaveAccountEventValues(test.AccountId, [mark]), Is.True);
    }

    // A clock that steps through `times`, one a read, and stays at the last.
    private static Func<DateTime> Steps(params DateTime[] times) {
        var queue = new Queue<DateTime>(times);
        return () => queue.Count > 1 ? queue.Dequeue() : queue.Peek();
    }

    // The last millisecond of today, then midnight and the seconds after it.
    private static DateTime[] AcrossMidnight() {
        DateTime midnight = DateTime.Today.AddDays(1);
        return [midnight.AddMilliseconds(-1), .. Enumerable.Range(0, 8).Select(second => midnight.AddSeconds(second))];
    }

    private static (string Content, int[] Items, int Amount)[] Mails(TestGameSession test) {
        using var context = new Ms2Context(test.Options);
        long[] mailIds = context.Mail.Where(mail => mail.ReceiverId == test.CharacterId).Select(mail => mail.Id).ToArray();
        using var db = test.Storage.Context();
        return mailIds.Select(id => db.GetMail(id, test.CharacterId)!)
            .Select(mail => (mail.Content, mail.Items.Select(item => item.Id).OrderBy(id => id).ToArray(), mail.Items.Sum(item => item.Amount)))
            .ToArray();
    }

    [Test]
    public void DailyLoginReward_MailsTheItemsOnceADay() {
        TestGameSession test = Test();
        GameSession session = test.Start();

        session.GameEvent.Update(1000);
        session.GameEvent.Update(5000);

        Assert.That(Mails(test), Is.EqualTo(new[] { (MailText.ToString(), new[] { Ticket, Bonus }, 16) }));
        // The day's mark is stored with the mail, not at logout, and for the account, not the character.
        Assert.That(StoredAccountValues(test).GetValueOrDefault(GameEventUserValueType.DailyLoginRewardGiven), Is.EqualTo("1"));
        Assert.That(test.StoredEventValues(EventId), Is.Empty);
        Assert.That(test.Errors, Is.Empty);
    }

    // A save that writes a new mail fails, as a database that refused it.
    private static bool NewMail(Microsoft.EntityFrameworkCore.DbContext context) =>
        context.ChangeTracker.Entries().Any(entry => entry.State == Microsoft.EntityFrameworkCore.EntityState.Added && entry.Entity.GetType().Name == "Mail");

    // A day's mail that is not stored leaves the day unmarked (one transaction, EventClaim.Mail); the next step
    // mails it once. Before, the mark was stored first and the mail lost.
    [Test]
    public void DailyLoginReward_NotStored_MailedAfterTheWait() {
        TestGameSession test = Test();
        GameSession session = test.Start();
        DateTime start = DateTime.Today.AddHours(12);
        DateTime now = start;
        session.GameEvent.Clock = () => now;

        int attempts = 0;
        test.FailSave = context => NewMail(context) && ++attempts > 0;
        session.GameEvent.Update(1000);
        Assert.That(Mails(test), Is.Empty);
        Assert.That(StoredAccountValues(test), Is.Empty);
        // The steps within the wait try no store.
        now = start.AddSeconds(GameEventManager.ClaimRetryFirst - 1);
        session.GameEvent.Update(2000);
        Assert.That(attempts, Is.EqualTo(1));
        test.FailSave = null;

        now = start.AddSeconds(GameEventManager.ClaimRetryFirst);
        session.GameEvent.Update(3000);
        session.GameEvent.Update(4000);
        Assert.That(Mails(test), Has.Length.EqualTo(1));
        Assert.That(StoredAccountValues(test).GetValueOrDefault(GameEventUserValueType.DailyLoginRewardGiven), Is.EqualTo("1"));
    }

    // Today's account mark stored before a restart, by this character or another of the account: the next login
    // does not mail again.
    [Test]
    public void DailyLoginReward_StoredAccountMark_NoSecondMail() {
        TestGameSession test = Test();
        StoreAccountMark(test, GameEventManager.DtRewardExpiry(DateTime.Now));
        GameSession session = test.Start();

        session.GameEvent.Update(1000);

        Assert.That(Mails(test), Is.Empty);
        Assert.That(test.Errors, Is.Empty);
    }

    // A step at the day's last millisecond that reads the clock again after midnight would find the day's mark
    // run out, mail, and store the new mark with the old day's end; the next step would mail again. One clock read
    // a step: the old day's mark holds, then midnight mails the new day once.
    [Test]
    public void DailyLoginReward_AcrossMidnight_OneMailForTheNewDay() {
        TestGameSession test = Test();
        DateTime[] times = AcrossMidnight();
        StoreAccountMark(test, GameEventManager.DtRewardExpiry(times[0]));
        GameSession session = test.Start();
        session.GameEvent.Clock = Steps(times);

        for (int step = 1; step <= 4; step++) {
            session.GameEvent.Update(step * 1000);
        }

        Assert.That(Mails(test), Has.Length.EqualTo(1));
        Assert.That(test.Errors, Is.Empty);
    }

    // value3's first field is the lowest level that gets the mail: below it nothing is mailed nor marked, so the
    // mail comes on the step after the level is reached.
    [Test]
    public void DailyLoginReward_BelowTheLevel_NoMailUntilReached() {
        TestGameSession test = Test(minLevel: 10);
        GameSession session = test.Start();
        session.Player.Value.Character.Level = 9;

        session.GameEvent.Update(1000);
        Assert.That(Mails(test), Is.Empty);
        Assert.That(StoredAccountValues(test), Is.Empty);

        session.Player.Value.Character.Level = 10;
        session.GameEvent.Update(2000);
        Assert.That(Mails(test), Has.Length.EqualTo(1));
        Assert.That(test.Errors, Is.Empty);
    }

    // The client has no class for the event: the event list leaves it out.
    [Test]
    public void DailyLoginReward_NotSentToClient() {
        GameSession session = Test().Start();

        Assert.That(session.FindEvent(GameEventType.DailyLoginReward).Single().SentToClient, Is.False);
    }

    // value1 the mail text, value2 the items: a row with an unreadable item keeps the others, one without items is
    // not read.
    [Test]
    public void DailyLoginReward_IngestReadsTheItems() {
        Assert.That(ServerTableMapper.ReadDailyLoginReward("170928009", "30000898,100,1,0|x,1,1,0|50400241,1,3,0") is { } reward
                    && reward.MailId == 170928009
                    && reward.Items.SequenceEqual([new RewardItem(30000898, 1, 100), new RewardItem(50400241, 3, 1)]), Is.True);
        Assert.That(ServerTableMapper.ReadDailyLoginReward("", "20300322,1,1,0")?.MailId, Is.EqualTo(0));
        Assert.That(ServerTableMapper.ReadDailyLoginReward("180214016", ""), Is.Null);
    }

    // value3's first field: the lowest level; empty, 0 or unreadable is none.
    [Test]
    public void DailyLoginReward_IngestReadsTheLevel() {
        Assert.Multiple(() => {
            Assert.That(ServerTableMapper.ReadDailyLoginReward("", "20300322,1,1,0", "10,1")?.MinLevel, Is.EqualTo(10));
            Assert.That(ServerTableMapper.ReadDailyLoginReward("", "20300322,1,1,0", "60")?.MinLevel, Is.EqualTo(60));
            Assert.That(ServerTableMapper.ReadDailyLoginReward("", "20300322,1,1,0", "0")?.MinLevel, Is.EqualTo(0));
            Assert.That(ServerTableMapper.ReadDailyLoginReward("", "20300322,1,1,0", "")?.MinLevel, Is.EqualTo(0));
            Assert.That(ServerTableMapper.ReadDailyLoginReward("", "20300322,1,1,0", "x")?.MinLevel, Is.EqualTo(0));
        });
    }

    // The play-time reward (DTReward): the next row's index is stored with the mail, not at logout, so a restart
    // after the mail does not give the row again.
    [Test]
    public void DtReward_IndexIsStoredWithTheMail() {
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(Ticket));
        test.AddEvent(EventId, GameEventType.DTReward, new DTReward([
            new DTReward.Entry(StartDuration: 0, EndDuration: 1, MailContentId: MailText, Item: new RewardItem(Ticket, 1, 3)),
            new DTReward.Entry(StartDuration: 0, EndDuration: 600, MailContentId: MailText, Item: new RewardItem(Ticket, 1, 3)),
        ]));
        GameSession session = test.Start();

        session.GameEvent.Update(1000);

        Assert.That(Mails(test), Is.EqualTo(new[] { (MailText.ToString(), new[] { Ticket }, 3) }));
        Dictionary<GameEventUserValueType, string> stored = test.StoredEventValues(EventId);
        Assert.That(stored.GetValueOrDefault(GameEventUserValueType.DTRewardRewardIndex), Is.EqualTo("1"));
        Assert.That(stored.GetValueOrDefault(GameEventUserValueType.DTRewardCurrentTime), Is.EqualTo("0"));
        Assert.That(test.Errors, Is.Empty);
    }

    // A row whose mail is not stored keeps its index (one transaction, EventClaim.Mail): it stays due and the next
    // step mails it once. Before, the index was stored first and the row's mail lost.
    [Test]
    public void DtReward_NotStored_MailedAfterTheWait() {
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(Ticket));
        test.AddEvent(EventId, GameEventType.DTReward, new DTReward([
            new DTReward.Entry(StartDuration: 0, EndDuration: 1, MailContentId: MailText, Item: new RewardItem(Ticket, 1, 3)),
            new DTReward.Entry(StartDuration: 0, EndDuration: 600, MailContentId: MailText, Item: new RewardItem(Ticket, 1, 3)),
        ]));
        GameSession session = test.Start();
        DateTime start = DateTime.Today.AddHours(12);
        DateTime now = start;
        session.GameEvent.Clock = () => now;

        int attempts = 0;
        test.FailSave = context => NewMail(context) && ++attempts > 0;
        session.GameEvent.Update(1000);
        Assert.That(Mails(test), Is.Empty);
        Assert.That(test.StoredEventValues(EventId).ContainsKey(GameEventUserValueType.DTRewardRewardIndex), Is.False);

        // Within the wait no store is tried and the row's seconds stay at its end (1), not counting past it.
        int wait = GameEventManager.ClaimRetryFirst;
        for (int second = 1; second < wait; second++) {
            now = start.AddSeconds(second);
            session.GameEvent.Update(1000 + second * 1000);
        }
        Assert.That(attempts, Is.EqualTo(1));
        Assert.That(session.GameEvent.Peek(GameEventUserValueType.DTRewardCurrentTime, EventId), Is.EqualTo("1"));

        // A second failure doubles the wait.
        now = start.AddSeconds(wait);
        session.GameEvent.Update(100_000);
        Assert.That(attempts, Is.EqualTo(2));
        now = start.AddSeconds(wait + 2 * wait - 1);
        session.GameEvent.Update(200_000);
        Assert.That(attempts, Is.EqualTo(2));
        Assert.That(Mails(test), Is.Empty);
        test.FailSave = null;

        now = start.AddSeconds(wait + 2 * wait);
        session.GameEvent.Update(300_000);
        Assert.That(Mails(test), Is.EqualTo(new[] { (MailText.ToString(), new[] { Ticket }, 3) }));
        Assert.That(test.StoredEventValues(EventId).GetValueOrDefault(GameEventUserValueType.DTRewardRewardIndex), Is.EqualTo("1"));
    }

    // The play-time reward across midnight: the old day's index (row 0 given) holds at the day's last millisecond,
    // and the new day starts the rows once, so row 0 is mailed once, not each time the index is started again.
    [Test]
    public void DtReward_AcrossMidnight_RowOnceForTheNewDay() {
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(Ticket));
        test.AddEvent(EventId, GameEventType.DTReward, new DTReward([
            new DTReward.Entry(StartDuration: 0, EndDuration: 1, MailContentId: MailText, Item: new RewardItem(Ticket, 1, 3)),
            new DTReward.Entry(StartDuration: 0, EndDuration: 600, MailContentId: MailText, Item: new RewardItem(Ticket, 1, 3)),
        ]));
        DateTime[] times = AcrossMidnight();
        long oldDay = GameEventManager.DtRewardExpiry(times[0]);
        using (var context = new Ms2Context(test.Options)) {
            foreach ((GameEventUserValueType type, string value) in new[] {
                         (GameEventUserValueType.DTRewardRewardIndex, "1"), (GameEventUserValueType.DTRewardCurrentTime, "0"),
                     }) {
                context.GameEventUserValue.Add(new Maple2.Database.Model.GameEventUserValue {
                    CharacterId = test.CharacterId, EventId = EventId, Type = type, Value = value, ExpirationTime = oldDay,
                });
            }
            context.SaveChanges();
        }
        GameSession session = test.Start();
        session.GameEvent.Clock = Steps(times);

        for (int step = 1; step <= 4; step++) {
            session.GameEvent.Update(step * 1000);
        }

        Assert.That(Mails(test), Has.Length.EqualTo(1));
        Assert.That(test.Errors, Is.Empty);
    }

    // The Mapleopoly ticket's two rows (DefaultMapleopolyBoard.Companions), as rows that start after the login.
    private static GameEvent LoginRow() => LateRow(EventId, GameEventType.DailyLoginReward, new DailyLoginReward(MailText, [new RewardItem(Ticket, 1, 2)]));

    private static GameEvent PlayRow() => LateRow(EventId, GameEventType.DTReward, new DTReward([
        new DTReward.Entry(StartDuration: 0, EndDuration: 1, MailContentId: MailText, Item: new RewardItem(Ticket, 1, 1)),
        new DTReward.Entry(StartDuration: 0, EndDuration: 600, MailContentId: MailText, Item: new RewardItem(Ticket, 1, 1)),
    ]));

    private static GameEvent LateRow(int id, GameEventType type, GameEventData data) => new(new GameEventMetadata(id, type,
        DateTime.Today.AddDays(-1), DateTime.Today.AddDays(30), TimeSpan.Zero, TimeSpan.Zero, [], data,
        string.Empty, string.Empty, string.Empty, string.Empty));

    // A session with no event at its login; `earlier` is the same account and its data, on another channel or relogged.
    private static TestGameSession Channel(TestGameSession? earlier = null) {
        TestGameSession test = earlier == null ? new TestGameSession() : new TestGameSession(earlier.Options, accountId: earlier.AccountId);
        test.Register(TestGameSession.Metadata(Ticket));
        return test;
    }

    private static int AccountMails(TestGameSession test) {
        using var context = new Ms2Context(test.Options);
        return context.Mail.Count();
    }

    private static void RunSteps(GameSession session, int count = 3) {
        for (int step = 1; step <= count; step++) {
            session.GameEvent.Update(step * 1000);
        }
    }

    // Two channels that started the event on their own (a GM start): the second gives no mail for the day the first
    // gave. Before, an event that came on after the login found no stored mark, and each channel gave one.
    [Test]
    public void DailyLoginReward_EventStartedAfterTheLogin_OneMailOverTwoChannels() {
        TestGameSession first = Channel();
        first.Start();
        first.Session.AddEvent(LoginRow());
        RunSteps(first.Session);
        Assert.That(AccountMails(first), Is.EqualTo(1));

        TestGameSession second = Channel(first);
        second.Start();
        second.Session.AddEvent(LoginRow());
        RunSteps(second.Session);
        Assert.That(AccountMails(first), Is.EqualTo(1));
        Assert.That(first.Errors.Concat(second.Errors), Is.Empty);
    }

    // The same after a relog on a channel that runs the event already.
    [Test]
    public void DailyLoginReward_Relog_NoSecondMail() {
        TestGameSession first = Channel();
        first.Start();
        first.Session.AddEvent(LoginRow());
        RunSteps(first.Session);

        TestGameSession again = Channel(first);
        again.AddEvent(EventId, GameEventType.DailyLoginReward, LoginRow().Metadata.Data);
        again.Start();
        RunSteps(again.Session);
        Assert.That(AccountMails(first), Is.EqualTo(1));
    }

    // Yesterday's mark does not hold back today's mail, and the next day has its own.
    [Test]
    public void DailyLoginReward_EventStartedAfterTheLogin_EachDayHasItsMail() {
        TestGameSession test = Channel();
        StoreAccountMark(test, GameEventManager.DtRewardExpiry(DateTime.Now.AddDays(-1)));
        GameSession session = test.Start();
        DateTime now = DateTime.Now;
        session.GameEvent.Clock = () => now;
        session.AddEvent(LoginRow());
        RunSteps(session);
        Assert.That(AccountMails(test), Is.EqualTo(1));

        now = now.AddDays(1);
        session.GameEvent.Update(100_000);
        session.GameEvent.Update(101_000);
        Assert.That(AccountMails(test), Is.EqualTo(2));
    }

    // The mailbox has no upper count on the server: a crowded one gets the day's mail once.
    [Test]
    public void DailyLoginReward_CrowdedMailbox_OneMail() {
        TestGameSession test = Channel();
        const int held = 300;
        using (GameStorage.Request db = test.Storage.Context()) {
            for (int i = 0; i < held; i++) {
                Assert.That(db.CreateMail(new Mail { ReceiverId = test.CharacterId, Type = MailType.System }), Is.Not.Null);
            }
        }
        test.Start();
        test.Session.AddEvent(LoginRow());
        RunSteps(test.Session);
        Assert.That(AccountMails(test), Is.EqualTo(held + 1));
    }

    // The play-time row given on another channel or before a relog is not given again, and its count goes on.
    [Test]
    public void DtReward_EventStartedAfterTheLogin_GoesOnFromTheStoredRow() {
        TestGameSession test = Channel();
        long today = GameEventManager.DtRewardExpiry(DateTime.Now);
        using (var context = new Ms2Context(test.Options)) {
            foreach ((GameEventUserValueType type, string value) in new[] {
                         (GameEventUserValueType.DTRewardRewardIndex, "1"), (GameEventUserValueType.DTRewardCurrentTime, "300"),
                     }) {
                context.GameEventUserValue.Add(new Maple2.Database.Model.GameEventUserValue {
                    CharacterId = test.CharacterId, EventId = EventId, Type = type, Value = value, ExpirationTime = today,
                });
            }
            context.SaveChanges();
        }
        GameSession session = test.Start();
        session.AddEvent(PlayRow());
        test.TakeSent();
        RunSteps(session);
        Assert.Multiple(() => {
            Assert.That(AccountMails(test), Is.EqualTo(0));
            Assert.That(session.GameEvent.Peek(GameEventUserValueType.DTRewardRewardIndex, EventId), Is.EqualTo("1"));
            Assert.That(int.Parse(session.GameEvent.Peek(GameEventUserValueType.DTRewardCurrentTime, EventId)!), Is.GreaterThanOrEqualTo(300));
            // The client gets the values read, as at the login.
            Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == Maple2.Server.Core.Constants.SendOp.GameEventUserValue), Is.GreaterThanOrEqualTo(2));
        });
    }
}
