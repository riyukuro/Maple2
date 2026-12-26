using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A design upload is paid from the wallet the client checks for the design's priceType (ConvertPriceType,
// ugccubecategorytable.cpp:445): 2 the red merets only, 3 the red merets when they cover the price, else the
// plain ones. A failed upload (Ugc 0) gives the fee back to the wallet that paid it. The item id is made up.
public class UgcUploadWalletTests {
    private const int Design = 11300903;
    private const int Town = 90000100;
    private const long Price = 390;

    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
    }

    private UgcHandler Handler(GameSession session) => new() {
        WebStorage = new WebStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(System.Guid.NewGuid().ToString()).Options, NullLogger<WebStorage>.Instance),
        ItemMetadata = session.ItemMetadata,
        TableMetadata = test.TableMetadata,
        World = null!,
    };

    private GameSession Start(byte priceType, long meret, long red, bool visible = true) {
        test.SetTable(new UgcDesignTable(new Dictionary<int, UgcDesignTable.Entry> {
            [Design] = new(1, (MeretMarketCurrencyType) priceType, (int) Price, 0, 0, visible),
        }));
        test.Register(TestGameSession.Metadata(Design, EquipSlot.CL));
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        session.Currency.Meret = meret;
        session.Currency.GameMeret = red;
        test.TakeSent();
        return session;
    }

    // Ugc 1: the upload control's item uid, the upload head (kind 1, an item), then the item's part.
    private static ByteReader Upload(bool voucher = false) => TestGameSession.Packet(writer => {
        writer.WriteByte(1);
        writer.WriteLong(0);
        writer.WriteByte(1);
        writer.WriteShort(0);
        writer.WriteInt(0);
        writer.WriteLong(0);
        writer.WriteLong(0);
        writer.WriteUnicodeString("");
        writer.WriteUnicodeString("");
        writer.WriteLong(0);
        writer.WriteUnicodeString("");
        writer.WriteByte(0);
        writer.WriteByte(0);
        if (!ClientVersion.IsGms2) writer.WriteUnicodeString(""); // path
        writer.WriteLong(0);
        writer.WriteInt(Design);
        writer.WriteInt(1);
        writer.WriteUnicodeString("shirt");
        writer.WriteByte(0);
        writer.WriteLong(Price);
        writer.WriteBool(voucher);
    });

    // Ugc 0: the client's upload failed after the server answered.
    private static ByteReader UploadFailed() => TestGameSession.Packet(writer => writer.WriteByte(0));

    private byte[] Uploaded() {
        byte[] upload = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.Ugc);
        Assert.That(upload[2], Is.EqualTo(2));
        return upload;
    }

    private void AssertRefusedWith(StringCode text) {
        List<byte[]> sent = test.TakeSent();
        byte[] error = sent.Single(packet => TestGameSession.Op(packet) == SendOp.Ugc);
        Assert.That(error.Skip(2).ToArray(), Is.EqualTo(new byte[] { 0, 1, (byte) UgcError.Refused }));
        byte[] notice = sent.Single(packet => TestGameSession.Op(packet) == SendOp.Notice);
        Assert.That(notice, Is.EqualTo(NoticePacket.MessageBox(text).ToArray()));
    }

    [Test]
    public void PriceType3_RedCoversThePrice_TakesRed_AndGivesItBackToRed() {
        GameSession session = Start(3, meret: 1000, red: 500);
        UgcHandler handler = Handler(session);

        handler.Handle(session, Upload());
        Uploaded();
        Assert.That(session.Currency.GameMeret, Is.EqualTo(500 - Price));
        Assert.That(session.Currency.Meret, Is.EqualTo(1000));

        handler.Handle(session, UploadFailed());
        Assert.That(session.Currency.GameMeret, Is.EqualTo(500));
        Assert.That(session.Currency.Meret, Is.EqualTo(1000));
        // Once only.
        handler.Handle(session, UploadFailed());
        Assert.That(session.Currency.GameMeret, Is.EqualTo(500));
        Assert.That(test.Errors, Is.Empty);
    }

    [Test]
    public void PriceType3_RedShort_TakesPlain_AndGivesItBackToPlain() {
        GameSession session = Start(3, meret: 1000, red: Price - 1);
        UgcHandler handler = Handler(session);

        handler.Handle(session, Upload());
        Uploaded();
        Assert.That(session.Currency.Meret, Is.EqualTo(1000 - Price));
        Assert.That(session.Currency.GameMeret, Is.EqualTo(Price - 1));

        handler.Handle(session, UploadFailed());
        Assert.That(session.Currency.Meret, Is.EqualTo(1000));
        Assert.That(session.Currency.GameMeret, Is.EqualTo(Price - 1));
    }

    [Test]
    public void PriceType3_BothShort_SendsThePlainMeretText_AndTakesNothing() {
        GameSession session = Start(3, meret: Price - 1, red: Price - 1);

        Handler(session).Handle(session, Upload());

        AssertRefusedWith(StringCode.s_err_lack_merat);
        Assert.That(session.Currency.Meret, Is.EqualTo(Price - 1));
        Assert.That(session.Currency.GameMeret, Is.EqualTo(Price - 1));
    }

    [Test]
    public void PriceType2_RedShort_IsRefusedWithTheRedText_ThoughPlainCovers() {
        GameSession session = Start(2, meret: 1000, red: Price - 1);

        Handler(session).Handle(session, Upload());

        AssertRefusedWith(StringCode.s_err_lack_merat_red);
        Assert.That(session.Currency.Meret, Is.EqualTo(1000));
        Assert.That(session.Currency.GameMeret, Is.EqualTo(Price - 1));
    }

    // A hidden design row (visible 0) is not in the design window's list, so its item is refused as a design the
    // server does not have, with nothing charged. Before, any row of the table was made.
    [Test]
    public void HiddenDesign_IsRefused_AndTakesNothing() {
        GameSession session = Start(1, meret: 1000, red: 1000, visible: false);

        Handler(session).Handle(session, Upload());

        byte[] error = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.Ugc);
        Assert.That(error.Skip(2).ToArray(), Is.EqualTo(new byte[] { 0, 1, (byte) UgcError.Refused }));
        Assert.That((session.Currency.Meret, session.Currency.GameMeret), Is.EqualTo((1000L, 1000L)));
        Assert.That(session.StagedUgcItem, Is.Null);
    }

    [Test]
    public void PriceType1_TakesPlain_AndGivesItBackToPlain() {
        GameSession session = Start(1, meret: 1000, red: 1000);
        UgcHandler handler = Handler(session);

        handler.Handle(session, Upload());
        Uploaded();
        Assert.That(session.Currency.Meret, Is.EqualTo(1000 - Price));
        Assert.That(session.Currency.GameMeret, Is.EqualTo(1000));

        handler.Handle(session, UploadFailed());
        Assert.That(session.Currency.Meret, Is.EqualTo(1000));
        Assert.That(session.Currency.GameMeret, Is.EqualTo(1000));
    }

    // A session save between the upload and its failure stored the charge: the refund is stored with the give-back.
    // Before, it was in memory only until the next save.
    [Test]
    public void ChargeStored_RefundIsStoredAtTheGiveBack() {
        GameSession session = Start(1, meret: 1000, red: 1000);
        UgcHandler handler = Handler(session);
        handler.Handle(session, Upload());
        Uploaded();
        Assert.That(session.SavePurchase(), Is.True);
        Assert.That(StoredMeret(), Is.EqualTo(1000 - Price));

        handler.Handle(session, UploadFailed());
        Assert.That(StoredMeret(), Is.EqualTo(1000));
    }

    // A meret fee counts as merets spent (use_merat) once the design is made: a failed upload gives the merets back
    // and counts nothing. Before, the count rose at the upload and stayed, so upload and fail in a loop raised it
    // with no merets spent.
    [Test]
    public void UploadFailed_CountsNoMeretsSpent() {
        const int Counting = 23200041;
        test.AddAchievement(TestGameSession.Trophy(Counting, ConditionType.use_merat, [100000]));
        GameSession session = Start(1, meret: 1000, red: 0);
        UgcHandler handler = Handler(session);

        handler.Handle(session, Upload());
        Uploaded();
        handler.Handle(session, UploadFailed());

        Assert.That(session.Currency.Meret, Is.EqualTo(1000));
        Assert.That(test.TrophyCounter(Counting) ?? 0, Is.EqualTo(0));
    }

    private const int Coupon = 20300581;

    private Item StoreCoupon(System.Action<Item>? change = null, int amount = 1) {
        // The design coupons are stacks of up to 999 (KR 20300546, 20300940, 20301135).
        ItemMetadata metadata = TestGameSession.Metadata(Coupon, slotMax: 999);
        metadata = metadata with { Property = metadata.Property with { Tag = ItemTag.FreeDesignCoupon } };
        Item coupon = test.Store(metadata, amount);
        if (change != null) {
            change(coupon);
            using GameStorage.Request db = test.Storage.Context();
            Assert.That(db.SaveItems(test.CharacterId, coupon), Is.True);
        }
        return coupon;
    }

    // A locked design coupon is not spent (the bag's other uses refuse it too): an upload with the voucher byte and
    // only a locked coupon is refused as one with no coupon. Before, the locked coupon was taken.
    [Test]
    public void Voucher_LockedCoupon_RefusedAndKept() {
        Item coupon = StoreCoupon(item => item.IsLocked = true);
        GameSession session = Start(1, meret: 1000, red: 0);
        Assert.That(session.Item.Inventory.Get(coupon.Uid), Is.Not.Null, "loaded with the bag");
        test.TakeSent();

        Handler(session).Handle(session, Upload(voucher: true));

        byte[] error = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.Ugc);
        Assert.That(error.Skip(2).ToArray(), Is.EqualTo(new byte[] { 0, 1, (byte) UgcError.Refused }));
        Assert.That(session.Item.Inventory.Get(coupon.Uid)?.Amount, Is.EqualTo(1));
        Assert.That(session.Currency.Meret, Is.EqualTo(1000));
    }

    // A failed upload paid with a coupon gives back the coupon taken: the same item (uid, expiry), one row. Before, a
    // new coupon was made (new uid, full expiry, unbound), and the taken one's row stayed the character's too.
    [Test]
    public void Voucher_UploadFailed_GivesBackTheSameCoupon() {
        long expiry = System.DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds();
        Item coupon = StoreCoupon(item => item.ExpiryTime = expiry);
        GameSession session = Start(1, meret: 0, red: 0);
        Assert.That(session.Item.Inventory.Get(coupon.Uid), Is.Not.Null, "loaded with the bag");
        test.TakeSent();
        UgcHandler handler = Handler(session);

        handler.Handle(session, Upload(voucher: true));
        Uploaded();
        Assert.That(session.Item.Inventory.Get(coupon.Uid), Is.Null);
        // A session save between the upload and its failure writes the taken coupon's row to owner 0.
        Assert.That(session.SavePurchase(save => session.Item.Inventory.Save(save)), Is.True);

        handler.Handle(session, UploadFailed());

        Item[] held = session.Item.Inventory.Filter(item => item.Id == Coupon).ToArray();
        Assert.That(held.Select(item => item.Uid), Is.EqualTo(new[] { coupon.Uid }));
        Assert.That(held[0].ExpiryTime, Is.EqualTo(expiry));
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Assert.That(context.Item.AsNoTracking().Where(item => item.ItemId == Coupon).Select(item => new { item.Id, item.OwnerId }).ToArray(),
            Is.EqualTo(new[] { new { Id = coupon.Uid, OwnerId = test.CharacterId } }));
    }

    // A coupon taken off a stack is an item of its own until the upload ends: the player can store, sell or drop the
    // rest of the stack in between, and a failed upload gives back the one coupon, not the stack. Before, the stack was
    // kept and the coupon's amount added back to it: a stack of 5 moved away (4 left) came back as 4 under the same
    // item the storage held (5 + 3 coupons from 5).
    [Test]
    public void Voucher_StackMovedAway_UploadFailed_GivesBackOneCoupon() {
        long expiry = System.DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds();
        Item stack = StoreCoupon(item => item.ExpiryTime = expiry, amount: 5);
        GameSession session = Start(1, meret: 0, red: 0);
        test.TakeSent();
        UgcHandler handler = Handler(session);

        handler.Handle(session, Upload(voucher: true));
        Uploaded();
        Assert.That(session.Item.Inventory.Remove(stack.Uid, out Item? movedAway), Is.True);
        Assert.That(movedAway!.Amount, Is.EqualTo(4));

        handler.Handle(session, UploadFailed());

        Item[] held = session.Item.Inventory.Filter(item => item.Id == Coupon).ToArray();
        Assert.That(held.Select(item => item.Amount), Is.EqualTo(new[] { 1 }));
        Assert.That(held[0], Is.Not.SameAs(movedAway));
        Assert.That(held[0].Uid, Is.Not.EqualTo(stack.Uid));
        Assert.That(held[0].ExpiryTime, Is.EqualTo(expiry));
        Assert.That(movedAway.Amount, Is.EqualTo(4));
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Assert.That(context.Item.AsNoTracking().Where(item => item.Id == held[0].Uid).Select(item => item.OwnerId).Single(),
            Is.EqualTo(test.CharacterId));
    }

    // A stack at its slot max when the coupon comes back takes no more: the coupon gets a slot of its own. Before,
    // it was added to the stack (999 + 1).
    [Test]
    public void Voucher_StackRefilledToSlotMax_UploadFailed_StaysWithinIt() {
        Item stack = StoreCoupon(amount: 999);
        GameSession session = Start(1, meret: 0, red: 0);
        test.TakeSent();
        UgcHandler handler = Handler(session);

        handler.Handle(session, Upload(voucher: true));
        Uploaded();
        Item held = session.Item.Inventory.Get(stack.Uid)!;
        Assert.That(held.Amount, Is.EqualTo(998));
        held.Amount = 999; // refilled before the upload fails

        handler.Handle(session, UploadFailed());

        Item[] coupons = session.Item.Inventory.Filter(item => item.Id == Coupon).ToArray();
        Assert.That(coupons.Select(item => item.Amount).Sum(), Is.EqualTo(1000));
        Assert.That(coupons.Select(item => item.Amount), Has.All.LessThanOrEqualTo(999));
    }

    // A failed upload paid with one coupon of a stack of 5 stores the lowered stack (4) with the coupon given back
    // (1). Before, only the coupon's row was stored and the stack's row still held 5: 6 coupons after a stop.
    [Test]
    public void Voucher_Stack_UploadFailed_StoresLoweredStackWithReturnedCoupon() {
        Item stack = StoreCoupon(amount: 5);
        GameSession session = Start(1, meret: 0, red: 0);
        test.TakeSent();
        UgcHandler handler = Handler(session);

        handler.Handle(session, Upload(voucher: true));
        Uploaded();
        handler.Handle(session, UploadFailed());

        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        int storedTotal = context.Item.AsNoTracking()
            .Where(item => item.OwnerId == test.CharacterId && item.ItemId == Coupon)
            .Select(item => item.Amount)
            .Sum();
        Assert.That(storedTotal, Is.EqualTo(5));
    }

    private long StoredMeret() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Account.AsNoTracking().Single(account => account.Id == test.AccountId).Currency.Meret;
    }
}
