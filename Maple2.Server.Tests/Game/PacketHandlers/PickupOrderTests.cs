using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The original server gives the looter the meso or the item first, then sends FieldPickupItem, then
// FieldRemoveItem; a meso drop picked up comes with the pickup code (21).
public class PickupOrderTests {
    private const int Stackable = 20000002;
    private const int Meso = 90000001;
    private TestGameSession test = null!;

    private GameSession Start() {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(Stackable), TestGameSession.Metadata(Meso));
        GameSession session = test.Start();
        test.TakeSent();
        return session;
    }

    private FieldItem Drop(GameSession session, int itemId) {
        Item item = session.Field!.ItemDrop.CreateItem(itemId)!;
        item.Amount = 50;
        FieldItem drop = session.Field.SpawnItem(session.Player.Position, session.Player.Rotation, item, null);
        test.TakeSent();
        return drop;
    }

    private List<byte[]> Sent(params SendOp[] ops) =>
        test.TakeSent().Where(packet => ops.Contains(TestGameSession.Op(packet))).ToList();

    [Test]
    public void AMesoPickup_IsTheMesoWithThePickupCodeBeforeTheFieldPackets() {
        GameSession session = Start();
        FieldItem drop = Drop(session, Meso);

        new MesoPickupHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteInt(drop.ObjectId);
        }));

        List<byte[]> sent = Sent(SendOp.Meso, SendOp.FieldPickupItem, SendOp.FieldRemoveItem);
        Assert.Multiple(() => {
            Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.Meso, SendOp.FieldPickupItem, SendOp.FieldRemoveItem }));
            Assert.That(BitConverter.ToInt64(sent[0], 2), Is.EqualTo(50));
            Assert.That(BitConverter.ToInt32(sent[0], 10), Is.EqualTo(CurrencyPacket.MesoPickup).And.EqualTo(21));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A meso drop a pet picks up comes as RequestItemPickup: the same order and code.
    [Test]
    public void AMesoPickedAsAnItem_IsTheMesoWithThePickupCodeBeforeTheFieldPackets() {
        GameSession session = Start();
        FieldItem drop = Drop(session, Meso);

        new ItemPickupHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteInt(drop.ObjectId);
            writer.WriteBool(false);
        }));

        List<byte[]> sent = Sent(SendOp.Meso, SendOp.FieldPickupItem, SendOp.FieldRemoveItem);
        Assert.Multiple(() => {
            Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.Meso, SendOp.FieldPickupItem, SendOp.FieldRemoveItem }));
            Assert.That(BitConverter.ToInt32(sent[0], 10), Is.EqualTo(21));
        });
    }

    [Test]
    public void AnItemPickup_IsTheInventoryUpdateBeforeTheFieldPackets() {
        GameSession session = Start();
        FieldItem drop = Drop(session, Stackable);

        new ItemPickupHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteInt(drop.ObjectId);
            writer.WriteBool(false);
        }));

        List<SendOp> ops = Sent(SendOp.ItemInventory, SendOp.FieldPickupItem, SendOp.FieldRemoveItem).Select(TestGameSession.Op).ToList();
        Assert.Multiple(() => {
            Assert.That(ops, Has.Count.GreaterThanOrEqualTo(3));
            Assert.That(ops.TakeLast(2), Is.EqualTo(new[] { SendOp.FieldPickupItem, SendOp.FieldRemoveItem }));
            Assert.That(ops.Take(ops.Count - 2), Is.All.EqualTo(SendOp.ItemInventory));
            Assert.That(session.Item.Inventory.Find(Stackable).Sum(item => item.Amount), Is.EqualTo(50));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    private void Pick(GameSession session, FieldItem drop) =>
        new ItemPickupHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteInt(drop.ObjectId);
            writer.WriteBool(false);
        }));

    // A pickup that throws before the looter has anything leaves the drop on the field, for the next try.
    [Test]
    public void APickupThatGivesNothing_LeavesTheDrop() {
        GameSession session = Start();
        FieldItem drop = Drop(session, Stackable);

        Assert.Throws<InvalidOperationException>(() =>
            session.Field!.PickupItem(session.Player, drop.ObjectId, out _, deliver: _ => throw new InvalidOperationException()));

        Assert.That(Sent(SendOp.FieldPickupItem, SendOp.FieldRemoveItem), Is.Empty);
        Assert.That(session.Field!.TryGetItem(drop.ObjectId, out FieldItem? left) && ReferenceEquals(left, drop), Is.True);
        Pick(session, drop);
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(Stackable).Sum(item => item.Amount), Is.EqualTo(50));
            Assert.That(session.Field.TryGetItem(drop.ObjectId, out _), Is.False);
        });
    }

    // One that throws after the bag or the wallet has the amount is a pickup: put back, the drop would give it twice.
    [TestCase(Stackable, SendOp.ItemInventory)]
    [TestCase(Meso, SendOp.Meso)]
    public void APickupThatFailsAfterTheGive_IsNotGivenTwice(int itemId, SendOp update) {
        GameSession session = Start();
        FieldItem drop = Drop(session, itemId);
        long meso = session.Currency.Meso;
        bool thrown = false;
        test.OnSend = packet => {
            if (!thrown && TestGameSession.Op(packet) == update) {
                thrown = true;
                throw new InvalidOperationException("The test made this packet fail");
            }
        };

        Pick(session, drop);
        test.OnSend = null;

        Assert.That(thrown, Is.True);
        Assert.That(Sent(SendOp.FieldPickupItem, SendOp.FieldRemoveItem).Select(TestGameSession.Op),
            Is.EqualTo(new[] { SendOp.FieldPickupItem, SendOp.FieldRemoveItem }));
        Pick(session, drop);
        Assert.Multiple(() => {
            Assert.That(session.Field!.TryGetItem(drop.ObjectId, out _), Is.False);
            Assert.That(session.Item.Inventory.Find(Stackable).Sum(item => item.Amount), Is.EqualTo(itemId == Stackable ? 50 : 0));
            Assert.That(session.Currency.Meso - meso, Is.EqualTo(itemId == Meso ? 50 : 0));
        });
    }
}
