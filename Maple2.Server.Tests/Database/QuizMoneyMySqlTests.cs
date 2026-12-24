using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Context;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Serilog;

namespace Maple2.Server.Tests.Database;

// The money of a home's OX quiz: the host's fee with its ticket, an entrant's fee and a prize are each stored when they
// are paid. Refused, the wallet, the bag and the event are as they were.
public class QuizMoneyMySqlTests : MySqlSessionTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const long Mesos = 50000, Fee = 2000, OtherHost = 777000;

    private FieldManager.Factory factory = null!;
    private readonly ConcurrentDictionary<long, UgcOxEvent> events = new();
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>> fields = new();

    [SetUp]
    public void SetUp() {
        Login();
        test.Store(TestGameSession.Metadata(UgcOxRules.TicketItemId, type: 10));
        Start();
        events.Clear();
        fields.Clear();
        factory = (FieldManager.Factory) RuntimeHelpers.GetUninitializedObject(typeof(FieldManager.Factory));
        Set("ugcOxEvents", events);
        Set("fields", fields);
        Set("homes", new ConcurrentDictionary<long, HomeFieldManager>());
        Set("logger", Log.Logger.ForContext<FieldManager.Factory>());
        Set("<GameStorage>k__BackingField", test.Storage);
        typeof(Maple2.Server.Game.Session.GameSession).GetField("<FieldFactory>k__BackingField", Any)!.SetValue(session, factory);
        test.EnterHome();
        typeof(FieldManager).GetField("<FieldFactory>k__BackingField", Any)!.SetValue(session.Field, factory);
        session.Currency.Meso = Mesos;
        SaveAll();
    }

    [TearDown]
    public void RemoveMails() {
        if (test == null!) {
            return;
        }
        using var context = new Ms2Context(test.Options);
        context.Mail.RemoveRange(context.Mail.Where(mail => mail.ReceiverId == OtherHost));
        context.SaveChanges();
    }

    private void Set(string name, object value) => typeof(FieldManager.Factory).GetField(name, Any)!.SetValue(factory, value);

    private (long, long) Wallet() => (session.Currency.Meso, test.StoredMeso());

    private long Mails() {
        using var context = new Ms2Context(test.Options);
        return context.Mail.Count(mail => mail.ReceiverId == test.CharacterId && mail.Type == MailType.System);
    }

    [Test]
    public void AHostsFeeAndTicket_AreStoredTogether([Values("stored", "mark", "commit")] string at) {
        var ox = new UgcOxEvent(session.AccountId, session.CharacterId, "host", 62000001, new UgcOxRules.Settings(Fee, 20, 50));
        if (at == "mark") {
            faults.Statement = "store-mark";
        } else if (at == "commit") {
            FailCommit(stored: false);
        }

        bool paid = HomeActionHandler.PayUgcOxHosting(session, ox);
        faults.Statement = null;

        (long meso, int tickets) = at == "stored" ? (Mesos - Fee, 0) : (Mesos, 1);
        Assert.Multiple(() => {
            Assert.That(paid, Is.EqualTo(at == "stored"));
            Assert.That(Wallet(), Is.EqualTo((meso, meso)));
            Assert.That((BagCount(UgcOxRules.TicketItemId), StoredCount(UgcOxRules.TicketItemId)), Is.EqualTo((tickets, tickets)));
        });
    }

    private bool Enter() => (bool) typeof(FieldManager).GetMethod("EnterUgcOx", Any)!.Invoke(session.Field, [session])!;

    [Test]
    public void AnEntryFeeThatIsNotStored_IsNoEntry() {
        var ox = new UgcOxEvent(((HomeFieldManager) session.Field!).OwnerId, OtherHost, "host", 62000001, new UgcOxRules.Settings(Fee, 10, 50));
        events[ox.HostAccountId] = ox;
        // The event's stadium, so that it counts as open: the entry's own field does for the test.
        ox.StadiumRoomId = session.Field!.RoomId;
        session.Field.SetUgcOx(ox);
        fields[UgcOxRules.StadiumMapId] = new ConcurrentDictionary<int, FieldManager> { [ox.StadiumRoomId] = session.Field };
        FailCommit(stored: false);

        Assert.That(Enter(), Is.False);

        Assert.That(Wallet(), Is.EqualTo((Mesos, Mesos)));
        Assert.That(ox.Unenter(session.CharacterId), Is.Zero, "the event holds no fee of the entrant");
        Assert.That(ox.Enter(session.CharacterId, _ => true), Is.EqualTo(UgcOxEnter.New), "and the entrant may try again");
    }

    // The largest game: 50 winners in the stadium, each paid once. The times are for the log (the field's thread waits).
    [Test]
    public void FiftyWinnersArePaidOnceEach() {
        const int count = 50;
        var ox = new UgcOxEvent(5, OtherHost, "host", 62000001, new UgcOxRules.Settings(1000, count, 50));
        var held = new System.Collections.Generic.List<System.IDisposable>();
        TestGameSession[] winners = Enumerable.Range(0, count).Select(i => {
            var winner = new TestGameSession(test.Options);
            held.Add(Maple2.Database.Storage.GameStorage.HoldOwners(winner.AccountId, winner.CharacterId));
            winner.Start().State = SessionState.Connected;
            typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(winner.Session.Player, 1000 + i);
            session.Field!.Players[1000 + i] = winner.Session.Player;
            winner.Session.Field = session.Field;
            winner.Session.Currency.Meso = 100;
            Assume.That(winner.Session.SavePurchase(), Is.True);
            Assume.That(ox.Enter(winner.CharacterId, _ => true), Is.EqualTo(UgcOxEnter.New));
            return winner;
        }).ToArray();
        Assume.That(ox.Start(), Is.True);
        events[ox.HostAccountId] = ox;
        long prize = UgcOxRules.Payout(count * 1000, 50, count).EachWinner;
        Assume.That(prize, Is.Positive);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (TestGameSession winner in winners) {
            winner.Session.SavePurchase();
        }
        long oneByOne = watch.ElapsedMilliseconds;
        watch.Restart();

        factory.CloseUgcOx(ox, winners.Select(winner => winner.CharacterId).ToArray(), refundAll: false, stadium: session.Field);

        TestContext.Out.WriteLine($"{count} winners: stores one after the other {oneByOne} ms, the close {watch.ElapsedMilliseconds} ms");
        held.ForEach(hold => hold.Dispose());
        Assert.That(winners.Select(winner => (winner.Session.Currency.Meso, winner.StoredMeso())), Is.All.EqualTo((100 + prize, 100 + prize)));
    }

    [Test]
    public void APrize_IsStoredWhenPaid_OrMailed([Values("stored", "refused", "answer lost")] string how) {
        const long absent = 888000;
        var ox = new UgcOxEvent(5, OtherHost, "host", 62000001, new UgcOxRules.Settings(1000, 10, 50));
        ox.Enter(session.CharacterId, _ => true);
        ox.Enter(absent, _ => true);
        Assume.That(ox.Start(), Is.True);
        events[ox.HostAccountId] = ox;
        session.Field!.Players[session.Player.ObjectId] = session.Player;
        long prize = UgcOxRules.Payout(2000, 50, 1).EachWinner;
        if (how != "stored") {
            FailCommit(stored: how == "answer lost");
        }

        factory.CloseUgcOx(ox, [session.CharacterId], refundAll: false, stadium: session.Field);

        long now = how == "refused" ? Mesos : Mesos + prize;
        Assert.That(Wallet(), Is.EqualTo((now, now)));
        Assert.That(Mails(), Is.EqualTo(how == "refused" ? 1 : 0));
    }
}
