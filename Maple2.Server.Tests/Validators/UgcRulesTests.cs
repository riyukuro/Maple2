using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Ugc;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;

namespace Maple2.Server.Tests.Validators;

public class UgcRulesTests {
    private static readonly long[] Prices = Enumerable.Range(0, 24).Select(hour => 100L + hour).ToArray();

    [TestCase(20261111, 0, true)]
    [TestCase(20261111, 23, true)]
    [TestCase(20261111, 24, false)]
    [TestCase(20261111, -1, false)]
    [TestCase(20260230, 5, false)]
    [TestCase(20261301, 5, false)]
    [TestCase(0, 5, false)]
    [TestCase(-20261111, 5, false)]
    public void BannerTime(int date, int hour, bool expected) {
        Assert.That(UgcRules.BannerTimeValid(date, hour), Is.EqualTo(expected));
    }

    [Test]
    public void BannerPrice() {
        Assert.That(UgcRules.BannerPrice(Prices, 3), Is.EqualTo(103));
        Assert.That(UgcRules.BannerPrice(Prices, 24), Is.EqualTo(-1));
        Assert.That(UgcRules.BannerPrice(Prices, -1), Is.EqualTo(-1));
        Assert.That(UgcRules.BannerPrice([], 0), Is.EqualTo(-1));
    }

    [Test]
    public void BannerUploadFee() {
        Assert.That(UgcRules.BannerUploadFee(Prices, [(1, true, false, 3), (2, true, false, 4)]), Is.EqualTo(207));
        // A slot that already shows a design, a slot that is not reserved, a slot named twice, an hour
        // without a price and an empty list each refuse the whole upload.
        Assert.That(UgcRules.BannerUploadFee(Prices, [(1, true, false, 3), (2, true, true, 4)]), Is.EqualTo(-1));
        Assert.That(UgcRules.BannerUploadFee(Prices, [(1, true, false, 3), (2, false, false, 4)]), Is.EqualTo(-1));
        Assert.That(UgcRules.BannerUploadFee(Prices, [(1, true, false, 3), (1, true, false, 3)]), Is.EqualTo(-1));
        Assert.That(UgcRules.BannerUploadFee(Prices, [(1, true, false, 30)]), Is.EqualTo(-1));
        Assert.That(UgcRules.BannerUploadFee(Prices, []), Is.EqualTo(-1));
    }

    // One reservation record is 36 bytes: i64, i32, i64, i32 date, i32 hour, i64.
    [Test]
    public void ReservationBytes() {
        var writer = new ByteWriter();
        writer.WriteLong(77);
        writer.WriteInt(1);
        writer.WriteLong(5);
        writer.WriteInt(20261111);
        writer.WriteInt(13);
        writer.WriteLong(0);
        var reader = new ByteReader(writer.ToArray(), 0);
        var reservation = reader.Read<UgcBannerReservation>();
        Assert.That(reservation.Uid, Is.EqualTo(77));
        Assert.That(reservation.Date, Is.EqualTo(20261111));
        Assert.That(reservation.Hour, Is.EqualTo(13));
        Assert.That(reader.Available, Is.EqualTo(0));
    }

    // A slot is open to the character that reserved it and to nobody else; one with no owner and no
    // design is open to anyone. A design without a picture
    // (a failed upload) may be replaced by its own character; a finished one closes the slot.
    [TestCase(7, 0, false, 7, true)] // reserved by the sender
    [TestCase(7, 0, false, 8, false)] // reserved by another character
    [TestCase(0, 0, false, 7, true)] // owner not known, no design: anyone
    [TestCase(7, 7, false, 7, true)] // own design without a picture
    [TestCase(0, 7, false, 7, true)] // the same after a restart
    [TestCase(7, 7, true, 7, false)] // own finished design
    [TestCase(7, 7, false, 8, false)] // another character's unfinished design
    [TestCase(8, 7, false, 7, false)] // design and owner disagree
    [TestCase(0, 0, false, 0, false)]
    public void BannerSlotOwner(long owner, long design, bool picture, long sender, bool expected) {
        Assert.That(UgcRules.BannerSlotOpenTo(owner, design, picture, sender), Is.EqualTo(expected));
    }

    // An upload naming another character's slot is refused whole and costs nothing.
    [Test]
    public void BannerUploadOfOtherOwner() {
        bool own = !UgcRules.BannerSlotOpenTo(7, 0, false, 7);
        bool other = !UgcRules.BannerSlotOpenTo(8, 0, false, 7);
        Assert.That(UgcRules.BannerUploadFee(Prices, [(1, true, own, 3)]), Is.EqualTo(103));
        Assert.That(UgcRules.BannerUploadFee(Prices, [(1, true, own, 3), (2, true, other, 4)]), Is.EqualTo(-1));
    }

