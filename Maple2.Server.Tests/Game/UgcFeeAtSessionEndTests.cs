using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Ugc;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game.Manager;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.Game;

// A design upload is paid at Ugc 1 and its item made at Ugc 3. A session that ends in between (a lost connection, a
// channel change, a move to another server) can not confirm it any more: the fee goes back once and is stored. Before,
// the session's last save stored the wallet with the fee taken: no item and no fee. Each test counts both, in the
// database too. The item ids are made up.
public class UgcFeeAtSessionEndTests {
    private const int Design = 11300904;
    private const int Coupon = 20301136;
    private const int Town = 90000100;
    private const long Price = 390;
    private const long Start = 5000;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private UgcHandler handler = null!;

    public enum End { Move, Disconnect }

    private void Login(MeretMarketCurrencyType currency = MeretMarketCurrencyType.Meso) {
        test.SetTable(new UgcDesignTable(new Dictionary<int, UgcDesignTable.Entry> {
            [Design] = new(1, currency, (int) Price, 0, 0, true),
        }));
        test.Register(TestGameSession.Metadata(Design, EquipSlot.CL));
        MigrationSaveRefusalTests.Live(test);
        test.EnterMap(TestGameSession.Map(Town));
        session.Currency.Meso = Start;
        session.Currency.Meret = Start;
        session.Currency.GameMeret = Start;
        handler = new UgcHandler {
            WebStorage = new WebStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
                NullLogger<WebStorage>.Instance),
            ItemMetadata = session.ItemMetadata,
            TableMetadata = test.TableMetadata,
            World = null!,
        };
        test.TakeSent();
    }

    [SetUp]
    public void SetUp() => test = new TestGameSession();

    [TearDown]
    public void TearDown() => test.FailSave = null;

    // Ugc 1 (the upload) or 3 (its confirmation).
    private void Send(byte mode, long ugcUid = 0, bool voucher = false) => handler.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(mode);
        if (mode == 1) {
            writer.WriteLong(0);
        }
        writer.WriteByte((byte) UgcType.Item);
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
            writer.WriteInt(Design);
            writer.WriteInt(1);
            writer.WriteUnicodeString("shirt");
            writer.WriteByte(0);
            writer.WriteLong(Price);
            writer.WriteBool(voucher);
        }
    }));

    private void SendUploadFailed() => handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(0)));

    private void Leave(End end) {
        if (end == End.Move) {
            Assert.That(session.MigrationSave(), Is.True);
            return;
        }
        MigrationSaveRefusalTests.MakeClosable(session);
        session.Dispose();
    }

    private long Upload(bool voucher = false) {
        Send(1, voucher: voucher);
        return session.StagedUgcItem!.Template!.Id;
    }

    private long[] Wallet() => [session.Currency.Meso, session.Currency.Meret, session.Currency.GameMeret];

    private long[] StoredWallet() {
        using var context = new Ms2Context(test.Options);
        long meso = context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId).Currency.Meso;
        var account = context.Account.AsNoTracking().Single(row => row.Id == test.AccountId).Currency;
        return [meso, account.Meret, account.GameMeret];
    }

    private int StoredDesigns() {
        using var context = new Ms2Context(test.Options);
        return context.Item.Count(row => row.ItemId == Design);
    }

    private static readonly long[] Whole = [Start, Start, Start];

    [Test]
    public void Unconfirmed_TheFeeGoesBackAndIsStored(
        [Values] End end,
        [Values(MeretMarketCurrencyType.Meso, MeretMarketCurrencyType.Meret, MeretMarketCurrencyType.RedMeret)] MeretMarketCurrencyType currency) {
        Login(currency);
        Upload();
        Assert.That(Wallet().Sum(), Is.EqualTo(Whole.Sum() - Price), "the upload took the fee");
        // A timed save in between stored the charge.
        Assert.That(session.SessionSave(), Is.True);

        Leave(end);

        Assert.Multiple(() => {
            Assert.That(StoredWallet(), Is.EqualTo(Whole));
            Assert.That(StoredDesigns(), Is.Zero);
        });
    }

    [Test]
    public void Confirmed_TheItemStaysAndTheFeeIsPaidOnce([Values] End end) {
        Login();
        long ugcUid = Upload();
        Send(3, ugcUid);

        Leave(end);

        Assert.Multiple(() => {
            Assert.That(StoredWallet()[0], Is.EqualTo(Start - Price));
            Assert.That(StoredDesigns(), Is.EqualTo(1));
        });
    }

    [Test]
    public void FailedPost_ThenTheEnd_GivesTheFeeBackOnce([Values] End end) {
        Login();
        Upload();
        SendUploadFailed();

        Leave(end);

        Assert.That(StoredWallet(), Is.EqualTo(Whole));
    }

    // The World refuses the move after its save and the session plays on: the confirmation that comes then is refused
    // (Ugc 0, which unlocks the client's upload) and the failed upload's Ugc 0 gives nothing more.
    [Test]
    public void RefusedMove_ALateConfirmationMakesNothing() {
        Login();
        long ugcUid = Upload();
        Leave(End.Move);
        session.MigrationRefused();
        test.TakeSent();

        Send(3, ugcUid);
        byte[] answer = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.Ugc);
        SendUploadFailed();

        Assert.Multiple(() => {
            Assert.That(answer[2], Is.Zero);
            Assert.That(Wallet(), Is.EqualTo(Whole));
            Assert.That(StoredDesigns(), Is.Zero);
            Assert.That(session.Item.Inventory.Find(Design), Is.Empty);
        });
    }

    // The save of the move fails and the close saves again: one fee back.
    [Test]
    public void FailedMoveSave_TheCloseStoresTheFeeOnce() {
        Login();
        Upload();
        test.FailSave = _ => true;
        Assert.That(session.MigrationSave(), Is.False);
        test.FailSave = null;

        Leave(End.Disconnect);

        Assert.That(StoredWallet(), Is.EqualTo(Whole));
    }

    // Paid with one coupon of a stack: the coupon is back in the bag, or in the mail when the bag is full.
    [Test]
    public void Coupon_GoesBackToTheBagOrTheMail([Values] End end, [Values] bool fullBag) {
        ItemMetadata metadata = TestGameSession.Metadata(Coupon, slotMax: 999);
        test.Store(metadata with { Property = metadata.Property with { Tag = ItemTag.FreeDesignCoupon } }, 5);
        Login();
        Upload(voucher: true);
        Item stack = session.Item.Inventory.Filter(item => item.Id == Coupon).Single();
        Assert.That(stack.Amount, Is.EqualTo(4));
        if (fullBag) {
            BagSplitTests.Bag(session, stack, (short) session.Item.Inventory.Filter(_ => true, stack.Inventory).Count, locked: 0);
        }

        Leave(end);

        using var context = new Ms2Context(test.Options);
        var rows = context.Item.AsNoTracking().Where(row => row.ItemId == Coupon).ToList();
        int mails = context.Mail.AsNoTracking().Count(mail => mail.ReceiverId == test.CharacterId);
        int bag = session.Item.Inventory.Filter(item => item.Id == Coupon).Sum(item => item.Amount);
        Assert.Multiple(() => {
            Assert.That(rows.Sum(row => row.Amount), Is.EqualTo(5));
            Assert.That(bag, Is.EqualTo(fullBag ? 4 : 5));
            Assert.That(mails, Is.EqualTo(fullBag ? 1 : 0));
            Assert.That(StoredWallet(), Is.EqualTo(Whole));
        });
    }

    // A banner booking pays its merets at Ugc 1 too: they go back and the booked hours show no unconfirmed design.
    [Test]
    public void Banner_TheFeeGoesBackAndTheDesignIsDropped([Values] End end) {
        Login();
        const long bannerId = 2000001;
        const long ugcUid = 77;
        var slot = new BannerSlot(bannerId, 20501231, 12) {
            OwnerId = session.CharacterId,
            Template = new UgcItemLook { Id = ugcUid, CharacterId = session.CharacterId },
        };
        session.Currency.Meret -= 100;
        session.UgcFees.Paid(new Maple2.Model.Validators.UgcPendingFee(session.CharacterId, ugcUid, MeretMarketCurrencyType.Meret, 100, 0));
        session.StagedBanner = new FieldUgcBanner(session.Field!, bannerId, Town, [slot]);

        Leave(end);

        Assert.Multiple(() => {
            Assert.That(StoredWallet(), Is.EqualTo(Whole));
            Assert.That(slot.Template, Is.Null);
            Assert.That(session.StagedBanner, Is.Null);
        });
    }
}
