using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// An account that enters the game a second time while its first session plays, and that session has just dropped a part
// of a stack, taken a stack out of the storage or a mail's attachment: what the second one loads holds each item
// once, and the first can do nothing more. Before, both played on, each with a copy of the account in its memory.
public class SecondEntryMySqlTests : MySqlSessionTests {
    private const int Dropped = 50000111;
    private const int InStorage = 50000112;
    private const int Mailed = 50000113;
    private const int PutAway = 50000114;

    private int Everywhere(int itemId) {
        using var context = new Ms2Context(test.Options);
        long[] mails = context.Mail.AsNoTracking().Where(mail => mail.ReceiverId == test.CharacterId).Select(mail => mail.Id).ToArray();
        return context.Item.AsNoTracking().Where(row => row.ItemId == itemId
            && (row.OwnerId == test.CharacterId || row.OwnerId == test.AccountId || mails.Contains(row.OwnerId))).Sum(row => row.Amount);
    }

    private long MailWith(int itemId, int amount) {
        using GameStorage.Request db = test.Storage.Context();
        var mail = new Mail { ReceiverId = test.CharacterId, Type = MailType.System, Title = "t", Content = "c" };
        mail.Items.Add(db.CreateItem(0, new Item(Stack(itemId), 1, amount))!);
        return db.CreateMail(mail)!.Id;
    }

    [Test]
    public void WhatTheFirstSessionTookOut_IsLoadedOnce() {
        Login();
        foreach (int id in new[] { Dropped, InStorage, Mailed, PutAway }) {
            test.Register(Stack(id));
        }
        Item dropped = test.Store(Stack(Dropped), amount: 10);
        Item putAway = test.Store(Stack(PutAway), amount: 10);
        Item inStorage = test.Store(Stack(InStorage), amount: 10);
        using (GameStorage.Request db = test.Storage.Context()) {
            inStorage.Slot = 0;
            Assume.That(db.SaveItems(test.AccountId, inStorage), Is.True);
        }
        long mailId = MailWith(Mailed, 10);
        Start();
        test.SavingConfig(session);
        session.Survival = new SurvivalManager(session);
        session.Mail.Notify(force: true);
        GameServer server = test.Play();
        session.Storage = new StorageManager(session);

        // Each in memory and in the rows it writes at once; the wallet only in memory.
        Assert.That(session.Item.Inventory.Remove(dropped.Uid, out Item? piece, 3), Is.True);
        session.Storage.Withdraw(inStorage.Uid, -1, 4);
        session.Storage.Deposit(putAway.Uid, 1, 6);
        Assert.That(session.Mail.Collect(mailId), Is.EqualTo(MailError.none));
        Assert.That(session.Item.Inventory.Consume(dropped.Uid, 2), Is.True);
        session.Currency.Meso = 777;
        session.Field = null;

        server.OnConnected(TestGameSession.Entering(test.AccountId, test.CharacterId));

        Assert.Multiple(() => {
            Assert.That(session.WaitDisposed(TimeSpan.Zero), Is.True);
            Assert.That(session.DropsPackets, Is.True);
            // The bag and the storage as the second session loads them; the piece on the ground is nobody's.
            Assert.That(StoredCount(Dropped), Is.EqualTo(5));
            Assert.That((Row(piece!.Uid).Owner, piece.Amount), Is.EqualTo((0L, 3)));
            Assert.That((StoredCount(InStorage), StoredCount(InStorage, test.AccountId)), Is.EqualTo((4, 6)));
            Assert.That((StoredCount(PutAway), StoredCount(PutAway, test.AccountId)), Is.EqualTo((4, 6)));
            Assert.That(StoredCount(Mailed), Is.EqualTo(10));
            Assert.That(new[] { InStorage, Mailed, PutAway }.Select(Everywhere), Is.All.EqualTo(10));
            Assert.That(test.StoredMeso(), Is.EqualTo(777));
        });
        test.Errors.Clear();
    }
}
