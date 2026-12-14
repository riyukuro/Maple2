using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field.DesignLab;

namespace Maple2.Server.Game.Packets;

// The design lab's project answers (our design, not retail: the retail client reads no Ugd 0x11D). Sent only in answer
// to a project request (UgdHandler subs 0x20-0x2D), so a client that sends none never gets one. Each starts with the
// request's sub (short) and the result (byte, DesignLabProjects.Code); the rest follows only on Ok.
public static class UgdPacket {
    // 0x20: the account's projects (int count; each: long id, unicode name, int cubes, int script bytes, int version,
    // long last saved as unix seconds), then the room's held project id (0 for none) and whether its script runs.
    public static ByteWriter ProjectList(DesignLabProjects.Code code, ICollection<UgdProject> projects, long heldId, bool running) {
        ByteWriter pWriter = Reply(UgdSub.List, code);
        if (code != DesignLabProjects.Code.Ok) return pWriter;
        pWriter.WriteInt(projects.Count);
        foreach (UgdProject project in projects) {
            pWriter.WriteLong(project.Id);
            pWriter.WriteUnicodeString(project.Name);
            pWriter.WriteInt(project.CubeCount);
            pWriter.WriteInt(project.ScriptBytes);
            pWriter.WriteInt(project.Version);
            // Kept as UTC; the database gives it back with no kind.
            pWriter.WriteLong(new DateTimeOffset(DateTime.SpecifyKind(project.LastModified, DateTimeKind.Utc)).ToUnixTimeSeconds());
        }
        pWriter.WriteLong(heldId);
        pWriter.WriteBool(running);
        return pWriter;
    }

    // 0x21 Save, 0x22 Load: the project id and its version.
    public static ByteWriter Project(short sub, DesignLabProjects.Code code, UgdProject? project) {
        ByteWriter pWriter = Reply(sub, code);
        if (code != DesignLabProjects.Code.Ok || project == null) return pWriter;
        pWriter.WriteLong(project.Id);
        pWriter.WriteInt(project.Version);
        return pWriter;
    }

    // 0x23 Start, 0x24 Stop: whether the script runs now.
    public static ByteWriter RoomState(short sub, DesignLabProjects.Code code, bool running) {
        ByteWriter pWriter = Reply(sub, code);
        if (code != DesignLabProjects.Code.Ok) return pWriter;
        pWriter.WriteBool(running);
        return pWriter;
    }

    // 0x25 Rename, 0x26 Delete: the project id.
    public static ByteWriter Changed(short sub, DesignLabProjects.Code code, long id) {
        ByteWriter pWriter = Reply(sub, code);
        if (code != DesignLabProjects.Code.Ok) return pWriter;
        pWriter.WriteLong(id);
        return pWriter;
    }

    // 0x27 Publish: the published entry id and its new version. 0x29 PlayPublished: the entry id and the version loaded.
    public static ByteWriter Published(short sub, DesignLabProjects.Code code, UgdPublished? entry) {
        ByteWriter pWriter = Reply(sub, code);
        if (code != DesignLabProjects.Code.Ok || entry == null) return pWriter;
        pWriter.WriteLong(entry.Id);
        pWriter.WriteInt(entry.Version);
        return pWriter;
    }

    // 0x28 Browse: byte sort, int page (the one sent, clamped), int total entries, int count; each: long id, int version,
    // unicode name, unicode description, unicode author, int cubes, int script bytes, int rating count, short average
    // x100 (0 with no rating), int clears, long published as unix seconds, bool hidden (only in Mine), bool cleared
    // (by this character, this version), byte my score (0: none).
    public static ByteWriter Browse(DesignLabProjects.Code code, byte sort, UgdBrowsePage? page) {
        ByteWriter pWriter = Reply(UgdSub.Browse, code);
        if (code != DesignLabProjects.Code.Ok || page == null) return pWriter;
        pWriter.WriteByte(sort);
        pWriter.WriteInt(page.Page);
        pWriter.WriteInt(page.Total);
        pWriter.WriteInt(page.Entries.Count);
        foreach (UgdPublished entry in page.Entries) {
            pWriter.WriteLong(entry.Id);
            pWriter.WriteInt(entry.Version);
            pWriter.WriteUnicodeString(entry.Name);
            pWriter.WriteUnicodeString(entry.Description);
            pWriter.WriteUnicodeString(entry.AuthorName);
            pWriter.WriteInt(entry.CubeCount);
            pWriter.WriteInt(entry.ScriptBytes);
            pWriter.WriteInt(entry.RatingCount);
            pWriter.WriteShort((short) entry.Average100);
            pWriter.WriteInt(entry.Clears);
            pWriter.WriteLong(new DateTimeOffset(DateTime.SpecifyKind(entry.PublishTime, DateTimeKind.Utc)).ToUnixTimeSeconds());
            pWriter.WriteBool(entry.Hidden);
            pWriter.WriteBool(entry.Cleared);
            pWriter.WriteByte(entry.MyScore);
        }
        return pWriter;
    }

    // 0x2A Rate: the entry id, its rating count and average x100 after this score.
    public static ByteWriter Rated(DesignLabProjects.Code code, long id, UgdPublished? entry) {
        ByteWriter pWriter = Reply(UgdSub.Rate, code);
        if (code != DesignLabProjects.Code.Ok || entry == null) return pWriter;
        pWriter.WriteLong(id);
        pWriter.WriteInt(entry.RatingCount);
        pWriter.WriteShort((short) entry.Average100);
        return pWriter;
    }

    // 0x2D Hide: the entry id and whether it is hidden now.
    public static ByteWriter Hidden(DesignLabProjects.Code code, long id, bool hidden) {
        ByteWriter pWriter = Reply(UgdSub.Hide, code);
        if (code != DesignLabProjects.Code.Ok) return pWriter;
        pWriter.WriteLong(id);
        pWriter.WriteBool(hidden);
        return pWriter;
    }

    private static ByteWriter Reply(short sub, DesignLabProjects.Code code) {
        var pWriter = Packet.Of(SendOp.Ugd);
        pWriter.WriteShort(sub);
        pWriter.Write<DesignLabProjects.Code>(code);
        return pWriter;
    }
}

// The project requests' subs of Ugd 0x00AE (our design), after the script's 0x1e.
public static class UgdSub {
    public const short List = 0x20;
    // long id (0: a new project), unicode name (empty: keep the name), bool has script, then the script as 0x1e
    // carries it (u16 byte length + UTF-8) when it has one (none: the room's).
    public const short Save = 0x21;
    // long id.
    public const short Load = 0x22;
    public const short Start = 0x23;
    public const short Stop = 0x24;
    // long id, unicode name.
    public const short Rename = 0x25;
    // long id.
    public const short Delete = 0x26;
    // Published projects (UgdPublishRules). long project id, unicode description (empty: none).
    public const short Publish = 0x27;
    // byte sort (0 newest, 1 top rated, 2 friends, 3 mine), int page (from 0), unicode search (empty: all).
    public const short Browse = 0x28;
    // long published id.
    public const short PlayPublished = 0x29;
    // long published id, byte score (1-5).
    public const short Rate = 0x2A;
    // long published id, byte reason (1 offensive, 2 copied, 3 broken, 4 spam, 5 other). Answered as Changed.
    public const short Report = 0x2B;
    // long published id (the author's own). Answered as Changed.
    public const short Withdraw = 0x2C;
    // long published id, bool hide (false: unhide). A GM's.
    public const short Hide = 0x2D;
}
