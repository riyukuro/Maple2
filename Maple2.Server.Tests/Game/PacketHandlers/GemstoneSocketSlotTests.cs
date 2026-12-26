using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using static Maple2.Model.Error.ItemSocketError;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// ItemSocketSystem 8 and 10 (gem put-on and take-off) name a socket slot from 0. The item's Sockets array holds the
// open sockets only, so slot UnlockSlots is the first locked one and slot MaxSlots is past the last.
public class GemstoneSocketSlotTests {
    private TestGameSession test = null!;
    private Item gear = null!;
    private Item gem = null!;

    // The earring 11200001 (subtype 12, an accessory) with an accessory gem (equipPart 3) by default.
    private GameSession Start(int gemPart = 3, int skinType = 0, bool gemRow = true) {
        test = new TestGameSession();
        var rows = new Dictionary<int, GemstoneUpgradeTable.Entry>();
        if (gemRow) {
            rows[40200001] = new(1, 40200002, [], gemPart);
        }
        test.SetTable(new GemstoneUpgradeTable(rows));
        ItemMetadata gearData = TestGameSession.Metadata(11200001, type: 1);
        gear = test.Store(gearData with { Property = gearData.Property with { SkinType = skinType } });
        gem = test.Store(TestGameSession.Metadata(40200001, type: 13), amount: 1);
        // The price of taking a gem out: the global client asks for the fragments, mesos do not stand in for them.
        ItemMetadata fragment = TestGameSession.Metadata(40100001, type: 2, slotMax: 30000);
        if (ClientVersion.IsGms2) {
            test.Store(fragment with { Property = fragment.Property with { Tag = ItemTag.CrystalPiece } }, amount: 1000);
        }
        GameSession session = test.Start();
        test.TakeSent();
        gear = session.Item.Inventory.Get(gear.Uid)!;
        gear.Socket = new ItemSocket(3, 1);
        return session;
    }

