using System;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// An item row the bag tab has no slot for at load (an ingest moved its item to another tab, or the tab shrank) goes
// to a system mail of its own, as a reward that finds the bag full; it was given owner 0 at the next save.
public class InventoryOverflowTests {
    [Test]
    public void AnItemWithoutASlot_IsMailedNotLost() {
        var test = new TestGameSession();
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { bagSlotTabMiscCount = [(short) 1, 0] });
        Item first = test.Store(TestGameSession.Metadata(30000001));
        Item second = test.Store(TestGameSession.Metadata(30000002));
        // Item rows are keyed by owner id alone (a character's or a mail's): mail ids past the character's id.
        using (GameStorage.Request other = test.Storage.Context()) {
            while (other.CreateMail(new Mail { Type = MailType.System, ReceiverId = -1 }) is { } made && made.Id <= test.CharacterId) { }
        }

        GameSession session = test.Start();
        using (GameStorage.Request db = test.Storage.Context()) {
            session.Item.Save(db);
        }

        Item[] held = session.Item.Inventory.Filter(_ => true).ToArray();
        Assert.That(held, Has.Length.EqualTo(1));
        long mailedUid = held[0].Uid == first.Uid ? second.Uid : first.Uid;
        using GameStorage.Request check = test.Storage.Context();
        Mail mail = check.GetAllMail(session.CharacterId).Single();
        Assert.Multiple(() => {
            Assert.That(mail.Type, Is.EqualTo(MailType.System));
            Assert.That(mail.Items.Select(item => item.Uid), Is.EqualTo(new[] { mailedUid }));
            Assert.That(check.GetInventory(session.CharacterId).Values.SelectMany(items => items).Select(item => item.Uid),
                Is.EqualTo(new[] { held[0].Uid }));
        });
    }

    // Every item fits: no mail.
    [Test]
    public void ItemsThatFit_AreNotMailed() {
        var test = new TestGameSession();
        test.Store(TestGameSession.Metadata(30000001));
        test.Store(TestGameSession.Metadata(30000002));

        GameSession session = test.Start();

        using GameStorage.Request check = test.Storage.Context();
        Assert.That(check.GetAllMail(session.CharacterId), Is.Empty);
        Assert.That(session.Item.Inventory.Filter(_ => true).Count(), Is.EqualTo(2));
    }

    // The outfit tab goes from 156 to 150 places with the global client's row: the items in places 151 to 156 take free
    // places of the tab.
    [Test]
    public void OutfitsPastTheSmallerTab_TakeFreePlaces() {
        (TestGameSession test, long[] uids) = OutfitsUpToPlace156(count: 100);

        GameSession session = test.Start();

        Item[] held = session.Item.Inventory.Filter(_ => true).ToArray();
        using GameStorage.Request check = test.Storage.Context();
        Assert.Multiple(() => {
            Assert.That(held.Select(item => item.Uid), Is.EquivalentTo(uids));
            Assert.That(held.Select(item => item.Slot), Is.Unique);
            Assert.That(held.Select(item => (int) item.Slot), Is.All.InRange(0, 149));
            Assert.That(check.GetAllMail(session.CharacterId), Is.Empty);
        });
    }

    // All 156 places taken: 150 stay in the tab, the other 6 come by mail, each once.
    [Test]
    public void AFullOutfitTab_MailsTheSixPastTheSmallerTab() {
        (TestGameSession test, long[] uids) = OutfitsUpToPlace156(count: 156);

        GameSession session = test.Start();
        using (GameStorage.Request db = test.Storage.Context()) {
            session.Item.Save(db);
        }

        long[] held = session.Item.Inventory.Filter(_ => true).Select(item => item.Uid).ToArray();
        using GameStorage.Request check = test.Storage.Context();
        long[] mailed = check.GetAllMail(session.CharacterId).SelectMany(mail => mail.Items).Select(item => item.Uid).ToArray();
        Assert.Multiple(() => {
            Assert.That(held, Has.Length.EqualTo(150));
            Assert.That(mailed, Has.Length.EqualTo(6));
            Assert.That(held.Concat(mailed), Is.EquivalentTo(uids));
        });
    }

    // The mail holds what was the player's before, so it is still there long after the usual mail time has passed.
    [Test]
    public void TheOverflowMail_DoesNotRunOutWithTheMailTime() {
        (TestGameSession test, _) = OutfitsUpToPlace156(count: 156);
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { MailExpiryDays = 30 });

        GameSession session = test.Start();

        long inYears = DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds();
        using GameStorage.Request check = test.Storage.Context();
        Mail[] mails = check.GetAllMail(session.CharacterId).ToArray();
        Assert.Multiple(() => {
            Assert.That(mails, Has.Length.EqualTo(6));
            Assert.That(mails.Where(mail => MailRules.IsExpired(mail, inYears)), Is.Empty);
            // The client lists no mail without an end.
            Assert.That(mails.Select(mail => mail.ExpiryTime), Is.All.GreaterThan(0));
        });
    }

    // count outfits stored in the last places of a tab of 156, read with the tab of 150.
    private static (TestGameSession Test, long[] Uids) OutfitsUpToPlace156(int count) {
        var test = new TestGameSession();
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { bagSlotTabSkinCount = [(short) 150, 150] });
        var uids = new long[count];
        for (int i = 0; i < count; i++) {
            var metadata = TestGameSession.Metadata(11300001 + i, EquipSlot.CP, type: 1, slotMax: 1);
            Item item = test.Store(metadata with { Property = metadata.Property with { IsSkin = true } });
            item.Slot = (short) (156 - count + i);
            using GameStorage.Request db = test.Storage.Context();
            Assert.That(db.SaveItems(test.CharacterId, item), Is.True);
            uids[i] = item.Uid;
        }
        // Item rows are keyed by owner id alone (a character's or a mail's): mail ids past the character's id.
        using GameStorage.Request other = test.Storage.Context();
        while (other.CreateMail(new Mail { Type = MailType.System, ReceiverId = -1 }) is { } made && made.Id <= test.CharacterId) { }
        return (test, uids);
    }
}
