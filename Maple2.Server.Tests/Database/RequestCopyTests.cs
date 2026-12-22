using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// A request that copies (BeginCopy … EndCopy): the save calls take what they would write from the live state and write
// nothing; WriteCopy writes the copies later, on any thread, while the state goes on changing; what the writes change
// back in the state waits for RunEndSteps. The in-memory store (no MySQL).
public class RequestCopyTests {
    private const int Stackable = 50000331;
    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
    }

    private Player LoadPlayer() {
        using GameStorage.Request db = test.Storage.Context();
        return db.LoadPlayer(test.AccountId, test.CharacterId, 1, 1)!;
    }

    private Maple2.Database.Model.Character Character() {
        using var context = new Ms2Context(test.Options);
        return context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId);
    }

    private int? Amount(long uid) {
        using var context = new Ms2Context(test.Options);
        return context.Item.AsNoTracking().SingleOrDefault(row => row.Id == uid)?.Amount;
    }

    private void SetAmount(long uid, int amount) {
        using var context = new Ms2Context(test.Options);
        context.Item.Single(item => item.Id == uid).Amount = amount;
        context.SaveChanges();
    }

    private bool Save(Item item) {
        using GameStorage.Request db = test.Storage.Context();
        return db.SaveItems(test.CharacterId, item);
    }

    [Test]
    public void NothingIsWrittenBeforeWriteCopy() {
        Player player = LoadPlayer();
        Item item = test.Store(TestGameSession.Metadata(Stackable), 10);
        item.Amount = 4;
        player.Character.Exp = 123;
        using GameStorage.Request db = test.Storage.Context();
        db.BeginCopy();
        Assert.That(db.SavePlayer(player), Is.True);
        Assert.That(db.SaveItems(test.CharacterId, item), Is.True);
        db.EndCopy();
        Assert.Multiple(() => {
            Assert.That(Character().Experience.Exp, Is.Zero);
            Assert.That(Amount(item.Uid), Is.EqualTo(10));
        });
        db.BeginTransaction();
        Assert.That(db.WriteCopy() && db.Commit(), Is.True);
        Assert.Multiple(() => {
            Assert.That(Character().Experience.Exp, Is.EqualTo(123));
            Assert.That(Amount(item.Uid), Is.EqualTo(4));
        });
    }

    // What the player does while the copy waits or is written is in the next save, not half in this one.
    [Test]
    public void ChangeAfterTheCopy_IsNotWritten() {
        Player player = LoadPlayer();
        Item item = test.Store(TestGameSession.Metadata(Stackable), 10);
        item.Amount = 4;
        player.Character.Exp = 123;
        player.Unlock.Maps.Add(2000001);
        player.Account.PremiumRewardsClaimed.Add(7);
        using (GameStorage.Request db = test.Storage.Context()) {
            db.BeginCopy();
            db.SavePlayer(player);
            db.SaveItems(test.CharacterId, item);
            db.EndCopy();
            item.Amount = 1;
            player.Character.Exp = 999;
            player.Unlock.Maps.Add(2000002);
            player.Account.PremiumRewardsClaimed.Add(8);
            db.BeginTransaction();
            Assert.That(db.WriteCopy() && db.Commit(), Is.True);
        }
        Player stored = LoadPlayer();
        Assert.Multiple(() => {
            Assert.That(stored.Character.Exp, Is.EqualTo(123));
            Assert.That(Amount(item.Uid), Is.EqualTo(4));
            Assert.That(stored.Unlock.Maps, Does.Contain(2000001).And.Not.Contain(2000002));
            Assert.That(stored.Account.PremiumRewardsClaimed, Does.Contain(7).And.Not.Contain(8));
        });
    }

    // The next save must not take the later amount for the stored one (an unchanged item is not written again).
    [Test]
    public void ChangeAfterTheCopy_IsWrittenByTheNextSave() {
        Item item = test.Store(TestGameSession.Metadata(Stackable), 10);
        item.Amount = 4;
        using (GameStorage.Request db = test.Storage.Context()) {
            db.BeginCopy();
            db.SaveItems(test.CharacterId, item);
            db.EndCopy();
            item.Amount = 1;
            db.BeginTransaction();
            Assume.That(db.WriteCopy() && db.Commit(), Is.True);
            db.RunEndSteps();
        }
        Assert.That(Save(item), Is.True);
        Assert.That(Amount(item.Uid), Is.EqualTo(1));
    }

    // The steps change the live state, so they run where the state's owner asks for them, and once.
    [Test]
    public void EndSteps_WaitForTheirThread() {
        var steps = new List<string>();
        GameStorage.Request db = test.Storage.Context();
        db.BeginCopy();
        db.AfterEnd(() => steps.Add("stored"), () => steps.Add("dropped"));
        db.EndCopy();
        db.BeginTransaction();
        Assume.That(db.WriteCopy() && db.Commit(), Is.True);
        db.Dispose();
        Assert.That(steps, Is.Empty);
        db.RunEndSteps();
        db.RunEndSteps();
        Assert.That(steps, Is.EqualTo(new[] { "stored" }));
    }

    [Test]
    public void CopyNeverWritten_RunsItsDroppedSteps() {
        var steps = new List<string>();
        GameStorage.Request db = test.Storage.Context();
        db.BeginCopy();
        db.AfterEnd(() => steps.Add("stored"), () => steps.Add("dropped"));
        db.EndCopy();
        db.Dispose();
        Assert.That(steps, Is.Empty);
        db.RunEndSteps();
        Assert.That(steps, Is.EqualTo(new[] { "dropped" }));
    }

    // The player's row version goes with the commit: a save that was not kept leaves the one the row still has.
    [Test]
    public void PlayerSavedAgainAfterACopy_IsStored([Values] bool kept) {
        Player player = LoadPlayer();
        player.Character.Exp = 5;
        using (GameStorage.Request db = test.Storage.Context()) {
            db.BeginCopy();
            db.SavePlayer(player);
            db.EndCopy();
            if (kept) {
                db.BeginTransaction();
                Assume.That(db.WriteCopy() && db.Commit(), Is.True);
            }
            db.Dispose();
            db.RunEndSteps();
        }
        player.Character.Exp = 6;
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SavePlayer(player), Is.True);
            Assert.That(db.FailedSaves, Is.Zero, "a row version conflict");
        }
        Assert.That(Character().Experience.Exp, Is.EqualTo(6));
    }

    // Another write of an item's row (a split, a purchase) after the copy: the copy holds the amount from before it.
    [Test]
    public void ItemRowWrittenAfterTheCopy_StopsTheWrite() {
        Player player = LoadPlayer();
        Item stack = test.Store(TestGameSession.Metadata(Stackable), 10);
        stack.Amount = 9;
        bool later = false;
        using GameStorage.Request db = test.Storage.Context();
        db.BeginCopy();
        db.SaveItems(test.CharacterId, stack);
        db.SaveAccountEventValues(player.Account.Id, []);
        db.AfterEnd(() => later = true, null);
        db.EndCopy();
        using (GameStorage.Request other = test.Storage.Context()) {
            Assume.That(other.SplitItem(test.CharacterId, stack, 3), Is.Not.Null);
        }
        int? split = Amount(stack.Uid);
        db.BeginTransaction();
        Assert.Multiple(() => {
            Assert.That(db.WriteCopy(), Is.False);
            Assert.That(db.Outdated, Is.True);
        });
        db.Dispose();
        db.RunEndSteps();
        Assert.Multiple(() => {
            Assert.That(later, Is.False);
            Assert.That(Amount(stack.Uid), Is.EqualTo(split));
        });
    }

    // A write the database refuses: the row it holds is written by the next save.
    [Test]
    public void RefusedWrite_KeepsNothing() {
        Item item = test.Store(TestGameSession.Metadata(Stackable), 10);
        item.Amount = 4;
        test.FailSave = _ => true;
        using (GameStorage.Request db = test.Storage.Context()) {
            db.BeginCopy();
            db.SaveItems(test.CharacterId, item);
            db.EndCopy();
            db.BeginTransaction();
            Assert.That(db.WriteCopy() && db.SaveChanges(), Is.False);
            Assert.That(db.Outdated, Is.False);
            db.Dispose();
            db.RunEndSteps();
        }
        test.FailSave = null;
        SetAmount(item.Uid, 77);
        Assert.That(Save(item), Is.True);
        Assert.That(Amount(item.Uid), Is.EqualTo(4));
    }

    [Test]
    public void CopyInATransaction_IsRefused() {
        using GameStorage.Request db = test.Storage.Context();
        db.BeginTransaction();
        Assert.Throws<InvalidOperationException>(() => db.BeginCopy());
    }
}