    // The field was disposed after the reservation: the slot has no owner, and the one who reserved it
    // uploads to it at the hour's price with no second reservation. Reserved again it is the asker's,
    // and then no one else's.
    [Test]
    public void BannerSlotAfterDispose() {
        bool taken = !UgcRules.BannerSlotOpenTo(0, 0, false, 7);
        Assert.That(taken, Is.False);
        Assert.That(UgcRules.BannerUploadFee(Prices, [(1, true, taken, 13)]), Is.EqualTo(113));
        Assert.That(UgcRules.BannerSlotOpenTo(0, 0, false, 8), Is.True);
        Assert.That(UgcRules.BannerSlotClaimable(0, false), Is.True);
        Assert.That(UgcRules.BannerSlotOpenTo(7, 0, false, 7), Is.True);
        Assert.That(UgcRules.BannerSlotClaimable(7, false), Is.False);
        Assert.That(UgcRules.BannerSlotClaimable(0, true), Is.False);
        Assert.That(UgcRules.BannerSlotOpenTo(7, 0, false, 8), Is.False);
    }

    private static int Held(IEnumerable<BannerSlot> slots, long characterId) {
        return slots.Count(slot => UgcRules.BannerSlotHeld(slot.OwnerId, !string.IsNullOrEmpty(slot.Template?.Url), slot.Expired, characterId));
    }

    // 24 reserved, charged (designs staged), then the failure report from another field: the designs
    // are cleared on the slots they were staged on and all 24 still count, so no more can be reserved.
    [Test]
    public void BannerRefundFromOtherField() {
        BannerSlot[] fieldA = Enumerable.Range(0, 24).Select(hour => new BannerSlot(1, 20991231, hour) { Id = hour + 1, OwnerId = 7 }).ToArray();
        Assert.That(UgcRules.BannerReserveRoom(Held(fieldA, 7)), Is.EqualTo(0));

        var design = new UgcItemLook { Id = 500, CharacterId = 7 };
        foreach (BannerSlot slot in fieldA) {
            slot.Template = design;
        }
        // Staged and not finished: still counted.
        Assert.That(UgcRules.BannerReserveRoom(Held(fieldA, 7)), Is.EqualTo(0));

        Assert.That(UgcRules.ClearStagedBanner(fieldA, 501, 7), Is.EqualTo(0));
        Assert.That(UgcRules.ClearStagedBanner(fieldA, 500, 8), Is.EqualTo(0));
        Assert.That(UgcRules.ClearStagedBanner(fieldA, 0, 7), Is.EqualTo(0));
        Assert.That(UgcRules.ClearStagedBanner(fieldA, 500, 7), Is.EqualTo(24));
        Assert.That(fieldA.All(slot => slot.Template == null && slot.OwnerId == 7), Is.True);
        Assert.That(UgcRules.BannerReserveRoom(Held(fieldA, 7)), Is.EqualTo(0));
        Assert.That(UgcRules.ClearStagedBanner(fieldA, 500, 7), Is.EqualTo(0));
    }

    // A finished design is not cleared and does not count; another character's slot and an hour that
    // is over do not count either.
    [Test]
    public void BannerHeldCount() {
        var finished = new BannerSlot(1, 20991231, 1) { OwnerId = 7, Template = new UgcItemLook { Id = 500, CharacterId = 7, Url = "banner/500.png" } };
        var noPicture = new BannerSlot(1, 20991231, 2) { OwnerId = 7, Template = new UgcItemLook { Id = 501, CharacterId = 7 } };
        var empty = new BannerSlot(1, 20991231, 3) { OwnerId = 7 };
        var others = new BannerSlot(1, 20991231, 4) { OwnerId = 8 };
        var over = new BannerSlot(1, 20991231, 5) { OwnerId = 7, Expired = true };
        var unowned = new BannerSlot(1, 20991231, 6);
        BannerSlot[] slots = [finished, noPicture, empty, others, over, unowned];
        Assert.That(Held(slots, 7), Is.EqualTo(2));
        Assert.That(Held(slots, 0), Is.EqualTo(0));
        Assert.That(UgcRules.ClearStagedBanner(slots, 500, 7), Is.EqualTo(0));
        Assert.That(finished.Template, Is.Not.Null);
    }

