using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Model.Game.Ugc;

public class UgcBanner {
    public readonly long Id;
    public readonly int MapId;
    public readonly List<BannerSlot> Slots;

    public UgcBanner(long id, int mapId, List<BannerSlot> slots) {
        Id = id;
        MapId = mapId;
        Slots = slots;
    }

    // Slots is read and changed by the field's thread and by the sessions' packet threads, also of
    // a session that has left the field: every use holds lock (Slots), or works on this copy.
    public List<BannerSlot> SlotsSnapshot() {
        lock (Slots) {
            return [.. Slots];
        }
    }
}

public class BannerSlot : IByteSerializable {
    public long Id;
    public readonly int Date;
    public readonly int Hour;
    public readonly long BannerId;
    public bool Active;
    public UgcItemLook? Template;
    public bool Expired;
    // The character that reserved the slot (Ugc mode 19). Kept in memory only: 0 after a restart.
    public long OwnerId;

    public readonly DateTimeOffset ActivateTime;

    public BannerSlot() { }

    // The date and hour are the server's (zone, the host's by default): the zone TimeSync sends, in which the client
    // picks them (CMsTime). The start is kept as a UTC instant.
    public BannerSlot(long bannerId, int date, int hour, TimeZoneInfo? zone = null) {
        BannerId = bannerId;
        Date = date;
        Hour = hour;

        ActivateTime = UgcRules.BannerStart(date, hour, zone ?? TimeZoneInfo.Local).ToUniversalTime();
    }

    public BannerSlot(long id, DateTimeOffset dateInUnixSeconds, long bannerId, UgcItemLook? template, TimeZoneInfo? zone = null) {
        Id = id;
        ActivateTime = dateInUnixSeconds;

        DateTimeOffset local = TimeZoneInfo.ConvertTime(ActivateTime, zone ?? TimeZoneInfo.Local);
        Date = local.Year * 10000 + local.Month * 100 + local.Day;
        Hour = local.Hour;

        BannerId = bannerId;
        Template = template;
    }

    public void WriteTo(IByteWriter pWriter) {
        pWriter.WriteLong(Id);
        pWriter.WriteInt(Active ? 2 : 1); // idk
        pWriter.WriteLong(BannerId);
        pWriter.WriteInt(Date);
        pWriter.WriteInt(Hour);
        pWriter.WriteLong();
    }
}
