using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Game.Ugc;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The ad banner reservation (Ugc 19, CUgcPreReserve): i64 banner id, i32 count, then per hour i64 uid, i32, i64 banner
// id, i32 date, i32 hour, i64. The reply is Ugc 20 (i64 banner id, i32 count, the slots); the client takes it only when
// the count is the number of hours it asked for, else it shows "code = 43" (FUN_141b35540, 0x2b). GitHub issue #137:
// the client shows an hour as taken only from the banner's hour list (Ugc 8), so a reservation is followed by that list,
// and asking again for hours the character already holds gives them back. The banner and prices are made up.
public class UgcBannerReserveTests {
    private const int Town = 90000100;
    private const long BannerId = 7001;
    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private UgcHandler handler = null!;
    private FieldUgcBanner banner = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new BannerTable([new BannerTable.Entry(BannerId, Town, Enumerable.Repeat(50L, 24).ToList())]));
        test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        typeof(FieldManager).GetField(nameof(FieldManager.Banners))!.SetValue(session.Field,
            new System.Collections.Concurrent.ConcurrentDictionary<long, FieldUgcBanner>());
        banner = new FieldUgcBanner(session.Field!, BannerId, Town, []);
        session.Field!.Banners[BannerId] = banner;
        test.TakeSent();
        handler = new UgcHandler {
            WebStorage = new WebStorage(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
                NullLogger<WebStorage>.Instance),
            ItemMetadata = session.ItemMetadata,
            TableMetadata = test.TableMetadata,
            World = null!,
        };
    }

    // Hours later than now, as (date, hour) in the server's zone.
    private static (int Date, int Hour)[] Later(params int[] hoursLater) {
        return hoursLater.Select(later => {
            // From the UTC instant, so no hour falls in a local clock change.
            DateTimeOffset when = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow.AddHours(later), TimeZoneInfo.Local);
            return (when.Year * 10000 + when.Month * 100 + when.Day, when.Hour);
        }).ToArray();
    }

    private void Reserve(params (int Date, int Hour)[] hours) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(19);
            writer.WriteLong(BannerId);
            writer.WriteInt(hours.Length);
            foreach ((int date, int hour) in hours) {
                writer.WriteLong(0);
                writer.WriteInt(0);
                writer.WriteLong(BannerId);
                writer.WriteInt(date);
                writer.WriteInt(hour);
                writer.WriteLong(0);
            }
        }));
    }

    // Another player on the field: it gets what the field broadcasts.
    private TestGameSession Bystander() {
        var other = new TestGameSession(test.Options);
        other.Start();
        session.Field!.Players[999001] = other.Session.Player;
        other.TakeSent();
        return other;
    }

    private static List<byte[]> Ugc(List<byte[]> sent, byte mode) =>
        sent.Where(packet => TestGameSession.Op(packet) == SendOp.Ugc && packet[2] == mode).ToList();

    private static int ReplyCount(byte[] reply) => BitConverter.ToInt32(reply, 11);

    // Ugc 8: i64 banner id, i32 count, then per hour i64 date * 100000 + hour, the author, a bool.
    private static List<long> ListedKeys(byte[] list) {
        Assert.That(BitConverter.ToInt64(list, 3), Is.EqualTo(BannerId));
        int count = BitConverter.ToInt32(list, 11);
        var keys = new List<long>();
        int at = 15;
        for (int i = 0; i < count; i++) {
            keys.Add(BitConverter.ToInt64(list, at));
            at += 8;
            int chars = BitConverter.ToUInt16(list, at);
            at += 2 + chars * 2 + 1;
        }
        Assert.That(at, Is.EqualTo(list.Length));
        return keys;
    }

    [Test]
    public void Reserve_ThenTheBannersHoursAreSentWithTheNewOnes() {
        (int Date, int Hour)[] hours = Later(2, 3);
        Reserve(hours);
        List<byte[]> sent = test.TakeSent();
        Assert.That(ReplyCount(Ugc(sent, 20).Single()), Is.EqualTo(2));
        Assert.That(ListedKeys(Ugc(sent, 8).Single()), Is.EquivalentTo(hours.Select(hour => hour.Date * 100000L + hour.Hour)));
    }

    // The hours of a reservation whose upload failed are still the character's; asked again (the client showed them
    // free) they are given back, so the reply holds every hour asked for.
    [Test]
    public void Reserve_TheSameHoursAgain_GivesThemBack() {
        (int Date, int Hour)[] hours = Later(2, 3);
        Reserve(hours);
        test.TakeSent();
        Reserve(hours);
        Assert.That(ReplyCount(Ugc(test.TakeSent(), 20).Single()), Is.EqualTo(2));
        Assert.That(banner.SlotsSnapshot(), Has.Count.EqualTo(2));
    }

    // An hour another character holds fails the request (code 43 on the client): the request's other hours are not
    // kept, and the hour list the client gets shows the taken hour.
    [Test]
    public void Reserve_WithAnotherCharactersHour_TakesNothing() {
        (int Date, int Hour)[] hours = Later(2, 3);
        var other = new BannerSlot(BannerId, hours[1].Date, hours[1].Hour) { Id = 900, OwnerId = session.CharacterId + 1 };
        lock (banner.Slots) {
            banner.Slots.Add(other);
        }
        Reserve(hours);
        List<byte[]> sent = test.TakeSent();
        Assert.That(ReplyCount(Ugc(sent, 20).Single()), Is.EqualTo(0));
        Assert.That(banner.SlotsSnapshot(), Is.EqualTo(new[] { other }));
        Assert.That(ListedKeys(Ugc(sent, 8).Single()), Is.EqualTo(new[] { hours[1].Date * 100000L + hours[1].Hour }));
    }

    // Zero hours is no reservation: nothing is answered and no list is sent.
    [Test]
    public void Reserve_NoHours_NothingSent() {
        TestGameSession other = Bystander();
        Reserve();
        Assert.That(test.TakeSent(), Is.Empty);
        Assert.That(other.TakeSent(), Is.Empty);
    }

    // The field gets the hour list only when the banner's hours changed; a request that took nothing new (the asker's
    // own hours again, or another's hour) sends the list to the asker only.
    [Test]
    public void Reserve_TheListGoesToTheFieldOnlyWhenHoursWereTaken() {
        TestGameSession other = Bystander();
        (int Date, int Hour)[] hours = Later(2, 3);
        Reserve(hours);
        Assert.That(Ugc(test.TakeSent(), 8), Has.Count.EqualTo(1));
        Assert.That(ListedKeys(Ugc(other.TakeSent(), 8).Single()), Has.Count.EqualTo(2));

        Reserve(hours);
        Assert.That(Ugc(test.TakeSent(), 8), Has.Count.EqualTo(1));
        Assert.That(other.TakeSent(), Is.Empty);

        var taken = new BannerSlot(BannerId, Later(4)[0].Date, Later(4)[0].Hour) { Id = 901, OwnerId = session.CharacterId + 1 };
        lock (banner.Slots) {
            banner.Slots.Add(taken);
        }
        Reserve(Later(5, 4));
        List<byte[]> sent = test.TakeSent();
        Assert.That(ReplyCount(Ugc(sent, 20).Single()), Is.EqualTo(0));
        Assert.That(ListedKeys(Ugc(sent, 8).Single()), Has.Count.EqualTo(3));
        Assert.That(other.TakeSent(), Is.Empty);
    }
}