    // Mode 19 from two sessions at the same moment: the hour is given once, in every try.
    [Test]
    public void BannerReserveRace() {
        DateTimeOffset now = new(2026, 11, 11, 0, 0, 0, TimeSpan.Zero);
        (int Date, int Hour)[] asked = [(20261111, 5)];
        for (int attempt = 0; attempt < 2000; attempt++) {
            var slots = new List<BannerSlot>();
            using var barrier = new System.Threading.Barrier(2);
            var got = new List<BannerSlot>[2];
            var threads = new System.Threading.Thread[2];
            for (int t = 0; t < 2; t++) {
                int index = t;
                threads[t] = new System.Threading.Thread(() => {
                    barrier.SignalAndWait();
                    got[index] = UgcRules.ReserveBannerSlots(slots, 1, asked, 7 + index, 24, now, TimeZoneInfo.Utc, out _);
                });
                threads[t].Start();
            }
            foreach (System.Threading.Thread thread in threads) {
                thread.Join();
            }

            Assert.That(slots, Has.Count.EqualTo(1));
            Assert.That(got[0].Count + got[1].Count, Is.EqualTo(1));
            Assert.That(slots[0].OwnerId, Is.EqualTo(got[0].Count == 1 ? 7 : 8));
        }
    }

    // One request: open free hours get new slots and a lost owner's hour is claimed, each using one room.
    [Test]
    public void BannerReserve() {
        DateTimeOffset now = new(2026, 11, 11, 12, 30, 0, TimeSpan.Zero);
        var lost = new BannerSlot(1, 20261111, 14);
        var owned = new BannerSlot(1, 20261111, 15) { OwnerId = 8 };
        var slots = new List<BannerSlot> { lost, owned };
        (int Date, int Hour)[] asked = [(20261111, 13), (20261111, 14), (20261111, 16)];
        List<BannerSlot> got = UgcRules.ReserveBannerSlots(slots, 1, asked, 7, 3, now, TimeZoneInfo.Utc, out List<BannerSlot> created);
        Assert.That(got.Select(slot => slot.Hour), Is.EqualTo(new[] { 13, 14, 16 }));
        Assert.That(created.Select(slot => slot.Hour), Is.EqualTo(new[] { 13, 16 }));
        Assert.That(got.All(slot => slot.OwnerId == 7), Is.True);
        Assert.That(owned.OwnerId, Is.EqualTo(8));
        Assert.That(slots, Has.Count.EqualTo(4));
    }

    // GitHub issue #137. The client takes the reply only when it holds every hour asked for (else code 43), so a request
    // with an hour that is over, another's, or past the room takes nothing: no new slot stays and a claimed one is let go.
    [Test]
    public void BannerReserve_AnHourThatCannotBeHad_TakesNothing() {
        DateTimeOffset now = new(2026, 11, 11, 12, 30, 0, TimeSpan.Zero);
        foreach ((int Date, int Hour)[] asked in new[] {
                     new[] { (20261111, 13), (20261111, 14), (20261111, 15) },
                     new[] { (20261111, 11), (20261111, 13), (20261111, 14) },
                     new[] { (20261111, 13), (20261111, 14), (20261111, 16), (20261111, 17) },
                 }) {
            var lost = new BannerSlot(1, 20261111, 14);
            var owned = new BannerSlot(1, 20261111, 15) { OwnerId = 8 };
            var slots = new List<BannerSlot> { lost, owned };
            List<BannerSlot> got = UgcRules.ReserveBannerSlots(slots, 1, asked, 7, 3, now, TimeZoneInfo.Utc, out List<BannerSlot> created);
            Assert.That(got, Is.Empty);
            Assert.That(created, Is.Empty);
            Assert.That(slots, Is.EqualTo(new[] { lost, owned }));
            Assert.That(lost.OwnerId, Is.EqualTo(0));
            Assert.That(owned.OwnerId, Is.EqualTo(8));
        }
    }

