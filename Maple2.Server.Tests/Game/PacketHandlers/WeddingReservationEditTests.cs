using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The cancel (Wedding 0x10, 0x12, 0x11) and the change (0x14, 0x15) of a reserved hall, as the client's
// WeddingManager reads them: the asked partner's answer counts only when asked, a declined or partner-less cancel
// opens the reserver's no-refund box (0x11 with reason 10 or 0x22), 0x13 has no body, and nothing is sent for a
// declined change or to the partner who declined a cancel (the client has no reader for 0x12 or 0x15). An answer
// counts only for the hall it was asked about, the tests are run again at the yes, a cancel whose delete fails mails
// no coupon and sends no 0x13, and the promise limit (0x29) is tested first, as the client's CheckBase. The hall's
// change locks the row (SELECT ... FOR UPDATE), which the in-memory store cannot run: it is stored on MySQL only
// (MS2_TEST_GAME_DB).
[TestFixture(false)]
[TestFixture(true)]
public class WeddingReservationEditTests(bool mysql) {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
    private const int Cost = 300;
    private const int CouponRank = 3;

    private TestGameSession payer = null!;
    private TestGameSession confirmer = null!;
    private DbContextOptions options = null!;
    private readonly WeddingHandler handler = new();
    private readonly HallDeleteFault fault = new();
    private int mailsBefore;

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    [SetUp]
    public void SetUp() {
        fault.Fail = false;
        fault.FailMail = false;
        if (mysql) {
            if (Connection == null) {
                Assert.Ignore("the hall's row lock is MySQL's: set MS2_TEST_GAME_DB");
            }
            options = new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).AddInterceptors(fault).Options;
            using var context = new Ms2Context(options);
            context.Database.EnsureCreated();
        } else {
            options = new DbContextOptionsBuilder()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .AddInterceptors(fault)
                .Options;
        }
        payer = new TestGameSession(options, Gender.Male);
        confirmer = new TestGameSession(options, Gender.Female);
        using (GameStorage.Request db = payer.Storage.Context()) {
            Assume.That(db.CreateBuddy(payer.CharacterId, confirmer.CharacterId, BuddyType.Default), Is.Not.Null);
            Assume.That(db.CreateBuddy(confirmer.CharacterId, payer.CharacterId, BuddyType.Default), Is.Not.Null);
        }
        int ringId = payer.ServerTableMetadata.ConstantsTable.WeddingProposeItemID;
        payer.Store(TestGameSession.Metadata(ringId));
        confirmer.Register(TestGameSession.Metadata(ringId));
        ItemMetadata coupon = TestGameSession.Metadata(Constant.Grade1WeddingCouponItemId);
        // As the KR grade 2 coupon (20303167): rank 3, its option constant 3, stacked to 999.
        coupon = coupon with {
            Property = coupon.Property with { Rank = CouponRank, SlotMax = 999 },
            Option = new ItemMetadataOption(0, default, 0, default, CouponRank, default, 0, 0),
        };
        payer.Register(coupon);
        confirmer.Register(coupon);
        var hall = new WeddingPackage.HallData(1, 2000023, 2000023, 1, Cost, [], []);
        var other = new WeddingPackage.HallData(2, 2000023, 2000023, 1, Cost, [], []);
        var table = new WeddingTable(new Dictionary<MarriageExpType, WeddingReward>(),
            new Dictionary<int, WeddingPackage> { [1] = new WeddingPackage(1, 0, new Dictionary<int, WeddingPackage.HallData> { [1] = hall, [2] = other }) });
        foreach (TestGameSession test in new[] { payer, confirmer }) {
            test.World.AddPlayer(payer.AccountId, payer.CharacterId, "payer");
            test.World.AddPlayer(confirmer.AccountId, confirmer.CharacterId, "confirmer");
            test.SetTable(table);
            // The coupon's options roll from these; it has none.
            test.SetTable(new ItemOptionPickTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionPickTable.Option>>()));
            test.SetTable(new ItemOptionConstantTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionConstant>>()));
            test.SetTable(new ItemOptionStaticTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
            test.SetTable(new ItemOptionRandomTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
            test.AddMap(TestGameSession.Map(2000023));
            test.Start();
            test.EnterMap(TestGameSession.Map(2000023));
        }
        FieldManager field = payer.Session.Field!;
        field.Players[1001] = payer.Session.Player;
        field.Players[1002] = confirmer.Session.Player;
        confirmer.Session.Field = field;

        // Engaged: the payer proposes and the confirmer accepts.
        handler.Handle(payer.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(3);
            writer.WriteUnicodeString(confirmer.Session.PlayerName);
        }));
        handler.Handle(confirmer.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(4);
            writer.WriteShort(1);
            writer.WriteLong(payer.CharacterId);
        }));
        Assume.That(payer.Session.Marriage.Marriage.Status, Is.EqualTo(MaritalStatus.Engaged));

        payer.Session.Currency.Meret = 1000;
        Assume.That(payer.Session.SavePurchase(), Is.True);

        // The payer reserves a hall a day ahead and the confirmer agrees.
        Assume.That(payer.Session.Marriage.ReserveHall(Reservation(Now + 86400)), Is.EqualTo(WeddingError.s_wedding_result_send_wedding_hall_reservation));
        Assume.That(confirmer.Session.Marriage.ConfirmReservation(), Is.EqualTo(WeddingError.s_wedding_propose_ok));
        Assume.That(payer.Session.Marriage.WeddingHall.Id, Is.Not.EqualTo(0));
        mailsBefore = Mails(payer.CharacterId);
        payer.TakeSent();
        confirmer.TakeSent();
    }

    [TearDown]
    public void TearDown() {
        fault.Fail = false;
        if (!mysql || Connection == null || payer == null) {
            return;
        }
        using var context = new Ms2Context(options);
        long marriageId = payer.Session.Marriage.Marriage.Id;
        long[] characters = [payer.CharacterId, confirmer.CharacterId];
        context.WeddingHall.Where(hall => hall.MarriageId == marriageId).ExecuteDelete();
        context.Marriage.Where(marriage => marriage.Id == marriageId).ExecuteDelete();
        context.Mail.Where(mail => characters.Contains(mail.ReceiverId)).ExecuteDelete();
        context.Item.Where(item => characters.Contains(item.OwnerId)).ExecuteDelete();
        context.Buddy.Where(buddy => characters.Contains(buddy.OwnerId)).ExecuteDelete();
    }

    // A save that deletes a hall row (Fail) or adds a mail (FailMail) fails, as a database that refuses it would.
    private sealed class HallDeleteFault : SaveChangesInterceptor {
        public bool Fail;
        public bool FailMail;

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) {
            if (Fail && eventData.Context != null && eventData.Context.ChangeTracker.Entries<Maple2.Database.Model.WeddingHall>()
                    .Any(entry => entry.State == EntityState.Deleted)) {
                throw new DbUpdateException("The test made this save fail");
            }
            if (FailMail && eventData.Context != null && eventData.Context.ChangeTracker.Entries<Maple2.Database.Model.Mail>()
                    .Any(entry => entry.State == EntityState.Added)) {
                throw new DbUpdateException("The test made this save fail");
            }
            return result;
        }
    }

    private WeddingHall Reservation(long ceremonyTime, int hallId = 1) => new() {
        Id = 0,
        MarriageId = payer.Session.Marriage.Marriage.Id,
        PackageId = 1,
        PackageHallId = hallId,
        CeremonyTime = ceremonyTime,
        ReserverAccountId = payer.AccountId,
        ReserverCharacterId = payer.CharacterId,
        ReserverName = payer.Session.PlayerName,
        PartnerName = confirmer.Session.PlayerName,
    };

    private void Send(TestGameSession session, byte command, short? answer = null) {
        handler.Handle(session.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            if (answer != null) {
                writer.WriteShort(answer.Value);
            }
        }));
    }

    // The Wedding packets sent, as mode and body.
    private static List<(byte Mode, byte[] Body)> Wedding(TestGameSession session) {
        return session.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Wedding)
            .Select(packet => (packet[2], packet[3..])).ToList();
    }

    private static byte[] Short(short value) => BitConverter.GetBytes(value);

    private int StoredHalls() {
        using var context = new Ms2Context(options);
        long marriageId = payer.Session.Marriage.Marriage.Id;
        return context.WeddingHall.Count(hall => hall.MarriageId == marriageId);
    }

    private int Mails(long characterId) {
        using var context = new Ms2Context(options);
        return context.Mail.Count(mail => mail.ReceiverId == characterId);
    }

    private void PartnerLeaves() {
        Assume.That(payer.Session.Field!.Players.TryRemove(1002, out _), Is.True);
    }

    // The hall cancelled and another one reserved, as between an ask and its answer.
    private long ReplaceHall() {
        using (GameStorage.Request db = payer.Storage.Context()) {
            Assume.That(db.CancelWeddingHall(payer.Session.Marriage.WeddingHall.Id), Is.Not.Null);
        }
        WeddingHall? next;
        using (GameStorage.Request db = payer.Storage.Context()) {
            next = db.CreateWeddingHall(Reservation(Now + 2 * 86400), payer.Session.Marriage.Marriage);
        }
        Assume.That(next, Is.Not.Null);
        payer.Session.Marriage.WeddingHall = next!;
        confirmer.Session.Marriage.WeddingHall = next!;
        return next!.Id;
    }

    private void SetCeremony(long time) {
        payer.Session.Marriage.WeddingHall.CeremonyTime = time;
        confirmer.Session.Marriage.WeddingHall.CeremonyTime = time;
    }

    [Test]
    public void Cancel_PartnerAway_OpensTheNoRefundBox() {
        PartnerLeaves();
        Send(payer, 0x10);

        Assert.That(Wedding(payer), Is.EqualTo(new List<(byte, byte[])> { (0x11, Short(0x22)) }));
        Assert.That(StoredHalls(), Is.EqualTo(1));

        Send(payer, 0x11, 9);
        Assert.Multiple(() => {
            Assert.That(Wedding(payer), Is.EqualTo(new List<(byte, byte[])> { (0x13, Array.Empty<byte>()) }));
            Assert.That(StoredHalls(), Is.EqualTo(0));
            Assert.That(payer.Session.Marriage.WeddingHall.Id, Is.EqualTo(0));
            Assert.That(payer.World.MarriageRequests.Single().ReceiverId, Is.EqualTo(confirmer.CharacterId));
            Assert.That(payer.World.MarriageRequests.Single().RemoveWeddingHall, Is.Not.Null);
        });
    }

    [Test]
    public void Cancel_Declined_OpensTheRequestersNoRefundBox() {
        Send(payer, 0x10);
        Assert.That(Wedding(payer), Is.EqualTo(new List<(byte, byte[])> { (2, [17]) }));
        Assert.That(Wedding(confirmer), Is.EqualTo(new List<(byte, byte[])> { (0x10, Array.Empty<byte>()) }));

        Send(confirmer, 0x12, 10);
        Assert.Multiple(() => {
            Assert.That(Wedding(confirmer), Is.Empty);
            Assert.That(Wedding(payer), Is.EqualTo(new List<(byte, byte[])> { (0x11, Short(10)) }));
        });

        // No to the no-refund box keeps the hall and sends nothing.
        Send(payer, 0x11, 10);
        Assert.Multiple(() => {
            Assert.That(Wedding(payer), Is.Empty);
            Assert.That(StoredHalls(), Is.EqualTo(1));
        });
    }

    [Test]
    public void Cancel_Accepted_BothGetTheEmptyCancel() {
        Send(payer, 0x10);
        payer.TakeSent();
        confirmer.TakeSent();

        Send(confirmer, 0x12, 9);
        Assert.Multiple(() => {
            Assert.That(Wedding(payer), Is.EqualTo(new List<(byte, byte[])> { (0x13, Array.Empty<byte>()) }));
            Assert.That(Wedding(confirmer), Is.EqualTo(new List<(byte, byte[])> { (0x13, Array.Empty<byte>()) }));
            Assert.That(StoredHalls(), Is.EqualTo(0));
            Assert.That(Mails(payer.CharacterId) - mailsBefore, Is.EqualTo(1));
        });
    }

    // The refunded coupon is made at its rank and option constant (Item.DefaultRarity), not at 1.
    [Test]
    public void Cancel_Accepted_MailsTheCouponAtItsRank() {
        Send(payer, 0x10);
        Send(confirmer, 0x12, 9);

        using GameStorage.Request db = payer.Storage.Context();
        Item[] coupons = db.GetAllMail(payer.CharacterId).SelectMany(mail => mail.Items)
            .Where(item => item.Id == Constant.Grade1WeddingCouponItemId).ToArray();
        Assert.That(coupons, Has.Length.EqualTo(1));
        Assert.That(coupons[0].Rarity, Is.EqualTo(CouponRank));
    }

    // An answer to a cancel nobody asked for, or a no-refund answer to a box never opened, changes nothing.
    [Test]
    public void Answers_WithoutTheAsk_AreIgnored() {
        Send(confirmer, 0x12, 9);
        Send(payer, 0x11, 9);
        Assert.Multiple(() => {
            Assert.That(StoredHalls(), Is.EqualTo(1));
            Assert.That(Mails(payer.CharacterId) - mailsBefore, Is.EqualTo(0));
            Assert.That(Wedding(payer), Is.Empty);
            Assert.That(Wedding(confirmer), Is.Empty);
        });
    }

    // The client's limit is WeddingHallModifyLimitHour (3) hours before the ceremony, not 5 minutes.
    [Test]
    public void Cancel_InsideTheLimitHours_Refused() {
        SetCeremony(Now + 2 * 3600);
        Send(payer, 0x10);
        Assert.Multiple(() => {
            Assert.That(Wedding(payer), Is.EqualTo(new List<(byte, byte[])> { (2, [0x2a]) }));
            Assert.That(Wedding(confirmer), Is.Empty);
        });
    }

    [Test]
    public void Cancel_ByThePartnerWhoDidNotReserve_Refused() {
        Send(confirmer, 0x10);
        Assert.That(Wedding(confirmer), Is.EqualTo(new List<(byte, byte[])> { (2, [0x3e]) }));
    }

    // Wedding 0x14 as WeddingManager::SendReservationChange writes it: the mode and a WeddingHallTicket (hall serial,
    // package, hall, time, public, the reserver's account and character, the two names, the fee's five longs and the
    // coupon id); the client fills only the package, hall, time and public flag.
    private void SendChange(int hallId, long ceremonyTime) {
        handler.Handle(payer.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0x14);
            writer.WriteLong(0);
            writer.WriteInt(1);
            writer.WriteInt(hallId);
            writer.WriteLong(ceremonyTime);
            writer.WriteBool(false);
            writer.WriteLong(0);
            writer.WriteLong(0);
            writer.WriteUnicodeString(string.Empty);
            writer.WriteUnicodeString(string.Empty);
            for (int i = 0; i < 5; i++) {
                writer.WriteLong(0);
            }
            writer.WriteInt(0);
        }));
    }

    // Sent as the client does: the same reservation is refused with 0x2c to the payer; another hall at the same
    // time asks the partner (0x14) and changes nothing yet.
    [Test]
    public void Change_FromThePacket() {
        WeddingHall current = payer.Session.Marriage.WeddingHall;
        SendChange(1, current.CeremonyTime);
        Assert.That(Wedding(payer), Is.EqualTo(new List<(byte, byte[])> { (2, [(byte) WeddingError.s_wedding_result_already_same_reservation]) }));
        Assert.That(Wedding(confirmer), Is.Empty);

        SendChange(2, current.CeremonyTime);
        Assert.That(Wedding(payer), Is.EqualTo(new List<(byte, byte[])> { (2, [(byte) WeddingError.s_wedding_result_send_wedding_hall_reservation_change]) }));
        Assert.That(Wedding(confirmer).Select(packet => packet.Mode).ToArray(), Is.EqualTo(new byte[] { 0x14 }));
        Assert.That(payer.Session.Marriage.WeddingHall.PackageHallId, Is.EqualTo(1));
    }

    [Test]
    public void Change_SameReservation_Is0x2c() {
        WeddingHall current = payer.Session.Marriage.WeddingHall;
        Assert.That(payer.Session.Marriage.ChangeReservationRequest(Reservation(current.CeremonyTime)),
            Is.EqualTo(WeddingError.s_wedding_result_already_same_reservation));
    }

    [Test]
    public void Change_InsideTheLimitHours_Refused() {
        SetCeremony(Now + 2 * 3600);
        Assert.That(payer.Session.Marriage.ChangeReservationRequest(Reservation(Now + 2 * 3600, hallId: 2)),
            Is.EqualTo(WeddingError.s_wedding_result_late_wedding_reserve_modify_time));
    }

    // A change's new time out of the date range threw where the hall's time was looked up, and one of 0 or before was
    // only tested against now.
    [TestCase(-1L)]
    [TestCase(long.MaxValue)]
    public void Change_AnOutOfRangeTime_IsRefused(long time) {
        WeddingError error = WeddingError.none;
        Assert.DoesNotThrow(() => error = payer.Session.Marriage.ChangeReservationRequest(Reservation(time, hallId: 2)));
        Assert.That(error, Is.EqualTo(time < 0 ? WeddingError.s_wedding_result_early_wedding_reserve : WeddingError.s_wedding_result_late_promise_time));
    }

    // 23100425: <condition type="wedding_hall_change" value="1" />: a stored change counts for both of the couple.
    private static Quest WatchHallChange(TestGameSession test) => test.StartQuest(TestGameSession.QuestData(91000001) with {
        Conditions = [new ConditionMetadata(ConditionType.wedding_hall_change, 1, null, null)],
    });

    // Only the hall changes: the kept time is the couple's own row, not a taken one. A declined change counts nothing.
    [Test]
    public void Change_HallOnly_IsAsked_DeclineSendsNothing() {
        Quest payerQuest = WatchHallChange(payer);
        Quest confirmerQuest = WatchHallChange(confirmer);
        WeddingHall current = payer.Session.Marriage.WeddingHall;
        Assert.That(payer.Session.Marriage.ChangeReservationRequest(Reservation(current.CeremonyTime, hallId: 2)),
            Is.EqualTo(WeddingError.s_wedding_result_send_wedding_hall_reservation_change));
        Assert.That(Wedding(confirmer).Select(packet => packet.Mode).ToArray(), Is.EqualTo(new byte[] { 0x14 }));

        Send(confirmer, 0x15, 0xc);
        Assert.Multiple(() => {
            Assert.That(Wedding(confirmer), Is.Empty);
            Assert.That(Wedding(payer), Is.Empty);
            Assert.That(payer.Session.Marriage.WeddingHall.PackageHallId, Is.EqualTo(1));
            Assert.That((payerQuest.Conditions[0].Counter, confirmerQuest.Conditions[0].Counter), Is.EqualTo((0, 0)));
        });
    }

    [Test]
    public void Change_Accepted_BothGetTheNewTicket() {
        if (!mysql) {
            Assert.Ignore("the change locks the hall's row: MySQL only");
        }
        Quest payerQuest = WatchHallChange(payer);
        Quest confirmerQuest = WatchHallChange(confirmer);
        WeddingHall current = payer.Session.Marriage.WeddingHall;
        Assume.That(payer.Session.Marriage.ChangeReservationRequest(Reservation(current.CeremonyTime, hallId: 2)),
            Is.EqualTo(WeddingError.s_wedding_result_send_wedding_hall_reservation_change));
        confirmer.TakeSent();

        Send(confirmer, 0x15, 0xb);
        Assert.Multiple(() => {
            Assert.That(Wedding(payer).Select(packet => packet.Mode).ToArray(), Is.EqualTo(new byte[] { 0x16 }));
            Assert.That(Wedding(confirmer).Select(packet => packet.Mode).ToArray(), Is.EqualTo(new byte[] { 0x16 }));
            Assert.That(payer.Session.Marriage.WeddingHall.PackageHallId, Is.EqualTo(2));
            Assert.That((payerQuest.Conditions[0].Counter, confirmerQuest.Conditions[0].Counter), Is.EqualTo((1, 1)));
        });

        // A second answer is not asked for.
        Send(confirmer, 0x15, 0xb);
        Assert.That(Wedding(payer), Is.Empty);
    }

    // The hall is deleted before the coupon is mailed: a delete that fails mails no coupon, keeps the hall on both
    // and sends no 0x13 (the coupon was mailed first and the failed delete only logged).
    [Test]
    public void Cancel_DeleteFails_MailsNoCouponAndKeepsTheHall() {
        Send(payer, 0x10);
        payer.TakeSent();
        confirmer.TakeSent();
        fault.Fail = true;

        Send(confirmer, 0x12, 9);
        Assert.Multiple(() => {
            Assert.That(Wedding(confirmer), Is.EqualTo(new List<(byte, byte[])> { (2, [unchecked((byte) WeddingError.s_wedding_result_err_system)]) }));
            Assert.That(Wedding(payer), Is.Empty);
            Assert.That(StoredHalls(), Is.EqualTo(1));
            Assert.That(Mails(payer.CharacterId) - mailsBefore, Is.EqualTo(0));
            Assert.That(payer.Session.Marriage.WeddingHall.Id, Is.Not.EqualTo(0));
            Assert.That(confirmer.Session.Marriage.WeddingHall.Id, Is.Not.EqualTo(0));
        });
    }

    // The coupon is mailed in the delete's transaction: a mail that fails keeps the hall on both and sends no 0x13
    // (the hall was deleted and the coupon lost, only logged). The in-memory store has no rollback: MySQL only.
    [Test]
    public void Cancel_CouponMailFails_KeepsTheHall() {
        if (!mysql) {
            Assert.Ignore("the in-memory store does not roll the delete back");
        }
        Send(payer, 0x10);
        payer.TakeSent();
        confirmer.TakeSent();
        fault.FailMail = true;

        Send(confirmer, 0x12, 9);
        fault.FailMail = false;
        Assert.Multiple(() => {
            Assert.That(Wedding(confirmer), Is.EqualTo(new List<(byte, byte[])> { (2, [unchecked((byte) WeddingError.s_wedding_result_err_system)]) }));
            Assert.That(Wedding(payer), Is.Empty);
            Assert.That(StoredHalls(), Is.EqualTo(1));
            Assert.That(Mails(payer.CharacterId) - mailsBefore, Is.EqualTo(0));
            Assert.That(payer.Session.Marriage.WeddingHall.Id, Is.Not.EqualTo(0));
            Assert.That(confirmer.Session.Marriage.WeddingHall.Id, Is.Not.EqualTo(0));
        });

        // The hall kept can still be cancelled, with its coupon.
        Send(payer, 0x10);
        Send(confirmer, 0x12, 9);
        Assert.Multiple(() => {
            Assert.That(StoredHalls(), Is.EqualTo(0));
            Assert.That(Mails(payer.CharacterId) - mailsBefore, Is.EqualTo(1));
        });
    }

    // A 0x0D ask of the other direction ends when a hall is stored: the confirmer's old ask (hall B, from the payer)
    // could be confirmed after the stored hall A was cancelled, and the payer paid for B.
    [Test]
    public void StoredHall_EndsThePartnersOldAsk() {
        using (GameStorage.Request db = payer.Storage.Context()) {
            Assume.That(db.CancelWeddingHall(payer.Session.Marriage.WeddingHall.Id), Is.Not.Null);
        }
        payer.Session.Marriage.WeddingHall = WeddingHall.Default;
        confirmer.Session.Marriage.WeddingHall = WeddingHall.Default;
        confirmer.Session.Currency.Meret = 1000;
        Assume.That(confirmer.Session.SavePurchase(), Is.True);

        // The payer asks for B; the confirmer asks for A and the payer says yes, so A is stored, paid by the confirmer.
        Assume.That(payer.Session.Marriage.ReserveHall(Reservation(Now + 2 * 86400, hallId: 2)),
            Is.EqualTo(WeddingError.s_wedding_result_send_wedding_hall_reservation));
        WeddingHall a = Reservation(Now + 3 * 86400);
        a.ReserverAccountId = confirmer.AccountId;
        a.ReserverCharacterId = confirmer.CharacterId;
        Assume.That(confirmer.Session.Marriage.ReserveHall(a), Is.EqualTo(WeddingError.s_wedding_result_send_wedding_hall_reservation));
        Assume.That(payer.Session.Marriage.ConfirmReservation(), Is.EqualTo(WeddingError.s_wedding_propose_ok));
        Assert.That(confirmer.Session.Marriage.UnconfirmedReservation, Is.Null);

        // A is cancelled; the old ask for B is not there to be confirmed.
        Send(confirmer, 0x10);
        Send(payer, 0x12, 9);
        Assume.That(StoredHalls(), Is.EqualTo(0));
        long merets = payer.Session.Currency.Meret;
        Assert.Multiple(() => {
            Assert.That(confirmer.Session.Marriage.ConfirmReservation(), Is.EqualTo(WeddingError.s_wedding_result_err_invalid_wedding_hall));
            Assert.That(StoredHalls(), Is.EqualTo(0));
            Assert.That(payer.Session.Currency.Meret, Is.EqualTo(merets));
        });
    }

    [Test]
    public void CancelNoRefund_DeleteFails_KeepsTheHall() {
        PartnerLeaves();
        Send(payer, 0x10);
        payer.TakeSent();
        fault.Fail = true;

        Send(payer, 0x11, 9);
        Assert.Multiple(() => {
            Assert.That(Wedding(payer), Is.EqualTo(new List<(byte, byte[])> { (2, [unchecked((byte) WeddingError.s_wedding_result_err_system)]) }));
            Assert.That(StoredHalls(), Is.EqualTo(1));
            Assert.That(payer.Session.Marriage.WeddingHall.Id, Is.Not.EqualTo(0));
            Assert.That(payer.World.MarriageRequests, Is.Empty);
        });
    }

    // The client's CheckBase tests the promise limit before the cancel's and the change's own tests.
    [Test]
    public void Cancel_AfterThePromiseLimit_Is0x29() {
        payer.Session.Marriage.Marriage.CreationTime = Now - 8 * 86400L;
        Send(payer, 0x10);
        Assert.Multiple(() => {
            Assert.That(Wedding(payer), Is.EqualTo(new List<(byte, byte[])> { (2, [0x29]) }));
            Assert.That(Wedding(confirmer), Is.Empty);
        });
    }

    [Test]
    public void Change_AfterThePromiseLimit_Is0x29() {
        payer.Session.Marriage.Marriage.CreationTime = Now - 8 * 86400L;
        WeddingHall current = payer.Session.Marriage.WeddingHall;
        Assert.That(payer.Session.Marriage.ChangeReservationRequest(Reservation(current.CeremonyTime, hallId: 2)),
            Is.EqualTo(WeddingError.s_wedding_result_late_promise_time));
    }

    // An answer counts only for the hall it was asked about: the yes to a cancel asked about a hall since replaced
    // deleted the new hall and mailed a coupon.
    [Test]
    public void Cancel_AskedAboutAReplacedHall_IsIgnored() {
        Send(payer, 0x10);
        long next = ReplaceHall();
        payer.TakeSent();
        confirmer.TakeSent();
        int mails = Mails(payer.CharacterId);

        Send(confirmer, 0x12, 9);
        Assert.Multiple(() => {
            Assert.That(Wedding(payer), Is.Empty);
            Assert.That(Wedding(confirmer), Is.Empty);
            Assert.That(StoredHalls(), Is.EqualTo(1));
            Assert.That(payer.Session.Marriage.WeddingHall.Id, Is.EqualTo(next));
            Assert.That(Mails(payer.CharacterId), Is.EqualTo(mails));
        });
    }

    [Test]
    public void NoRefund_OpenedForAReplacedHall_IsIgnored() {
        PartnerLeaves();
        Send(payer, 0x10);
        long next = ReplaceHall();
        payer.TakeSent();

        Send(payer, 0x11, 9);
        Assert.Multiple(() => {
            Assert.That(Wedding(payer), Is.Empty);
            Assert.That(StoredHalls(), Is.EqualTo(1));
            Assert.That(payer.Session.Marriage.WeddingHall.Id, Is.EqualTo(next));
        });
    }

    [Test]
    public void Change_AskedAboutAReplacedHall_IsIgnored() {
        WeddingHall current = payer.Session.Marriage.WeddingHall;
        Assume.That(payer.Session.Marriage.ChangeReservationRequest(Reservation(current.CeremonyTime, hallId: 2)),
            Is.EqualTo(WeddingError.s_wedding_result_send_wedding_hall_reservation_change));
        long next = ReplaceHall();
        payer.TakeSent();
        confirmer.TakeSent();

        Send(confirmer, 0x15, 0xb);
        Assert.Multiple(() => {
            Assert.That(Wedding(payer), Is.Empty);
            Assert.That(Wedding(confirmer), Is.Empty);
            Assert.That(payer.Session.Marriage.WeddingHall.Id, Is.EqualTo(next));
            Assert.That(payer.Session.Marriage.WeddingHall.PackageHallId, Is.EqualTo(1));
        });
    }

    // The change's tests are run again at the yes: the limit hours reached while the box was open refuse it (0x2a).
    [Test]
    public void Change_YesInsideTheLimitHours_Refused() {
        WeddingHall current = payer.Session.Marriage.WeddingHall;
        Assume.That(payer.Session.Marriage.ChangeReservationRequest(Reservation(current.CeremonyTime, hallId: 2)),
            Is.EqualTo(WeddingError.s_wedding_result_send_wedding_hall_reservation_change));
        confirmer.TakeSent();
        SetCeremony(Now + 2 * 3600);

        Send(confirmer, 0x15, 0xb);
        Assert.Multiple(() => {
            Assert.That(Wedding(confirmer), Is.EqualTo(new List<(byte, byte[])> { (2, [0x2a]) }));
            Assert.That(Wedding(payer), Is.Empty);
            Assert.That(payer.Session.Marriage.WeddingHall.PackageHallId, Is.EqualTo(1));
        });
    }

    // Only the asked partner keeps the change: the one who asked wrote it into their own 0x0D ask field too.
    [Test]
    public void Change_LeavesTheRequestersReservationAskAlone() {
        WeddingHall current = payer.Session.Marriage.WeddingHall;
        Assume.That(payer.Session.Marriage.ChangeReservationRequest(Reservation(current.CeremonyTime, hallId: 2)),
            Is.EqualTo(WeddingError.s_wedding_result_send_wedding_hall_reservation_change));
        Assert.Multiple(() => {
            Assert.That(payer.Session.Marriage.UnconfirmedReservation, Is.Null);
            Assert.That(confirmer.Session.Marriage.UnconfirmedReservation, Is.Null);
        });
    }
}
