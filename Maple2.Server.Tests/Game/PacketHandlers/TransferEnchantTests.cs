using System;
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

    // The output's row cannot be written: nothing is taken and no result is sent. Before, the gear and the meso were
    // stored as taken by then, and an output that neither the bag nor the mail took was lost. The next request gives
    // the outputs once, and a repeat of it gives nothing more.
    [Test]
    public void TheOutputIsNotStored_TakesNothing() {
        GameSession session = StartTransform(out Item gear);
        test.FailSave = TestGameSession.NewItem(OutputId);
        Transform(session, gear.Uid);
        test.FailSave = null;
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(GearId).Count(), Is.EqualTo(1));
            Assert.That(test.StoredInBag(gear.Uid), Is.True, "the gear is still the character's stored row");
            Assert.That(session.Currency.Meso, Is.EqualTo(1000));
            Assert.That(session.Item.Inventory.Find(OutputId), Is.Empty);
            Assert.That(test.Mailed(OutputId), Is.Zero);
            Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.TransferEnchant));
        });

        Transform(session, gear.Uid);
        Transform(session, gear.Uid);
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(GearId), Is.Empty);
            Assert.That(session.Currency.Meso, Is.EqualTo(900));
            Assert.That(session.Item.Inventory.Find(OutputId).Sum(item => item.Amount) + test.Mailed(OutputId), Is.EqualTo(3));
        });
    }

    // An item locked or waiting out its unlock time since the dialog opened is not transformed; one that expired is
    // refused by the bag's take (SaveConsumed), in both modes; an item that left the bag is not found.
    [TestCase("locked")]
    [TestCase("unlocking")]
    [TestCase("expired")]
    [TestCase("gone")]
    public void AnItemThatMayNotBeSpent_TransformsNothing(string state) {
        GameSession session = StartTransform(out Item gear);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        switch (state) {
            case "locked":
                gear.IsLocked = true;
                break;
            case "unlocking":
                gear.UnlockTime = now + 600;
                break;
            case "expired":
                gear.ExpiryTime = now - 60;
                break;
            case "gone":
                Assert.That(session.Item.Inventory.Remove(gear.Uid, out Item? _), Is.True);
                test.TakeSent();
                break;
        }

        Transform(session, gear.Uid);

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(1000));
            Assert.That(session.Item.Inventory.Get(gear.Uid) != null, Is.EqualTo(state != "gone"));
            Assert.That(session.Item.Inventory.Find(OutputId), Is.Empty);
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    private void Transform(GameSession session, long uid) => new TransferEnchantHandler { TableMetadata = test.TableMetadata }
        .Handle(session, TestGameSession.Packet(writer => writer.WriteLong(uid)));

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