    // GitHub issue #137. An hour the character already holds (a reservation whose upload failed, which the client still
    // showed free) is given back when asked again and uses no room; a design of its own without a picture is still its
    // hold. One with a picture, or another character's design, is not.
    [Test]
    public void BannerReserve_OwnHoldAskedAgain_IsGivenBack() {
        DateTimeOffset now = new(2026, 11, 11, 12, 30, 0, TimeSpan.Zero);
        var mine = new BannerSlot(1, 20261111, 13) { Id = 40, OwnerId = 7 };
        var failedUpload = new BannerSlot(1, 20261111, 14) { Id = 41, OwnerId = 7, Template = new UgcItemLook { Id = 5, CharacterId = 7 } };
        var slots = new List<BannerSlot> { mine, failedUpload };
        (int Date, int Hour)[] asked = [(20261111, 13), (20261111, 14), (20261111, 15)];
        List<BannerSlot> got = UgcRules.ReserveBannerSlots(slots, 1, asked, 7, 1, now, TimeZoneInfo.Utc, out List<BannerSlot> created);
        Assert.That(got.Select(slot => slot.Hour), Is.EqualTo(new[] { 13, 14, 15 }));
        Assert.That(got.Take(2), Is.EqualTo(new[] { mine, failedUpload }));
        Assert.That(created.Select(slot => slot.Hour), Is.EqualTo(new[] { 15 }));

        Assert.That(UgcRules.BannerSlotOwnHold(7, 0, false, 7), Is.True);
        Assert.That(UgcRules.BannerSlotOwnHold(7, 7, false, 7), Is.True);
        Assert.That(UgcRules.BannerSlotOwnHold(7, 7, true, 7), Is.False);
        Assert.That(UgcRules.BannerSlotOwnHold(7, 9, false, 7), Is.False);
        Assert.That(UgcRules.BannerSlotOwnHold(8, 0, false, 7), Is.False);
        Assert.That(UgcRules.BannerSlotOwnHold(0, 0, false, 0), Is.False);
    }

    // Mode 19 writes the new slots in one write. When it fails the request is taken back whole: the client takes no
    // reply short of its count, so keeping some hours would only hold them unseen. A claimed hour is let go again.
    [Test]
    public void BannerReserveWriteFails_TakesItAllBack() {
        DateTimeOffset now = new(2026, 11, 11, 12, 30, 0, TimeSpan.Zero);
        var lost = new BannerSlot(1, 20261111, 14) { Id = 30 };
        var slots = new List<BannerSlot> { lost };
        (int Date, int Hour)[] asked = [(20261111, 13), (20261111, 14), (20261111, 15)];
        List<BannerSlot> got = UgcRules.ReserveBannerSlots(slots, 1, asked, 7, 24, now, TimeZoneInfo.Utc,
            out List<BannerSlot> created, out List<BannerSlot> claimed);
        Assert.That(claimed, Is.EqualTo(new[] { lost }));
        int writes = 0;
        var reported = new List<Exception>();
        bool added = UgcRules.SaveReservedSlots(slots, got, created, claimed, written => {
            writes++;
            Assert.That(written.Select(slot => slot.Hour), Is.EqualTo(new[] { 13, 15 }));
            throw new InvalidOperationException("write");
        }, reported.Add);
        Assert.That(added, Is.False);
        Assert.That(writes, Is.EqualTo(1));
        Assert.That(reported, Has.Count.EqualTo(1));
        Assert.That(got, Is.Empty);
        Assert.That(slots, Is.EqualTo(new[] { lost }));
        Assert.That(lost.OwnerId, Is.EqualTo(0));
    }

    [Test]
    public void BannerReserveWrite_GivesTheIds() {
        DateTimeOffset now = new(2026, 11, 11, 12, 30, 0, TimeSpan.Zero);
        var slots = new List<BannerSlot>();
        List<BannerSlot> got = UgcRules.ReserveBannerSlots(slots, 1, [(20261111, 13), (20261111, 14)], 7, 24, now, TimeZoneInfo.Utc,
            out List<BannerSlot> created, out List<BannerSlot> claimed);
        bool added = UgcRules.SaveReservedSlots(slots, got, created, claimed, written => {
            for (int i = 0; i < written.Count; i++) {
                written[i].Id = 100 + i;
            }
        });
        Assert.That(added, Is.True);
        Assert.That(got.Select(slot => slot.Id), Is.EqualTo(new long[] { 100, 101 }));
        Assert.That(slots, Has.Count.EqualTo(2));

        // Nothing new (the same hours again, the character's own): no write, the list did not change.
        got = UgcRules.ReserveBannerSlots(slots, 1, [(20261111, 13), (20261111, 14)], 7, 24, now, TimeZoneInfo.Utc,
            out created, out claimed);
        Assert.That(got, Has.Count.EqualTo(2));
        Assert.That(UgcRules.SaveReservedSlots(slots, got, created, claimed, _ => Assert.Fail("no write")), Is.False);
    }

