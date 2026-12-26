using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The glamour anvil (ItemExtractionScroll). The result takes the source's appearance, as the client's preview copies
// it (uiitemextractionscrolldialog.cpp:353), and every refusal gets a reply, after which the dialog leaves its
// waiting state (vfunc_67, :273).
public class ItemExtractionHandlerTests {
    private const int SourceId = 11400001;
    private const int ResultId = 11400002;
    private const int AnvilId = 30000001;
    private static readonly EquipColor Dye = new(new Color(1, 2, 3, 255), new Color(4, 5, 6, 255), new Color(7, 8, 9, 255), 11, 3);

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Item source = null!;
    private Item anvil = null!;

    private void Start(bool row = true, ItemTag anvilTag = ItemTag.ItemExtraction, int anvils = 1) {
        test = new TestGameSession();
        ItemMetadata sourceData = TestGameSession.Metadata(SourceId, slot: EquipSlot.CL, type: 1, slotMax: 1);
        ItemMetadata resultData = TestGameSession.Metadata(ResultId, slot: EquipSlot.CL, type: 1, slotMax: 1);
        ItemMetadata anvilData = TestGameSession.Metadata(AnvilId);
        anvilData = anvilData with { Property = anvilData.Property with { Tag = anvilTag } };
        test.Register(sourceData, resultData, anvilData);
        var entries = new Dictionary<int, ItemExtractionTable.Entry>();
        if (row) {
            entries[SourceId] = new ItemExtractionTable.Entry(SourceId, 1, 1, ResultId);
        }
        test.SetTable(new ItemExtractionTable(entries));
        Item storedSource = test.Store(sourceData);
        Item storedAnvil = test.Store(anvilData, amount: anvils);
        test.Start();
        source = session.Item.Inventory.Get(storedSource.Uid)!;
        anvil = session.Item.Inventory.Get(storedAnvil.Uid)!;
        source.GlamorForges = 1;
        source.Appearance = new ItemAppearance(Dye);
        test.TakeSent();
    }

