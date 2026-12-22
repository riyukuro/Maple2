using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The enchant transform's outputs: each one reaches the bag or the mail.
public class TransferEnchantTests {
    private const int GearId = 11300001;
    private const int OutputId = 20000004;
    private TestGameSession test = null!;

    // The bag's write of the output fails: the output comes by mail and the result is sent. Before, the output's
    // row was made first, and its failed write threw after the gear and the meso were taken.
    [Test]
    public void FailedBagWrite_MailsTheOutput() {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(GearId, EquipSlot.CP, slotMax: 1), TestGameSession.Metadata(OutputId));
        GameSession session = test.Start();
        // Items are owned by a character, account or mail id; the in-memory database starts each at 1, so one mail
        // id is used up first (see BagSplitTests.Mail).
        using (GameStorage.Request db = test.Storage.Context()) {
            db.CreateMail(new Mail { ReceiverId = test.CharacterId + 1, Type = MailType.System, Title = "t", Content = "c" });
        }
        Item gear = session.Field!.ItemDrop.CreateItem(GearId)!;
        Assert.That(session.Item.Inventory.Add(gear, commit: true), Is.True);
        gear = session.Item.Inventory.Find(GearId).Single();
        test.SetTable(new ItemEnchantTransformTable([
            new ItemEnchantTransformTable.Entry(gear.Rarity, 0, 0, [(int) gear.Type.Type], [GearId], 100,
                [new ItemEnchantTransformTable.Output(OutputId, 1, 3)]),
        ]));
        session.Currency.Meso = 1000;
        test.TakeSent();
        // The first new item row (the bag's) fails; the mail's goes through.
        int failed = 0;
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added
                                                                               && entry.Entity.GetType().Name == "Item")
                                   && failed++ == 0;

        new TransferEnchantHandler { TableMetadata = test.TableMetadata }
            .Handle(session, TestGameSession.Packet(writer => writer.WriteLong(gear.Uid)));
        test.FailSave = null;

        using GameStorage.Request reload = test.Storage.Context();
        int mailed = reload.GetAllMail(test.CharacterId).SelectMany(mail => mail.Items).Where(item => item.Id == OutputId).Sum(item => item.Amount);
        using var context = new Ms2Context(test.Options);
        Assert.Multiple(() => {
            Assert.That(failed, Is.GreaterThan(1));
            Assert.That(mailed, Is.EqualTo(3));
            Assert.That(context.Item.Count(row => row.ItemId == OutputId && row.OwnerId == 0), Is.Zero);
            Assert.That(session.Item.Inventory.Find(GearId), Is.Empty);
            Assert.That(session.Currency.Meso, Is.EqualTo(900));
            Assert.That(test.TakeSentOps(), Does.Contain(SendOp.TransferEnchant));
        });
    }

    // Neither the bag nor the mail can store the output: the session keeps it, and its next save mails it once. Before, the
    // gear and the meso were gone and the output with them.
    [Test]
    public void FailedBagAndMailWrite_MailsTheOutputAtTheNextSave() {
        GameSession session = StartTransform(out Item gear);
        using (GameStorage.Request db = test.Storage.Context()) {
            db.CreateMail(new Mail { ReceiverId = test.CharacterId + 1, Type = MailType.System, Title = "t", Content = "c" });
        }
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added
                                                                               && entry.Entity.GetType().Name == "Item");
        new TransferEnchantHandler { TableMetadata = test.TableMetadata }
            .Handle(session, TestGameSession.Packet(writer => writer.WriteLong(gear.Uid)));
        test.FailSave = null;
        Assert.That(session.Item.Inventory.Find(GearId), Is.Empty);
        Assert.That(MailedOutputs(), Is.Zero);

        session.SessionSave();
        session.SessionSave();

        Assert.Multiple(() => {
            Assert.That(MailedOutputs(), Is.EqualTo(3));
            Assert.That(session.Item.Inventory.Find(OutputId), Is.Empty);
        });
    }

    private int MailedOutputs() {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetAllMail(test.CharacterId).SelectMany(mail => mail.Items).Where(item => item.Id == OutputId).Sum(item => item.Amount);
    }

    // EnchantTransform01 off: the inventory hides the transform button (uiinventorydialog.cpp:1008), so nothing is
    // transformed and nothing paid.
    [Test]
    public void FeatureOff_TransformsNothing() {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(GearId, EquipSlot.CP, slotMax: 1), TestGameSession.Metadata(OutputId));
        GameSession session = test.Start();
        Item gear = session.Field!.ItemDrop.CreateItem(GearId)!;
        Assert.That(session.Item.Inventory.Add(gear, commit: true), Is.True);
        gear = session.Item.Inventory.Find(GearId).Single();
        test.SetTable(new ItemEnchantTransformTable([
            new ItemEnchantTransformTable.Entry(gear.Rarity, 0, 0, [(int) gear.Type.Type], [GearId], 100,
                [new ItemEnchantTransformTable.Output(OutputId, 1, 3)]),
        ]));
        session.Currency.Meso = 1000;
        test.SetFeaturesOff(TransferEnchantHandler.Feature);
        test.TakeSent();

        new TransferEnchantHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => writer.WriteLong(gear.Uid)));

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(1000));
            Assert.That(session.Item.Inventory.Find(GearId).Count(), Is.EqualTo(1));
            Assert.That(session.Item.Inventory.Find(OutputId), Is.Empty);
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    // A spend while the gear leaves the bag (another thread) cannot skip the fee: the fee was held before. Before,
    // the take after the gear's consume threw with the gear gone and no output given.
    [Test]
    public void ASpendWhileTheGearLeaves_CannotSkipTheFee() {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(GearId, EquipSlot.CP, slotMax: 1), TestGameSession.Metadata(OutputId));
        GameSession session = test.Start();
        Item gear = session.Field!.ItemDrop.CreateItem(GearId)!;
        Assert.That(session.Item.Inventory.Add(gear, commit: true), Is.True);
        gear = session.Item.Inventory.Find(GearId).Single();
        test.SetTable(new ItemEnchantTransformTable([
            new ItemEnchantTransformTable.Entry(gear.Rarity, 0, 0, [(int) gear.Type.Type], [GearId], 100,
                [new ItemEnchantTransformTable.Output(OutputId, 1, 3)]),
        ]));
        session.Currency.Meso = 1000;
        test.TakeSent();
        long spent = -1;
        test.OnSend = packet => {
            if (spent >= 0 || TestGameSession.Op(packet) != SendOp.ItemInventory) {
                return;
            }
            long left = session.Currency.Meso;
            spent = session.Currency.TryTakeMeso(left, notify: false) ? left : 0;
        };

        Assert.DoesNotThrow(() => new TransferEnchantHandler { TableMetadata = test.TableMetadata }
            .Handle(session, TestGameSession.Packet(writer => writer.WriteLong(gear.Uid))));
        test.OnSend = null;

        Assert.Multiple(() => {
            Assert.That(spent, Is.EqualTo(900));
            Assert.That(session.Currency.Meso, Is.Zero);
            Assert.That(session.Item.Inventory.Find(GearId), Is.Empty);
            Assert.That(session.Item.Inventory.Find(OutputId).Sum(item => item.Amount), Is.EqualTo(3));
            Assert.That(test.TakeSentOps(), Does.Contain(SendOp.TransferEnchant));
        });
    }

    private GameSession StartTransform(out Item gear) {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(GearId, EquipSlot.CP, slotMax: 1), TestGameSession.Metadata(OutputId));
        GameSession session = test.Start();
        gear = session.Field!.ItemDrop.CreateItem(GearId)!;
        Assert.That(session.Item.Inventory.Add(gear, commit: true), Is.True);
        gear = session.Item.Inventory.Find(GearId).Single();
        test.SetTable(new ItemEnchantTransformTable([
            new ItemEnchantTransformTable.Entry(gear.Rarity, 0, 0, [(int) gear.Type.Type], [GearId], 100,
                [new ItemEnchantTransformTable.Output(OutputId, 1, 3)]),
        ]));
        session.Currency.Meso = 1000;
        test.TakeSent();
        return session;
    }

    // The gear and the meso are stored taken in one save at the transform, before the output's row is made. Before,
    // both were taken in memory only until the session save while the output's row was stored at once: a crash in
    // between kept the output and gave the gear and the meso back.
    [Test]
    public void Transform_StoresThePriceBeforeTheOutput() {
        GameSession session = StartTransform(out Item gear);

        new TransferEnchantHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => writer.WriteLong(gear.Uid)));

        using var context = new Ms2Context(test.Options);
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(OutputId).Sum(item => item.Amount), Is.EqualTo(3));
            Assert.That(test.Row(gear.Uid)?.OwnerId, Is.EqualTo(0), "the gear is stored taken at the transform");
            Assert.That(context.Character.AsNoTracking().Single(character => character.Id == test.CharacterId).Currency.Meso,
                Is.EqualTo(900), "the meso is stored taken at the transform");
        });
    }

    // A refused save takes nothing and gives nothing; the meso comes back.
    [Test]
    public void Transform_RefusedSave_GivesNothing() {
        GameSession session = StartTransform(out Item gear);
        test.FailSave = _ => true;

        new TransferEnchantHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => writer.WriteLong(gear.Uid)));
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(1000));
            Assert.That(session.Item.Inventory.Find(GearId).Count(), Is.EqualTo(1));
            Assert.That(session.Item.Inventory.Find(OutputId), Is.Empty);
            Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.TransferEnchant));
        });
    }
}
