using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field.DesignLab;

namespace Maple2.Server.Game.Packets;

// The design lab's project answers (our design, not retail: the retail client reads no Ugd 0x11D). Sent only in answer
// to a project request (UgdHandler subs 0x20-0x26), so a client that sends none never gets one. Each starts with the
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
}
