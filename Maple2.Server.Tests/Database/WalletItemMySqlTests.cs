using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// Items that never lie in the bag: mesos, a token and a medal, as a mail's attachment, an event claim's reward and a stored
// gift. The item's row and the wallet or the medal it becomes are one store: wherever it stops, the player has the one or
// the other, in memory and in the database.
public class WalletItemMySqlTests : MySqlSessionTests {
    private const int MesoItem = 90000001, TokenItem = 90000006, MedalItem = 20900009, Tail = 20900001;
    private const int EventId = 7302, Amount = 300;
    private const GameEventUserValueType Mark = GameEventUserValueType.GalleryClaimReward;

    private long mailId;

    [SetUp]
    public void SetUp() {
        Login();
        test.Register(TestGameSession.Metadata(MesoItem), TestGameSession.Metadata(TokenItem), MedalMetadata);
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { HonorTokenMax = 30000 });
        test.SetTable(new SurvivalSkinInfoTable(new Dictionary<int, MedalType> { [Tail] = MedalType.Tail }));
        Start();
        session.Survival = new SurvivalManager(session);
        session.GameEvent.Get(Mark, EventId, DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds());
        mailId = 0;
    }

    private static ItemMetadata MedalMetadata => TestGameSession.Metadata(MedalItem, function: new ItemMetadataFunction(ItemFunction.SurvivalSkin,
        "SurvivalSkin", $"<v id=\"{Tail}\" type=\"effectTail\" endDate=\"2036-01-01-00-00-00\"/>", false), type: 10);

    private static Item Create(int itemId) => itemId == MedalItem ? new Item(MedalMetadata) : new Item(TestGameSession.Metadata(itemId), amount: Amount);

    private long Held(int itemId) => itemId switch {
        MesoItem => session.Currency.Meso,
        TokenItem => session.Currency[CurrencyType.ValorToken],
        _ => session.Survival.Find(MedalType.Tail, Tail) == null ? 0 : Amount,
    };

    private long Stored(int itemId) {
        using var context = new Ms2Context(test.Options);
        return itemId switch {
            MesoItem => test.StoredMeso(),
            TokenItem => context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId).Currency.ValorToken,
            _ => context.Medal.AsNoTracking().Any(medal => medal.OwnerId == test.CharacterId && medal.Id == Tail) ? Amount : 0,
        };
    }

    // The rows somebody owns: the mail's or the character's.
    private int Rows(int itemId) {
        using var context = new Ms2Context(test.Options);
        long[] mails = context.Mail.AsNoTracking().Where(mail => mail.ReceiverId == test.CharacterId).Select(mail => mail.Id).ToArray();
        return context.Item.AsNoTracking().Count(row => row.ItemId == itemId && (row.OwnerId == test.CharacterId || mails.Contains(row.OwnerId)));
    }

    private void Mail(int itemId) {
        Item item = Create(itemId);
        item.Amount = itemId == MedalItem ? 1 : Amount;
        using (GameStorage.Request db = test.Storage.Context()) {
            var mail = new Mail { ReceiverId = test.CharacterId, Type = MailType.System, Title = "t", Content = "c" };
            mail.Items.Add(db.CreateItem(0, item)!);
            mailId = db.CreateMail(mail)!.Id;
        }
        session.Mail.Notify(force: true);
    }

    private static readonly int[] Items = [MesoItem, TokenItem, MedalItem];

    private void Stop(string at) {
        switch (at) {
            case "item":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any(entry => entry.State != EntityState.Unchanged);
                break;
            case "commit":
                FailCommit(stored: false);
                break;
            case "answer":
                FailCommit(stored: true);
                break;
        }
    }

    [Test]
    public void ACollectedAttachment_IsTheMailsOrThePlayers([ValueSource(nameof(Items))] int itemId, [Values("none", "item", "commit", "answer")] string at) {
        Mail(itemId);
        long before = Held(itemId);
        Stop(at);

        MailError first = session.Mail.Collect(mailId);

        test.FailSave = null;
        bool given = at is "none" or "answer";
        Assert.That(first, Is.EqualTo(given ? MailError.none : MailError.s_mail_error_receiveitem_to_inven));
        Assert.That((Held(itemId) - before, Stored(itemId) - before, Rows(itemId)), Is.EqualTo(given ? ((long) Amount, (long) Amount, 0) : (0L, 0L, 1)));

        session.Mail.Collect(mailId);

        Assert.That((Held(itemId) - before, Stored(itemId) - before, Rows(itemId)), Is.EqualTo(((long) Amount, (long) Amount, 0)));
        SaveAll();
        Assert.That((Stored(itemId) - before, Rows(itemId)), Is.EqualTo(((long) Amount, 0)));
        test.Errors.Clear();
    }

    private bool Give(int itemId, bool claim) {
        Item item = Create(itemId);
        item.Amount = itemId == MedalItem ? 1 : Amount;
        return claim
            ? EventClaim.Give(session, [item], [new EventClaim.Mark(EventId, Mark, "1")]) != null
            : StoredGift.Give(session, [item]);
    }

    [Test]
    public void AGift_IsStoredAsWhatItBecomes([Values] bool claim, [ValueSource(nameof(Items))] int itemId, [Values("none", "commit", "answer")] string at) {
        long before = Held(itemId);
        Stop(at);

        bool given = Give(itemId, claim);

        Assert.That(given, Is.EqualTo(at != "commit"));
        long amount = given ? Amount : 0;
        Assert.That((Held(itemId) - before, Stored(itemId) - before, Rows(itemId)), Is.EqualTo((amount, amount, 0)));
        if (claim) {
            Assert.That(session.GameEvent.Peek(Mark, EventId) == "1", Is.EqualTo(given));
        }
        SaveAll();
        Assert.That((Stored(itemId) - before, Rows(itemId)), Is.EqualTo((amount, 0)));
        test.Errors.Clear();
    }

    // The gift is stored, its medal is not: the item stays the character's, for the next login.
    [Test]
    public void AGiftsMedalThatIsNotStored_StaysAnItem([Values] bool claim) {
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Medal>().Any();

        Assert.That(Give(MedalItem, claim), Is.True);

        test.FailSave = null;
        Assert.That((Held(MedalItem), Stored(MedalItem), StoredCount(MedalItem)), Is.EqualTo((0L, 0L, 1)));
        SaveAll();
        Assert.That((Stored(MedalItem), StoredCount(MedalItem)), Is.EqualTo((0L, 1)));
        test.Errors.Clear();
    }
}