    private void Extract() {
        new ItemExtractionHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteLong(anvil.Uid);
            writer.WriteLong(source.Uid);
        }));
    }

    private static string Hex(Maple2.PacketLib.Tools.ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    // Before, the result kept the fresh colour CreateItem gave it.
    [Test]
    public void Result_TakesTheSourcesDye() {
        Start();
        Extract();

        Item result = session.Item.Inventory.Find(ResultId).Single();
        Assert.Multiple(() => {
            Assert.That(result.Appearance, Is.Not.SameAs(source.Appearance));
            Assert.That(result.Appearance!.Color.Primary, Is.EqualTo(Dye.Primary));
            Assert.That(result.Appearance.Color.Tertiary, Is.EqualTo(Dye.Tertiary));
            Assert.That(result.Appearance.Color.Index, Is.EqualTo(Dye.Index));
            Assert.That(source.GlamorForges, Is.EqualTo(0));
        });
    }

    // ItemExtraction off: the client opens no extraction dialog (invenslot.cpp:1012), so nothing is extracted.
    [Test]
    public void FeatureOff_ExtractsNothing() {
        Start();
        test.SetFeaturesOff(ItemExtractionHandler.Feature);
        Extract();

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(ResultId), Is.Empty);
            Assert.That(source.GlamorForges, Is.EqualTo(1));
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    // Before, these requests got no reply and the dialog stayed waiting.
    [Test]
    public void NoRow_IsAnswered() {
        Start(row: false);
        Extract();
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(ItemExtractionPacket.Refused()) }));
    }

    [Test]
    public void SpentSource_IsAnswered() {
        Start();
        source.GlamorForges = 0;
        Extract();
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(ItemExtractionPacket.Refused()) }));
    }

    // A source that ran out while the dialog was open: global mode gives no item without an end and keeps the anvil. In
    // KMS2 mode it is extracted, as the KMS2 client offers it (0x140e4a920 does not look at the date).
    [Test]
    public void ExpiredSource_IsRefusedInGlobalModeOnly() {
        Start(anvils: 2);
        source.ExpiryTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60;
        Extract();

        int spent = ClientVersion.IsGms2 ? 0 : 1;
        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString).Contains(Hex(ItemExtractionPacket.Refused())), Is.EqualTo(ClientVersion.IsGms2));
            Assert.That(source.GlamorForges, Is.EqualTo(1 - spent));
            Assert.That(session.Item.Inventory.Get(anvil.Uid)!.Amount, Is.EqualTo(2 - spent));
            Assert.That(session.Item.Inventory.Find(ResultId).Count(), Is.EqualTo(spent));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void LockedOrExpiredAnvil_IsNotTaken(bool locked) {
        Start();
        if (locked) {
            anvil.IsLocked = true;
        } else {
            anvil.ExpiryTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60;
        }
        Extract();
        AssertNothingSpent(ItemExtractionPacket.InsufficientAnvils(), forges: 1);
    }

    // The request sent twice: one result for one anvil, although a second anvil is there.
    [Test]
    public void SecondRequest_PaysNothing() {
        Start(anvils: 2);
        Extract();
        Assert.That(session.Item.Inventory.Get(anvil.Uid)!.Amount, Is.EqualTo(1));
        test.TakeSent();

        Extract();

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(ItemExtractionPacket.Refused()) }));
            Assert.That(session.Item.Inventory.Get(anvil.Uid)!.Amount, Is.EqualTo(1));
            Assert.That(session.Item.Inventory.Find(ResultId).Count(), Is.EqualTo(1));
        });
    }

    private void AssertNothingSpent(Maple2.PacketLib.Tools.ByteWriter answer, int forges) => Assert.Multiple(() => {
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(answer) }));
        Assert.That(source.GlamorForges, Is.EqualTo(forges));
        Assert.That(session.Item.Inventory.Get(anvil.Uid)!.Amount, Is.EqualTo(1));
        Assert.That(session.Item.Inventory.Find(ResultId), Is.Empty);
    });

    [Test]
    public void NotAnAnvil_IsAnsweredAsLackingAnvils() {
        Start(anvilTag: ItemTag.None);
        Extract();
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(ItemExtractionPacket.InsufficientAnvils()) }));
    }

    // The anvil, the source's forge count and the result are stored together, at once.
    [Test]
    public void Extraction_IsStoredAtOnce() {
        Start();

        Extract();

        Item result = session.Item.Inventory.Find(ResultId).Single();
        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        Assert.Multiple(() => {
            Assert.That(source.GlamorForges, Is.Zero);
            Assert.That(db.GetItem(source.Uid)!.GlamorForges, Is.Zero);
            Assert.That(test.Row(anvil.Uid)!.OwnerId, Is.Zero);
            Assert.That(test.Row(result.Uid)!.OwnerId, Is.EqualTo(test.CharacterId));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The result's row not stored: refused, no anvil spent, the source's forge count kept. Before, the anvils were
    // spent first and the handler threw.
    [Test]
    public void ResultNotStored_SpendsNoAnvil() {
        Start();
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added && entry.Entity.GetType().Name == "Item");
        Assert.DoesNotThrow(Extract);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(ItemExtractionPacket.Refused()) }));
            Assert.That(session.Item.Inventory.Find(ResultId), Is.Empty);
            Assert.That(session.Item.Inventory.Get(anvil.Uid)?.Amount, Is.EqualTo(1));
            Assert.That(source.GlamorForges, Is.EqualTo(1));
        });
    }

    // The anvil leaves the bag between its save and the commit: nothing is given, and the rows say so at once. Before,
    // the stored source kept the lowered forge count until the next session save, so a stop before it kept that for good.
    [Test]
    public void Extraction_AnAnvilGoneAtTheCommit_IsWrittenBack() {
        Start();
        test.LoseAtCommit(anvil.Uid);

        Extract();

        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(anvil.Uid), Is.Null, "the anvil left at the commit");
            Assert.That(source.GlamorForges, Is.EqualTo(1));
            Assert.That(db.GetItem(source.Uid)!.GlamorForges, Is.EqualTo(1));
            Assert.That(session.Item.Inventory.Find(ResultId), Is.Empty);
            Assert.That(test.Rows().Where(row => row.ItemId == ResultId && row.OwnerId == test.CharacterId), Is.Empty);
        });
    }

    [TearDown]
    public void TearDown() => TestGameSession.KeepAtCommit();
}
