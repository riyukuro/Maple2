using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// StoredGift: items given for something taken, stored in one transaction with it. Where the items go (bag, full bag,
// between fields), and what a failure at each step leaves. The ids are made up.
public class StoredGiftTests {
    private const int Ticket = 30000901;
    private const int Prize = 20000901;
    private const int Filler = 20000902;
    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Item ticket = null!;

    [SetUp]
    public void SetUp() => test = new TestGameSession();

    [TearDown]
    public void TearDown() => test.FailSave = null;

    // slots: the bag's size. The ticket stack is in one of them; filler in another.
    private void Login(int slots = 10, int tickets = 3, bool filler = false, ItemMetadata? prize = null) {
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { bagSlotTabMiscCount = [(short) slots, 0] });
        test.Register(prize ?? TestGameSession.Metadata(Prize));
        ticket = test.Store(TestGameSession.Metadata(Ticket), tickets);
        if (filler) {
            test.Store(TestGameSession.Metadata(Filler));
        }
        test.Start();
        MoveMailIdsClear();
        test.TakeSent();
    }

    // An item row names its owner by id alone, and the test store numbers the mails from 1 as it does the characters:
    // the mail ids are moved clear of the characters'.
    private void MoveMailIdsClear() {
        using GameStorage.Request db = test.Storage.Context();
        for (int i = 0; i < 30; i++) {
            db.CreateMail(new Mail { ReceiverId = 999999 });
        }
    }

    private Item Made(int amount = 1) => session.Item.CreateItem(Prize, 1, amount)!;

    private int Held(int itemId) => session.Item.Inventory.Find(itemId).Sum(item => item.Amount);

    private long[] Owners(int itemId) {
        using var context = new Ms2Context(test.Options);
        return context.Item.AsNoTracking().Where(item => item.ItemId == itemId).Select(item => item.OwnerId).ToArray();
    }

    [Test]
    public void TheItemGoesToTheBagAndTheTicketIsStoredTaken() {
        Login();
        var given = new List<Item>();

        StoredGift? gift = StoredGift.Store(session, [Made(2)], [(ticket.Uid, 1)]);
        gift!.Hand(given.Add);

        Assert.Multiple(() => {
            Assert.That(Held(Prize), Is.EqualTo(2));
            Assert.That(test.Row(ticket.Uid)?.Amount, Is.EqualTo(2));
            Assert.That(given.Single().Uid, Is.EqualTo(session.Item.Inventory.Find(Prize).Single().Uid));
            Assert.That(test.Errors, Is.Empty);
        });
        gift.Hand();
        Assert.That(Held(Prize), Is.EqualTo(2), "handed once");
    }

    [Test]
    public void AFullBagGetsTheItemByMail() {
        Login(slots: 2, filler: true);

        Assert.That(StoredGift.Give(session, [Made(2)], [(ticket.Uid, 1)]), Is.True);

        Assert.Multiple(() => {
            Assert.That(Held(Prize), Is.EqualTo(0));
            Assert.That(test.Mailed(Prize), Is.EqualTo(2));
            Assert.That(Held(Ticket), Is.EqualTo(2));
        });
    }

    // The last ticket frees its slot for the item.
    [Test]
    public void TheLastTicketLeavesItsSlotToTheItem() {
        Login(slots: 2, tickets: 1, filler: true);

        Assert.That(StoredGift.Give(session, [Made()], [(ticket.Uid, 1)]), Is.True);

        Assert.Multiple(() => {
            Assert.That(Held(Prize), Is.EqualTo(1));
            Assert.That(Held(Ticket), Is.EqualTo(0));
            Assert.That(test.Mailed(Prize), Is.EqualTo(0));
        });
    }

    // One free slot, two items: one in the bag, one by mail.
    [Test]
    public void TheItemsThatDoNotFitGoByMail() {
        Login(slots: 2, prize: TestGameSession.Metadata(Prize, slotMax: 1));

        Assert.That(StoredGift.Give(session, [Made(), Made()], [(ticket.Uid, 1)]), Is.True);

        Assert.Multiple(() => {
            Assert.That(Held(Prize), Is.EqualTo(1));
            Assert.That(test.Mailed(Prize), Is.EqualTo(1));
        });
    }

    // A caller's notice that throws for one mailed item skips no other mail.
    [Test]
    public void ANoticeThatThrowsStillNoticesTheOtherMails() {
        Login(slots: 2, filler: true);
        int before = test.World.MailNotifications.Count;

        StoredGift gift = StoredGift.Store(session, [Made(), Made()], [(ticket.Uid, 1)])!;
        int calls = 0;
        Assert.DoesNotThrow(() => gift.Hand(_ => {
            if (calls++ == 0) {
                throw new InvalidOperationException("the notice failed");
            }
        }));

        Assert.That(calls, Is.EqualTo(2));
        Assert.That(test.Mailed(Prize), Is.EqualTo(2));
        Assert.That(test.World.MailNotifications, Has.Count.GreaterThan(before));
    }

    [Test]
    public void BetweenFieldsTheItemGoesByMail() {
        Login();
        Item prize = Made();
        session.Field = null;

        Assert.That(StoredGift.Give(session, [prize], [(ticket.Uid, 1)]), Is.True);

        Assert.Multiple(() => {
            Assert.That(test.Mailed(Prize), Is.EqualTo(1));
            Assert.That(Held(Ticket), Is.EqualTo(2));
        });
    }

    // The mail for a full bag cannot be written: nothing is taken.
    [Test]
    public void AMailThatFailsTakesNothing() {
        Login(slots: 2, filler: true);
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Mail>().Any(entry => entry.State == EntityState.Added);
        bool undone = false;

        bool given = StoredGift.Give(session, [Made()], [(ticket.Uid, 1)], undo: () => undone = true);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(given, Is.False);
            Assert.That(undone, Is.True);
            Assert.That(Held(Ticket), Is.EqualTo(3));
            Assert.That(test.Row(ticket.Uid)?.Amount, Is.EqualTo(3));
            Assert.That(test.Mailed(Prize), Is.EqualTo(0));
        });
    }

    // The session ends after the store and before the item is in the bag: it is the character's stored row, in no slot,
    // which the next login puts into the bag.
    [Test]
    public void ASessionThatEndsBeforeTheHandKeepsTheItemStored() {
        Login();

        Assert.That(StoredGift.Store(session, [Made()], [(ticket.Uid, 1)]), Is.Not.Null);
        Assert.That(Owners(Prize), Is.EqualTo(new[] { test.CharacterId }));

        var next = new Maple2.Server.Game.Manager.Items.InventoryManager(test.Storage.Context(), session);
        Assert.Multiple(() => {
            Assert.That(next.Find(Prize).Sum(item => item.Amount), Is.EqualTo(1));
            Assert.That(next.Find(Ticket).Sum(item => item.Amount), Is.EqualTo(2));
        });
    }

    // The ticket leaves the bag (a drop, a trade) between its stored take and the commit: whoever has it keeps it, and
    // no item is given for it.
    [Test]
    public void ATicketGoneAtTheCommitGivesNothing() {
        Login();
        bool moved = false;
        bool undone = false;
        bool marked = false;
        test.FailSave = context => {
            if (!moved && context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any(entry => entry.State == EntityState.Modified)) {
                moved = session.Item.Inventory.Remove(ticket.Uid, out _, notify: false);
            }
            return false;
        };

        bool given = StoredGift.Give(session, [Made()], [(ticket.Uid, 1)], afterCommit: () => marked = true, undo: () => undone = true);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(moved, Is.True);
            Assert.That(given, Is.False);
            Assert.That(undone, Is.True);
            Assert.That(marked, Is.False);
            Assert.That(Held(Prize), Is.EqualTo(0));
            Assert.That(Owners(Prize), Has.None.EqualTo(test.CharacterId));
        });
    }

    // The caller's own row refuses: nothing is taken, and the currency goes back.
    [Test]
    public void ARefusedMarkTakesNothing() {
        Login();
        session.Currency.Meso = 500;
        Assert.That(session.Currency.TryTakeMeso(100, notify: false), Is.True);

        bool given = StoredGift.Give(session, [Made()], [(ticket.Uid, 1)], alsoSave: _ => false, undo: () => session.Currency.ReturnMeso(100, notify: false));

        Assert.Multiple(() => {
            Assert.That(given, Is.False);
            Assert.That(session.Currency.Meso, Is.EqualTo(500));
            Assert.That(Held(Ticket), Is.EqualTo(3));
            Assert.That(Held(Prize), Is.EqualTo(0));
        });
    }

    // An item that binds when it is looted is stored bound: the row may reach the bag through the next login.
    [Test]
    public void AnItemThatBindsOnLootIsStoredBound() {
        ItemMetadata prize = TestGameSession.Metadata(Prize);
        Login(prize: prize with { Limit = prize.Limit with { TransferType = TransferType.BindOnLoot } });

        Assert.That(StoredGift.Store(session, [Made()], [(ticket.Uid, 1)]), Is.Not.Null);

        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        Item row = db.GetItemGroups(test.CharacterId, ItemGroup.Default).SelectMany(group => group.Value).Single(item => item.Id == Prize);
        Assert.That(row.Transfer?.Binding?.CharacterId, Is.EqualTo(test.CharacterId));
    }

    // A throw while the stored take leaves the bag (here the bag's packet) does not undo what is stored: the caller's
    // mark reaches memory, else the next session save would write the old one back and the gift could be had again.
    [Test]
    public void ATakeThatThrowsAtTheCommitStillGivesAndMarks() {
        Login();
        bool thrown = false, marked = false;
        test.OnSend = packet => {
            if (!thrown && TestGameSession.Op(packet) == Maple2.Server.Core.Constants.SendOp.ItemInventory) {
                thrown = true;
                // Not an InvalidOperationException: the session's send catches that one.
                throw new TimeoutException("the test's bag packet");
            }
        };

        bool given = StoredGift.Give(session, [Made()], [(ticket.Uid, 1)], afterCommit: () => marked = true);
        test.OnSend = null;

        Assert.Multiple(() => {
            Assert.That((thrown, given, marked), Is.EqualTo((true, true, true)));
            Assert.That(Held(Prize), Is.EqualTo(1));
            Assert.That(test.Row(ticket.Uid)?.Amount, Is.EqualTo(2));
        });
    }
}
