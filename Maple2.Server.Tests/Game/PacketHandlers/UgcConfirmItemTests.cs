using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game.Manager;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using StoredItem = Maple2.Model.Game.Item;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The design upload's confirmation (Ugc 3): the paid design becomes an item of the character.
public class UgcConfirmItemTests {
    private const int Design = 11300902;
    private const int Town = 90000100;
    private const int Furniture = 50400013;
    private TestGameSession test = null!;

    // Ugc 1 or 3: the mode, the upload head (kind 1, an item, this character, the upload's uid), then for Ugc 1 the
    // item's part.
    private ByteReader Packet(GameSession session, byte mode, long ugcUid, UgcType type = UgcType.Item, int itemId = Design, bool voucher = false) => TestGameSession.Packet(writer => {
        writer.WriteByte(mode);
        if (mode == 1) {
            writer.WriteLong(0);
        }
        writer.WriteByte((byte) type);
        writer.WriteShort(0);
        writer.WriteInt(0);
        writer.WriteLong(session.AccountId);
        writer.WriteLong(session.CharacterId);
        writer.WriteUnicodeString("");
        writer.WriteUnicodeString("");
        writer.WriteLong(ugcUid);
        writer.WriteUnicodeString("");
        writer.WriteByte(0);
        writer.WriteByte(0);
        if (!ClientVersion.IsGms2) writer.WriteUnicodeString(""); // path
        if (mode == 1) {
            writer.WriteLong(0);
            writer.WriteInt(itemId);
            writer.WriteInt(1);
            writer.WriteUnicodeString("shirt");
            writer.WriteByte(0);
            writer.WriteLong(390);
            writer.WriteBool(voucher);
        }
    });