    // An hour named twice in one request (no client sends that) fails the request: no slot is left half made, and a
    // claimed hour is let go.
    [Test]
    public void BannerReserve_AnHourTwice_TakesNothing() {
        DateTimeOffset now = new(2026, 11, 11, 12, 30, 0, TimeSpan.Zero);
        foreach ((int Date, int Hour)[] asked in new[] {
                     new[] { (20261111, 13), (20261111, 13) },
                     new[] { (20261111, 13), (20261111, 13), (20261111, 15) },
                     new[] { (20261111, 14), (20261111, 14), (20261111, 16) },
                 }) {
            var lost = new BannerSlot(1, 20261111, 14);
            var owned = new BannerSlot(1, 20261111, 15) { OwnerId = 8 };
            var slots = new List<BannerSlot> { lost, owned };
            List<BannerSlot> got = UgcRules.ReserveBannerSlots(slots, 1, asked, 7, 24, now, TimeZoneInfo.Utc,
                out List<BannerSlot> created, out List<BannerSlot> claimed);
            Assert.That(got, Is.Empty);
            Assert.That(created, Is.Empty);
            Assert.That(claimed, Is.Empty);
            Assert.That(slots, Is.EqualTo(new[] { lost, owned }));
            Assert.That(lost.OwnerId, Is.EqualTo(0));
        }
    }

    // Between the reserve and its write a new slot has id 0: an upload naming uid 0 finds no slot and
    // the field's removal of expired rows leaves it.
    [Test]
    public void BannerSlotNotSaved() {
        var unsaved = new BannerSlot(1, 20991231, 2) { OwnerId = 7 };
        var saved = new BannerSlot(1, 20991231, 3) { Id = 55, OwnerId = 7 };
        var slots = new List<BannerSlot> { unsaved, saved };
        Assert.That(UgcRules.FindSavedBannerSlot(slots, 0), Is.Null);
        Assert.That(UgcRules.FindSavedBannerSlot(slots, 55), Is.SameAs(saved));
        Assert.That(UgcRules.FindSavedBannerSlot(slots, 56), Is.Null);
        Assert.That(UgcRules.BannerSlotSaved(unsaved.Id), Is.False);
        Assert.That(UgcRules.BannerSlotSaved(saved.Id), Is.True);
    }

    // The copy is taken under the list's lock and does not follow later changes of the list; the
    // slots in it are the banner's own objects.
    [Test]
    public void BannerSlotsSnapshot() {
        var slot = new BannerSlot(1, 20991231, 1) { OwnerId = 7 };
        var banner = new UgcBanner(1, 2000001, [slot]);
        List<BannerSlot> copy = banner.SlotsSnapshot();
        banner.Slots.Add(new BannerSlot(1, 20991231, 2));
        Assert.That(copy, Has.Count.EqualTo(1));
        Assert.That(copy[0], Is.SameAs(slot));
        Assert.That(banner.SlotsSnapshot(), Has.Count.EqualTo(2));
    }

    [TestCase(0, 24)]
    [TestCase(20, 4)]
    [TestCase(24, 0)]
    [TestCase(30, 0)]
    [TestCase(-5, 24)]
    public void BannerReserveRoom(int unpaid, int expected) {
        Assert.That(UgcRules.BannerReserveRoom(unpaid), Is.EqualTo(expected));
    }

    [Test]
    public void BannerTimeOpen() {
        var now = new DateTimeOffset(2026, 11, 11, 13, 30, 0, TimeSpan.Zero);
        Assert.That(UgcRules.BannerTimeOpen(20261111, 13, now, TimeZoneInfo.Utc), Is.True);
        Assert.That(UgcRules.BannerTimeOpen(20261111, 12, now, TimeZoneInfo.Utc), Is.False);
        Assert.That(UgcRules.BannerTimeOpen(20261110, 23, now, TimeZoneInfo.Utc), Is.False);
        Assert.That(UgcRules.BannerTimeOpen(20261112, 0, now, TimeZoneInfo.Utc), Is.True);
        Assert.That(UgcRules.BannerTimeOpen(20260230, 5, now, TimeZoneInfo.Utc), Is.False);
    }