    private void Equip(GameSession session, byte slot) {
        new ItemSocketHandler { ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(8);
            writer.WriteLong(gear.Uid);
            writer.WriteLong(gem.Uid);
            writer.WriteByte(slot);
        }));
    }

    private void Unequip(GameSession session, byte slot) {
        new ItemSocketHandler { ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(10);
            writer.WriteLong(gear.Uid);
            writer.WriteByte(slot);
        }));
    }

    // A gem taken off with no session save after it (a crash): the stored rows have it in the bag and the socket empty,
    // once, as the player saw it. The next bag save changes nothing.
    [Test]
    public void TakeOff_IsStoredAtOnceWithTheSocketEmptied() {
        GameSession session = Start();
        test.EnterMap(TestGameSession.Map(90000100));
        session.Currency.Meso = 1_000_000;
        Equip(session, 0);
        Save(session);
        Assert.That(GemRows(), Is.Zero);

        Unequip(session, 0);
        Assert.That(gear.Socket!.Sockets[0], Is.Null);
        Assert.That(session.Item.Inventory.Find(40200001).Sum(item => item.Amount), Is.EqualTo(1));
        int rows = GemRows();
        ItemSocket? stored;
        using (Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context()) {
            stored = db.GetItem(gear.Uid)?.Socket;
        }
        Save(session);

        Assert.Multiple(() => {
            Assert.That(rows, Is.EqualTo(1), "no save: the gem is in the bag");
            Assert.That(stored?.UnlockSlots, Is.EqualTo(gear.Socket.UnlockSlots));
            Assert.That(stored?.Sockets[0], Is.Null, "no save: the socket is empty");
            Assert.That(GemRows(), Is.EqualTo(1), "saved: as before the save");
        });
    }

    private void Save(GameSession session) {
        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        session.Item.Inventory.Save(db);
    }

    private int GemRows() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(context.Item)
            .Where(row => row.ItemId == 40200001 && row.OwnerId == test.CharacterId).AsEnumerable().Sum(row => row.Amount);
    }

    private string[] Sent() {
        return test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.ItemSocketSystem).Select(Convert.ToHexString).ToArray();
    }

    [Test]
    public void PutOn_TheFirstLockedSlot_IsRefusedAsLocked() {
        GameSession session = Start();

        Equip(session, 1);

        Assert.That(Sent(), Is.EqualTo(new[] { Convert.ToHexString(ItemSocketPacket.Error(error: s_itemsocketsystem_error_socket_lock).ToArray()) }));
        Assert.That(session.Item.Inventory.Get(gem.Uid, InventoryType.Gemstone), Is.Not.Null);
        Assert.That(gear.Socket!.Sockets, Has.Length.EqualTo(1));
    }

    // A gem whose metadata has no option rows has no stats; the bag writes it with the default stats, and it is
    // socketed with them instead of being consumed and then lost to a throw.
    [Test]
    public void PutOn_AGemWithoutStats_IsSocketed() {
        GameSession session = Start();
        Item bagGem = session.Item.Inventory.Get(gem.Uid, InventoryType.Gemstone)!;
        bagGem.Stats = null;

        Equip(session, 0);

        Assert.That(session.Item.Inventory.Get(gem.Uid, InventoryType.Gemstone), Is.Null);
        Assert.That(gear.Socket!.Sockets[0], Is.Not.Null);
        Assert.That(gear.Socket!.Sockets[0]!.ItemId, Is.EqualTo(40200001));
        Assert.That(gear.Socket!.Sockets[0]!.Stats, Is.Not.Null);
    }

    // The client offers a socket only the gems whose equipPart fits the item (HasGemStoneMask): an accessory gem
    // (part 3) for an accessory, an outfit gem (part 4) for an outfit, and no gem without a gemstone upgrade row.
    // Before, any gem was socketed.
    [TestCase(3, 0, true, ExpectedResult = true)]
    [TestCase(4, 1, true, ExpectedResult = true)]
    [TestCase(3, 1, true, ExpectedResult = false)]
    [TestCase(4, 0, true, ExpectedResult = false)]
    [TestCase(0, 0, true, ExpectedResult = true)]
    [TestCase(3, 0, false, ExpectedResult = false)]
    public bool PutOn_OnlyAGemThatFitsTheItem(int gemPart, int skinType, bool gemRow) {
        GameSession session = Start(gemPart, skinType, gemRow);

        Equip(session, 0);

        bool socketed = gear.Socket!.Sockets[0] != null;
        Assert.That(session.Item.Inventory.Get(gem.Uid, InventoryType.Gemstone), socketed ? Is.Null : Is.Not.Null);
        if (!socketed) {
            Assert.That(Sent(), Is.EqualTo(new[] { Convert.ToHexString(ItemSocketPacket.Error(error: s_itemsocketsystem_error_invalid_target_gemstone).ToArray()) }));
        }
        return socketed;
    }

    [Test]
    public void PutOn_PastTheLastSlot_IsRefused() {
        GameSession session = Start();

        Equip(session, 3);

        Assert.That(Sent(), Is.EqualTo(new[] { Convert.ToHexString(ItemSocketPacket.Error(code: 8).ToArray()) }));
        Assert.That(session.Item.Inventory.Get(gem.Uid, InventoryType.Gemstone), Is.Not.Null);
    }

    [Test]
    public void TakeOff_TheFirstLockedSlot_IsRefusedAsLocked() {
        GameSession session = Start();

        Unequip(session, 1);

        Assert.That(Sent(), Is.EqualTo(new[] { Convert.ToHexString(ItemSocketPacket.Error(error: s_itemsocketsystem_error_socket_lock).ToArray()) }));
    }

    [Test]
    public void TakeOff_PastTheLastSlot_IsRefused() {
        GameSession session = Start();

        Unequip(session, 3);

        Assert.That(Sent(), Is.EqualTo(new[] { Convert.ToHexString(ItemSocketPacket.Error(code: 10).ToArray()) }));
    }
}