    // A full bag and a failed mail write: the confirmed design's row stays the character's (the next login places
    // or mails it).
    [Test]
    public void FullBagAndFailedMail_KeepsTheRow() {
        test = new TestGameSession();
        test.SetTable(new UgcDesignTable(new Dictionary<int, UgcDesignTable.Entry> {
            [Design] = new(1, MeretMarketCurrencyType.Meso, 390, 0, 0, true),
        }));
        test.Register(TestGameSession.Metadata(Design, EquipSlot.CL));
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        session.Currency.Meso = 5000;
        var handler = new UgcHandler {
            WebStorage = new WebStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(System.Guid.NewGuid().ToString()).Options,
                NullLogger<WebStorage>.Instance),
            ItemMetadata = session.ItemMetadata,
            TableMetadata = test.TableMetadata,
            World = null!,
        };
        handler.Handle(session, Packet(session, 1, 0));
        StoredItem staged = session.StagedUgcItem!;
        BagSplitTests.Bag(session, staged, (short) (session.Item.Inventory.Filter(_ => true, staged.Inventory).Count + 1), locked: 1);
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Modified
                                                                               && entry.Entity.GetType().Name == "Item");
        handler.Handle(session, Packet(session, 3, staged.Template!.Id));
        test.FailSave = null;

        using var context = new Ms2Context(test.Options);
        List<long> owners = context.Item.Where(row => row.ItemId == Design && !row.IsLocked).Select(row => row.OwnerId).ToList();
        Assert.Multiple(() => {
            Assert.That(owners, Is.EqualTo(new[] { test.CharacterId }));
            Assert.That(session.Item.Inventory.Find(Design).All(item => item.IsLocked), Is.True, "not in the bag");
        });
    }

    // The design's row cannot be written at the confirmation: the fee taken at the upload goes back, once (a later
    // Ugc 0 gives nothing more), and no row is left. Before, the fee was lost.
    [Test]
    public void FailedItemWrite_GivesTheFeeBack() {
        test = new TestGameSession();
        test.SetTable(new UgcDesignTable(new Dictionary<int, UgcDesignTable.Entry> {
            [Design] = new(1, MeretMarketCurrencyType.Meso, 390, 0, 0, true),
        }));
        test.Register(TestGameSession.Metadata(Design, EquipSlot.CL));
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        session.Currency.Meso = 5000;
        var handler = new UgcHandler {
            WebStorage = new WebStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(System.Guid.NewGuid().ToString()).Options,
                NullLogger<WebStorage>.Instance),
            ItemMetadata = session.ItemMetadata,
            TableMetadata = test.TableMetadata,
            World = null!,
        };
        handler.Handle(session, Packet(session, 1, 0));
        StoredItem staged = session.StagedUgcItem!;
        long paid = session.Currency.Meso;
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added
                                                                               && entry.Entity.GetType().Name == "Item");
        try {
            handler.Handle(session, Packet(session, 3, staged.Template!.Id));
        } finally {
            test.FailSave = null;
        }
        long afterConfirm = session.Currency.Meso;
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(0)));

        using var context = new Ms2Context(test.Options);
        Assert.Multiple(() => {
            Assert.That(paid, Is.EqualTo(5000 - 390));
            Assert.That(afterConfirm, Is.EqualTo(5000));
            Assert.That(session.Currency.Meso, Is.EqualTo(5000));
            Assert.That(context.Item.Count(row => row.ItemId == Design), Is.Zero);
            Assert.That(session.Item.Inventory.Find(Design), Is.Empty);
        });
    }

    // The confirmation stores the fee with the design's row: the row was written at once and the fee taken in memory
    // only, so a crash before the next save kept the design and gave the fee back.
    [Test]
    public void Confirm_StoresTheFee() {
        test = new TestGameSession();
        test.SetTable(new UgcDesignTable(new Dictionary<int, UgcDesignTable.Entry> {
            [Design] = new(1, MeretMarketCurrencyType.Meso, 390, 0, 0, true),
        }));
        test.Register(TestGameSession.Metadata(Design, EquipSlot.CL));
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        session.Currency.Meso = 5000;
        UgcHandler handler = Handler(session);
        handler.Handle(session, Packet(session, 1, 0));
        StoredItem staged = session.StagedUgcItem!;

        handler.Handle(session, Packet(session, 3, staged.Template!.Id));

        using var context = new Ms2Context(test.Options);
        Assert.Multiple(() => {
            Assert.That(context.Item.Count(row => row.ItemId == Design), Is.EqualTo(1));
            Assert.That(session.Currency.Meso, Is.EqualTo(5000 - 390));
            Assert.That(context.Character.AsNoTracking().Single(row => row.Id == session.CharacterId).Currency.Meso, Is.EqualTo(5000 - 390));
        });
    }

    // A design paid with the bag's last design coupon: the coupon left the bag as a whole stack, its row still the
    // character's until the upload ends. The confirmation stores it as gone, with the fee.
    [Test]
    public void Confirm_PaidWithTheLastCoupon_StoresTheCouponAsGone() {
        const int coupon = 20300581;
        test = new TestGameSession();
        test.SetTable(new UgcDesignTable(new Dictionary<int, UgcDesignTable.Entry> {
            [Design] = new(1, MeretMarketCurrencyType.Meso, 390, 0, 0, true),
        }));
        test.Register(TestGameSession.Metadata(Design, EquipSlot.CL));
        ItemMetadata metadata = TestGameSession.Metadata(coupon, slotMax: 999);
        StoredItem taken = test.Store(metadata with { Property = metadata.Property with { Tag = ItemTag.FreeDesignCoupon } });
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        UgcHandler handler = Handler(session);
        handler.Handle(session, Packet(session, 1, 0, voucher: true));
        StoredItem staged = session.StagedUgcItem!;
        Assert.That(session.Item.Inventory.Get(taken.Uid), Is.Null);

        handler.Handle(session, Packet(session, 3, staged.Template!.Id));

        using var context = new Ms2Context(test.Options);
        Assert.That(context.Item.AsNoTracking().Where(row => row.Id == taken.Uid).Select(row => row.OwnerId).Single(), Is.EqualTo(0));
    }

    // 89020013: <condition type="item_design" code="1,2,7" value="1" /> and 90000560: <condition type="item_design"
    // value="1" />: the confirmed design counts with its kind (1, an item) for both; a row of another kind (2,
    // furniture) does not count it.
    [Test]
    public void ItemDesign_89020013_90000560_TheKindOfTheDesign() {
        test = new TestGameSession();
        test.SetTable(new UgcDesignTable(new Dictionary<int, UgcDesignTable.Entry> {
            [Design] = new(1, MeretMarketCurrencyType.Meso, 390, 0, 0, true),
        }));
        test.Register(TestGameSession.Metadata(Design, EquipSlot.CL));
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        session.Currency.Meso = 5000;
        Quest quest = test.StartQuest(TestGameSession.QuestData(91000001) with {
            Conditions = [
                new ConditionMetadata(ConditionType.item_design, 1, new ConditionMetadata.Parameters(Integers: [1, 2, 7]), null),
                new ConditionMetadata(ConditionType.item_design, 1, null, null),
                new ConditionMetadata(ConditionType.item_design, 1, new ConditionMetadata.Parameters(Integers: [2]), null),
            ],
        });
        UgcHandler handler = Handler(session);
        handler.Handle(session, Packet(session, 1, 0));
        Assert.That(quest.Conditions.Values.Select(condition => condition.Counter), Is.EqualTo(new long[] { 0, 0, 0 }));

        handler.Handle(session, Packet(session, 3, session.StagedUgcItem!.Template!.Id));

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions.Values.Select(condition => condition.Counter), Is.EqualTo(new long[] { 1, 1, 0 }));
    }

    // 23100186: <condition type="banner" value="1" />: the confirmation of a paid banner upload counts; one with no
    // charged upload (its fee given back, or none taken) shows nothing and does not count.
    [Test]
    public void Banner_23100186_APaidUploadsConfirmation() {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        Quest quest = test.StartQuest(TestGameSession.QuestData(91000001) with {
            Conditions = [new ConditionMetadata(ConditionType.banner, 1, null, null)],
        });
        var webStorage = new WebStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(System.Guid.NewGuid().ToString()).Options,
            NullLogger<WebStorage>.Instance);
        UgcHandler handler = new() { WebStorage = webStorage, ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata, World = null! };
        const long bannerId = 2000001;
        long ugcUid;
        using (WebStorage.Request web = webStorage.Context()) {
            ugcUid = web.CreateUgc(UgcType.Banner, session.CharacterId, bannerId, System.DateTime.UtcNow.AddMinutes(5))!.Id;
        }
        var slot = new Maple2.Model.Game.Ugc.BannerSlot(bannerId, 20501231, 12) {
            OwnerId = session.CharacterId,
            Template = new UgcItemLook { Id = ugcUid, CharacterId = session.CharacterId },
        };
        using (GameStorage.Request db = test.Storage.Context()) {
            db.AddBannerSlot(slot);
        }
        // The banner on the field the player stands in (the test field is made without its constructor).
        var banners = new System.Collections.Concurrent.ConcurrentDictionary<long, Maple2.Server.Game.Model.Field.FieldUgcBanner>();
        typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("Banners")!.SetValue(session.Field, banners);
        var banner = new Maple2.Server.Game.Model.Field.FieldUgcBanner(session.Field!, bannerId, Town, [slot]);
        banners[bannerId] = banner;

        session.StagedBanner = banner;
        handler.Handle(session, Packet(session, 3, ugcUid, UgcType.Banner));
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(0));
        session.UgcFees.Paid(new Maple2.Model.Validators.UgcPendingFee(session.CharacterId, ugcUid, MeretMarketCurrencyType.Meret, 100, 0));
        session.StagedBanner = banner;
        handler.Handle(session, Packet(session, 3, ugcUid, UgcType.Banner));

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
    }

    private WebStorage webStorage = null!;

    private UgcHandler Handler(GameSession session) => new() {
        WebStorage = webStorage = new WebStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(System.Guid.NewGuid().ToString()).Options,
            NullLogger<WebStorage>.Instance),
        ItemMetadata = session.ItemMetadata,
        TableMetadata = test.TableMetadata,
        World = null!,
    };

    // The paid upload's confirmation finds no staged design of it (here the staged item went, as when a later
    // upload replaced it): the fee goes back, once. Before, Finish took the fee and the confirmation returned.
    [Test]
    public void NoStagedDesign_GivesTheFeeBack() {
        test = new TestGameSession();
        test.SetTable(new UgcDesignTable(new Dictionary<int, UgcDesignTable.Entry> {
            [Design] = new(1, MeretMarketCurrencyType.Meso, 390, 0, 0, true),
        }));
        test.Register(TestGameSession.Metadata(Design, EquipSlot.CL));
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        session.Currency.Meso = 5000;
        UgcHandler handler = Handler(session);
        handler.Handle(session, Packet(session, 1, 0));
        long ugcUid = session.StagedUgcItem!.Template!.Id;
        long paid = session.Currency.Meso;
        session.StagedUgcItem = null;
        handler.Handle(session, Packet(session, 3, ugcUid));
        long afterConfirm = session.Currency.Meso;
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(0)));

        Assert.Multiple(() => {
            Assert.That(paid, Is.EqualTo(5000 - 390));
            Assert.That(afterConfirm, Is.EqualTo(5000));
            Assert.That(session.Currency.Meso, Is.EqualTo(5000));
        });
    }

    // A furniture design that the furnishing storage does not take (its write fails): the fee goes back and no row
    // is left.
    [Test]
    public void FurnishingNotTaken_GivesTheFeeBack() => FurnishingRefused(context => context.ChangeTracker.Entries()
        .Any(entry => entry.State == EntityState.Added && entry.Entity.GetType().Name == "Item"));

    // The fee cannot be stored with the design: neither is, and the fee goes back. Before, the design's row was written
    // first and stayed with a fee that was not stored.
    [Test]
    public void FurnishingFeeNotStored_StoresNothing() => FurnishingRefused(context => context.ChangeTracker.Entries()
        .Any(entry => entry.State == EntityState.Modified && entry.Entity.GetType().Name == "Character"));

    // The design and its fee are stored when the confirmation is answered.
    [Test]
    public void Furnishing_StoresTheFee() {
        (GameSession session, UgcHandler handler, long ugcUid) = StageFurniture();

        handler.Handle(session, Packet(session, 3, ugcUid, UgcType.Furniture));

        using var context = new Ms2Context(test.Options);
        Assert.Multiple(() => {
            Assert.That(test.StoredMeso(), Is.EqualTo(5000 - 390));
            Assert.That(session.Currency.Meso, Is.EqualTo(5000 - 390));
            Assert.That(session.Item.Furnishing.GetItem(Furniture)?.Template?.Id, Is.EqualTo(ugcUid));
            Assert.That(context.Item.Count(row => row.ItemId == Furniture && row.OwnerId == session.AccountId), Is.EqualTo(1));
        });
    }

    // The storage holds a plain cube of the same item: the design gets an entry of its own. Before, it joined the plain
    // stack, so its picture was lost.
    [Test]
    public void Furnishing_DoesNotJoinAPlainStack() {
        (GameSession session, UgcHandler handler, long ugcUid) = StageFurniture();
        session.Item.Furnishing.AddCube(session.Field!.ItemDrop.CreateItem(Furniture)!);

        handler.Handle(session, Packet(session, 3, ugcUid, UgcType.Furniture));

        using var context = new Ms2Context(test.Options);
        Assert.Multiple(() => {
            Assert.That(session.Item.Furnishing.GetItem(Furniture, null)?.Amount, Is.EqualTo(1));
            Assert.That(context.Item.Count(row => row.ItemId == Furniture && row.OwnerId == session.AccountId), Is.EqualTo(2));
        });
    }

    private (GameSession Session, UgcHandler Handler, long UgcUid) StageFurniture() {
        test = new TestGameSession();
        test.SetTable(new UgcDesignTable(new Dictionary<int, UgcDesignTable.Entry> {
            [Furniture] = new(1, MeretMarketCurrencyType.Meso, 390, 0, 0, true),
        }));
        test.Register(TestGameSession.Metadata(Furniture, slotMax: 100) with {
            Mesh = "template.nif", // a design's blank, which holds the uploaded picture
            Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false),
            Install = new ItemMetadataInstall(true, 0, 0, false, MapAttribute.none),
        });
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        session.Currency.Meso = 5000;
        UgcHandler handler = Handler(session);
        handler.Handle(session, Packet(session, 1, 0, UgcType.Furniture, Furniture));
        long ugcUid = session.StagedUgcItem!.Template!.Id;
        using (WebStorage.Request web = webStorage.Context()) {
            Assume.That(web.UpdatePath(ugcUid, "item/picture.m2u"), Is.True, "the picture is uploaded");
        }
        return (session, handler, ugcUid);
    }

    private void FurnishingRefused(System.Func<DbContext, bool> fails) {
        (GameSession session, UgcHandler handler, long ugcUid) = StageFurniture();
        long paid = session.Currency.Meso;
        test.FailSave = fails;
        try {
            handler.Handle(session, Packet(session, 3, ugcUid, UgcType.Furniture));
        } finally {
            test.FailSave = null;
        }
        long afterConfirm = session.Currency.Meso;
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(0)));

        using var context = new Ms2Context(test.Options);
        Assert.Multiple(() => {
            Assert.That(paid, Is.EqualTo(5000 - 390));
            Assert.That(afterConfirm, Is.EqualTo(5000));
            Assert.That(session.Currency.Meso, Is.EqualTo(5000));
            Assert.That(context.Item.Count(row => row.ItemId == Furniture), Is.Zero);
            Assert.That(session.Item.Furnishing.GetItem(Furniture), Is.Null);
        });
    }
}