    // UTC-6 with daylight saving (+1) from the 2nd Sunday of March 02:00 to the 1st Sunday of November 02:00.
    static TimeZoneInfo DstZone() {
        var start = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday);
        var end = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1), start, end);
        return TimeZoneInfo.CreateCustomTimeZone("Test DST", TimeSpan.FromHours(-6), "Test DST", "Test ST", "Test DT", [rule]);
    }

    // 2026-03-08 02:00 does not exist in the zone (01:59 -> 03:00): it is never open, not even the day before, and a request
    // that names it takes nothing.
    [Test]
    public void BannerTimeOpenSkipsTheSpringForwardHour() {
        TimeZoneInfo zone = DstZone();
        var dayBefore = new DateTimeOffset(2026, 3, 7, 18, 0, 0, TimeSpan.Zero);
        Assert.That(UgcRules.BannerTimeOpen(20260308, 2, dayBefore, zone), Is.False);
        Assert.That(UgcRules.BannerTimeOpen(20260308, 1, dayBefore, zone), Is.True);
        Assert.That(UgcRules.BannerTimeOpen(20260308, 3, dayBefore, zone), Is.True);

        var at0330 = new DateTimeOffset(2026, 3, 8, 8, 30, 0, TimeSpan.Zero);
        Assert.That(UgcRules.BannerTimeOpen(20260308, 2, at0330, zone), Is.False);
        Assert.That(UgcRules.BannerTimeOpen(20260308, 3, at0330, zone), Is.True);
        var three = new BannerSlot(1, 20260308, 3, zone);
        var reloaded = new BannerSlot(9, three.ActivateTime, 1, null, zone);
        Assert.That((reloaded.Date, reloaded.Hour), Is.EqualTo((20260308, 3)));

        var slots = new List<BannerSlot>();
        UgcRules.ReserveBannerSlots(slots, 1, [(20260308, 2), (20260308, 3)], 7, 24, dayBefore, zone, out List<BannerSlot> created);
        Assert.That(created, Is.Empty);
        UgcRules.ReserveBannerSlots(slots, 1, [(20260308, 3)], 7, 24, dayBefore, zone, out created);
        Assert.That(created.Select(slot => slot.Hour), Is.EqualTo(new[] { 3 }));
    }

    // 2026-11-01 01:00 happens twice (CDT, then CST): the slot stays open through both and is live in both.
    [Test]
    public void BannerTimeOpenThroughTheFallBackHour() {
        TimeZoneInfo zone = DstZone();
        var first = new DateTimeOffset(2026, 11, 1, 6, 30, 0, TimeSpan.Zero);
        var second = new DateTimeOffset(2026, 11, 1, 7, 30, 0, TimeSpan.Zero);
        Assert.That(UgcRules.BannerTimeOpen(20261101, 1, first, zone), Is.True);
        Assert.That(UgcRules.BannerTimeOpen(20261101, 1, second, zone), Is.True);
        Assert.That(UgcRules.BannerTimeOpen(20261101, 1, new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero), zone), Is.False);

        var slots = new List<BannerSlot> { new(1, 20261101, 1, zone) };
        UgcRules.SetLiveBannerSlot(slots, first, zone);
        Assert.That(slots[0].Active, Is.True);
        UgcRules.SetLiveBannerSlot(slots, second, zone);
        Assert.That(slots[0].Active, Is.True);
    }

    [Test]
    public void GuildMarkBytes() {
        var writer = new ByteWriter();
        writer.WriteLong(0x1122334455667788);
        var reader = new ByteReader(writer.ToArray(), 0);
        Assert.That(UgcRules.ReadGuildMark(reader), Is.EqualTo(0x1122334455667788));
        Assert.That(reader.Available, Is.EqualTo(0));
    }

    [Test]
    public void GuildPosterBytes() {
        var writer = new ByteWriter();
        writer.WriteLong(0x1122334455667788);
        writer.WriteInt(3);
        var reader = new ByteReader(writer.ToArray(), 0);
        Assert.That(UgcRules.ReadGuildPoster(reader), Is.EqualTo((0x1122334455667788, 3)));
        Assert.That(reader.Available, Is.EqualTo(0));
    }

    [Test]
    public void GuildKinds() {
        Assert.That(UgcRules.OwnGuild(5, 5), Is.True);
        Assert.That(UgcRules.OwnGuild(6, 5), Is.False);
        Assert.That(UgcRules.OwnGuild(0, 0), Is.False);

        int[] posters = [0, 1, 2, 0];
        Assert.That(UgcRules.GuildPosterIdValid(2, posters), Is.True);
        Assert.That(UgcRules.GuildPosterIdValid(0, posters), Is.False);
        Assert.That(UgcRules.GuildPosterIdValid(3, posters), Is.False);
        Assert.That(UgcRules.GuildPosterIdValid(-1, posters), Is.False);

        Assert.That(UgcRules.GuildConfirmAllowed(100, 100, true), Is.True);
        Assert.That(UgcRules.GuildConfirmAllowed(100, 101, true), Is.False);
        Assert.That(UgcRules.GuildConfirmAllowed(100, 100, false), Is.False);
        Assert.That(UgcRules.GuildConfirmAllowed(0, 0, true), Is.False);
    }

    [Test]
    public void Listing_StopOnlyOnSale_DeleteOnlyOffSale() {
        Assert.That(UgcRules.ListingStopAllowed(UgcMarketListingStatus.Active), Is.True);
        Assert.That(UgcRules.ListingStopAllowed(UgcMarketListingStatus.Expired), Is.False);
        Assert.That(UgcRules.ListingStopAllowed(UgcMarketListingStatus.Hold), Is.False);
        Assert.That(UgcRules.ListingStopAllowed(UgcMarketListingStatus.None), Is.False);
        Assert.That(UgcRules.ListingDeleteAllowed(UgcMarketListingStatus.Active), Is.False);
        Assert.That(UgcRules.ListingDeleteAllowed(UgcMarketListingStatus.Expired), Is.True);
        Assert.That(UgcRules.ListingDeleteAllowed(UgcMarketListingStatus.Hold), Is.True);
    }

    [Test]
    public void BlueprintConfirm_OnlyTheStagedPreview() {
        Assert.That(UgcRules.BlueprintConfirmAllowed(100, 100, true), Is.True);
        Assert.That(UgcRules.BlueprintConfirmAllowed(100, 101, true), Is.False);
        Assert.That(UgcRules.BlueprintConfirmAllowed(100, 100, false), Is.False);
        Assert.That(UgcRules.BlueprintConfirmAllowed(0, 0, true), Is.False);
    }

    [Test]
    public void DesignName_LengthOfTheDesignWindow() {
        Assert.That(UgcRules.DesignNameValid("abc", 14), Is.True);
        Assert.That(UgcRules.DesignNameValid("abcdefghijklmn", 14), Is.True);
        Assert.That(UgcRules.DesignNameValid("\uAC00\uB098\uB2E4", 14), Is.True);
        // no lower limit: the client only shows the minimum in its hint text
        Assert.That(UgcRules.DesignNameValid("ab", 14), Is.True);
        Assert.That(UgcRules.DesignNameValid("", 14), Is.True);
        Assert.That(UgcRules.DesignNameValid(null, 14), Is.False);
        Assert.That(UgcRules.DesignNameValid("abcdefghijklmno", 14), Is.False);
        Assert.That(UgcRules.DesignNameValid("ab\ncd", 14), Is.False);
        Assert.That(UgcRules.DesignNameValid("ab\0cd", 14), Is.False);
        // constants not loaded: no limit
        Assert.That(UgcRules.DesignNameValid(new string('a', 40), 0), Is.True);
    }

    [Test]
    public void ProfilePath_OnlyTheCharactersStoredPicture() {
        const string file = "0f8fad5b-d9cb-469f-a165-70867728950e";
        Assert.That(UgcRules.ProfilePathValid($"data/profiles/avatar/77/{file}.png", 77), Is.True);
        Assert.That(UgcRules.ProfilePathValid($"data/profiles/avatar/78/{file}.png", 77), Is.False);
        Assert.That(UgcRules.ProfilePathValid($"data/profiles/avatar/770/{file}.png", 77), Is.False);
        Assert.That(UgcRules.ProfilePathValid($"data/profiles/avatar/77/../78/{file}.png", 77), Is.False);
        Assert.That(UgcRules.ProfilePathValid($"data/profiles/avatar/77/{file}.jpg", 77), Is.False);
        Assert.That(UgcRules.ProfilePathValid("data/profiles/avatar/77/.png", 77), Is.False);
        Assert.That(UgcRules.ProfilePathValid($"http://example.com/data/profiles/avatar/77/{file}.png", 77), Is.False);
        Assert.That(UgcRules.ProfilePathValid("", 77), Is.False);
        Assert.That(UgcRules.ProfilePathValid(null, 77), Is.False);
        Assert.That(UgcRules.ProfilePathValid($"data/profiles/avatar/0/{file}.png", 0), Is.False);
        Assert.That(UgcRules.ProfilePathValid("data/profiles/avatar/77/" + new string('a', 200) + ".png", 77), Is.False);
    }

    // Ugc 12: the wedding profile picture the web server stored for the character, under its own root.
    [Test]
    public void WeddingProfilePath_OnlyTheCharactersStoredPicture() {
        const string file = "0f8fad5b-d9cb-469f-a165-70867728950e";
        Assert.That(UgcRules.WeddingProfilePathValid($"data/profiles/wedding/77/{file}.png", 77), Is.True);
        Assert.That(UgcRules.WeddingProfilePathValid($"data/profiles/wedding/78/{file}.png", 77), Is.False);
        Assert.That(UgcRules.WeddingProfilePathValid($"data/profiles/avatar/77/{file}.png", 77), Is.False);
        Assert.That(UgcRules.ProfilePathValid($"data/profiles/wedding/77/{file}.png", 77), Is.False);
        Assert.That(UgcRules.WeddingProfilePathValid($"data/profiles/wedding/77/../78/{file}.png", 77), Is.False);
        Assert.That(UgcRules.WeddingProfilePathValid($"data/profiles/wedding/77/{file}.jpg", 77), Is.False);
        Assert.That(UgcRules.WeddingProfilePathValid(null, 77), Is.False);
    }

    // GitHub issue #137. A slot's date and hour are in the server's zone (the one TimeSync sends, in which the client picks
    // them), not UTC: with the server 6 hours west of UTC at 12:30 its time, the 13:00 hour is still to come, is reserved,
    // starts at 19:00 UTC, is read back from that instant as the same date and hour, and is live at 13:10 its time.
    [Test]
    public void BannerHours_RunInTheServersZone() {
        TimeZoneInfo west = TimeZoneInfo.CreateCustomTimeZone("utc-6", TimeSpan.FromHours(-6), "utc-6", "utc-6");
        var now = new DateTimeOffset(2026, 11, 11, 18, 30, 0, TimeSpan.Zero);

        Assert.That(UgcRules.BannerTimeOpen(20261111, 13, now, west), Is.True);
        Assert.That(UgcRules.BannerTimeOpen(20261111, 12, now, west), Is.True);
        Assert.That(UgcRules.BannerTimeOpen(20261111, 11, now, west), Is.False);
        Assert.That(UgcRules.BannerStart(20261111, 13, west), Is.EqualTo(new DateTimeOffset(2026, 11, 11, 19, 0, 0, TimeSpan.Zero)));

        var slots = new List<BannerSlot>();
        List<BannerSlot> got = UgcRules.ReserveBannerSlots(slots, 1, [(20261111, 13), (20261111, 14)], 7, 24, now, west, out _);
        Assert.That(got.Select(slot => slot.Hour), Is.EqualTo(new[] { 13, 14 }));
        Assert.That(got[0].ActivateTime, Is.EqualTo(new DateTimeOffset(2026, 11, 11, 19, 0, 0, TimeSpan.Zero)));
        Assert.That(got[0].ActivateTime.Offset, Is.EqualTo(TimeSpan.Zero));

        var loaded = new BannerSlot(1, got[0].ActivateTime, 1, null, west);
        Assert.That((loaded.Date, loaded.Hour), Is.EqualTo((20261111, 13)));

        Assert.That(UgcRules.SetLiveBannerSlot(slots, new DateTimeOffset(2026, 11, 11, 19, 10, 0, TimeSpan.Zero), west), Is.True);
        Assert.That(slots.Where(slot => slot.Active), Is.EqualTo(new[] { got[0] }));
    }

    // The live slot is the current hour's by date and hour: a slot of the same day and hour of another month is not,
    // and the earlier hour's slot stops being live when the next hour starts, also with no slot in that hour.
    [Test]
    public void LiveBannerSlot_IsTheCurrentHoursOnly() {
        var earlier = new BannerSlot(1, 20261105, 10);
        var current = new BannerSlot(1, 20261105, 11);
        var nextMonth = new BannerSlot(1, 20261205, 11);
        var slots = new List<BannerSlot> { earlier, current, nextMonth };

        Assert.That(UgcRules.SetLiveBannerSlot(slots, new DateTimeOffset(2026, 11, 5, 10, 30, 0, TimeSpan.Zero), TimeZoneInfo.Utc), Is.True);
        Assert.That(slots.Where(slot => slot.Active), Is.EqualTo(new[] { earlier }));
        Assert.That(UgcRules.SetLiveBannerSlot(slots, new DateTimeOffset(2026, 11, 5, 10, 59, 0, TimeSpan.Zero), TimeZoneInfo.Utc), Is.False);

        Assert.That(UgcRules.SetLiveBannerSlot(slots, new DateTimeOffset(2026, 11, 5, 11, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc), Is.True);
        Assert.That(slots.Where(slot => slot.Active), Is.EqualTo(new[] { current }));
        Assert.That(slots.FirstOrDefault(slot => slot.Active), Is.SameAs(current));

        // Another zone's clock is the same instant.
        Assert.That(UgcRules.SetLiveBannerSlot(slots, new DateTimeOffset(2026, 11, 5, 20, 10, 0, TimeSpan.FromHours(9)), TimeZoneInfo.Utc), Is.False);

        Assert.That(UgcRules.SetLiveBannerSlot(slots, new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc), Is.True);
        Assert.That(slots.Where(slot => slot.Active), Is.Empty);

        current.Expired = true;
        Assert.That(UgcRules.SetLiveBannerSlot(slots, new DateTimeOffset(2026, 11, 5, 11, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc), Is.False);
        Assert.That(slots.Where(slot => slot.Active), Is.Empty);
    }
}
