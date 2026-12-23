using System.Text;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Model.Game;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager.Field.DesignLab;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

// The GameMaker dialog's script request (our design lab, not retail): Play sends the script file, the console's
// Execute one line, both as sub 0x1e + the text (u16 byte length + UTF-8). It runs in the owner's own design lab room
// only (DesignLabRoom.Run); anywhere else, or from anyone else, it is refused with a notice. Subs 0x20-0x2D (UgdSub, our
// design) are the room's projects and the published ones (DesignLabProjects), each answered with a Ugd 0x11D (UgdPacket).
public class UgdHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Ugd;

    public const short ScriptCommand = 0x1e;
    public const string Refused = "[lab] scripts run only in your own design lab";

    public required BanWordStorage BanWordStorage { private get; init; }

    public override void Handle(GameSession session, IByteReader packet) {
        if (packet.Available < 2) {
            return;
        }
        short sub = packet.ReadShort();
        Func<string, bool> banned = BanWordStorage.Checker(BanTextChecks.Text);
        if (sub == ScriptCommand) {
            if (TryReadText(packet, out string? text)) {
                Run(session, text, banned);
            }
            return;
        }
        HandleProject(session, sub, packet, banned);
    }

    // The stored script of the project the room holds, to its owner, on a connection that agreed on DesignLabScript: sent
    // before the answer of the List, Save or Load it belongs to. room: the sender's own (DesignLabProjects.Room passed for
    // the request). Never a published entry's, also not the player's own: it is played, not opened. onlyNew: not when the
    // client has that version's.
    private static void SendScript(GameSession session, DesignLabRoom? room, bool onlyNew) {
        if (room?.Project is not { } project || room.PublishedId != 0 || !session.Extensions.Has(ServerExtension.DesignLabScript)) return;
        if (onlyNew && session.DesignLabScriptKnown == (project.Id, project.Version)) return;
        if (ExtensionPacket.DesignLabScript(project.Id, project.Version, project.Script) is not { } packet) return;
        session.DesignLabScriptKnown = (project.Id, project.Version);
        session.Send(packet);
    }

    // A project request (UgdSub); a short one is dropped.
    public static void HandleProject(GameSession session, short sub, IByteReader packet, Func<string, bool> banned) {
        switch (sub) {
            case UgdSub.List: {
                if (CharacterLimits.RefuseLookup(session, Environment.TickCount64)) {
                    session.Send(UgdPacket.ProjectList(DesignLabProjects.Code.TooSoon, [], session.Field?.DesignLab?.Project?.Id ?? 0, session.Field?.DesignLab?.IsRunning ?? false));
                    return;
                }
                DesignLabProjects.Code code = DesignLabProjects.List(session, banned, out IList<UgdProject> projects, out DesignLabRoom? room);
                SendScript(session, room, onlyNew: true);
                session.Send(UgdPacket.ProjectList(code, projects, room?.Project?.Id ?? 0, room?.IsRunning ?? false));
                return;
            }
            case UgdSub.Save: {
                if (packet.Available < 8 + 2) return;
                long id = packet.ReadLong();
                if (!TryReadUnicode(packet, out string name) || packet.Available < 1) return;
                string? script = null;
                if (packet.ReadBool()) {
                    if (!TryReadText(packet, out string text)) return;
                    script = text;
                }
                if (CharacterLimits.RefuseSave(session, Environment.TickCount64)) {
                    session.Send(UgdPacket.Project(sub, DesignLabProjects.Code.TooSoon, null));
                    return;
                }
                DesignLabProjects.Code code = DesignLabProjects.Save(session, banned, id, name, script, out UgdProject? saved);
                if (saved != null) {
                    // The client has the script it sent; the room's, or one kept over an empty text, it does not.
                    if (script != null && script == saved.Script) {
                        session.DesignLabScriptKnown = (saved.Id, saved.Version);
                    }
                    SendScript(session, session.Field?.DesignLab, onlyNew: true);
                }
                session.Send(UgdPacket.Project(sub, code, saved));
                // Refused for a project the room does not hold: the list tells the client which one it holds.
                if (code == DesignLabProjects.Code.Failed && id != 0 && session.Field?.DesignLab?.Project?.Id != id) {
                    HandleProject(session, UgdSub.List, packet, banned);
                }
                return;
            }
            case UgdSub.Load: {
                if (packet.Available < 8) return;
                DesignLabProjects.Code code = DesignLabProjects.Load(session, banned, packet.ReadLong(), out UgdProject? project);
                if (project != null) {
                    SendScript(session, session.Field?.DesignLab, onlyNew: false);
                }
                session.Send(UgdPacket.Project(sub, code, project));
                return;
            }
            case UgdSub.Start: {
                DesignLabProjects.Code code = DesignLabProjects.Start(session, banned);
                session.Send(UgdPacket.RoomState(sub, code, session.Field?.DesignLab?.IsRunning ?? false));
                return;
            }
            case UgdSub.Stop: {
                DesignLabProjects.Code code = DesignLabProjects.Stop(session, banned);
                session.Send(UgdPacket.RoomState(sub, code, session.Field?.DesignLab?.IsRunning ?? false));
                return;
            }
            case UgdSub.Rename: {
                if (packet.Available < 8 + 2) return;
                long id = packet.ReadLong();
                if (!TryReadUnicode(packet, out string name)) return;
                if (CharacterLimits.RefuseSave(session, Environment.TickCount64)) {
                    session.Send(UgdPacket.Changed(sub, DesignLabProjects.Code.TooSoon, id));
                    return;
                }
                session.Send(UgdPacket.Changed(sub, DesignLabProjects.Rename(session, banned, id, name), id));
                return;
            }
            case UgdSub.Delete: {
                if (packet.Available < 8) return;
                long id = packet.ReadLong();
                session.Send(UgdPacket.Changed(sub, DesignLabProjects.Delete(session, banned, id), id));
                return;
            }
            case UgdSub.Publish: {
                if (packet.Available < 8 + 2) return;
                long id = packet.ReadLong();
                if (!TryReadUnicode(packet, out string description)) return;
                DesignLabProjects.Code code = DesignLabProjects.Publish(session, banned, id, description, out UgdPublished? published);
                session.Send(UgdPacket.Published(sub, code, published));
                return;
            }
            case UgdSub.Browse: {
                if (packet.Available < 1 + 4 + 2) return;
                byte sort = packet.ReadByte();
                int page = packet.ReadInt();
                if (!TryReadUnicode(packet, out string search)) return;
                if (CharacterLimits.RefuseLookup(session, Environment.TickCount64)) {
                    session.Send(UgdPacket.Browse(DesignLabProjects.Code.TooSoon, (byte) UgdPublishRules.SortOf(sort), null));
                    return;
                }
                DesignLabProjects.Code code = DesignLabProjects.Browse(session, sort, page, search, out UgdBrowsePage? found);
                session.Send(UgdPacket.Browse(code, (byte) UgdPublishRules.SortOf(sort), found));
                return;
            }
            case UgdSub.PlayPublished: {
                if (packet.Available < 8) return;
                DesignLabProjects.Code code = DesignLabProjects.PlayPublished(session, banned, packet.ReadLong(), out UgdPublished? entry);
                session.Send(UgdPacket.Published(sub, code, entry));
                return;
            }
            case UgdSub.Rate: {
                if (packet.Available < 8 + 1) return;
                long id = packet.ReadLong();
                DesignLabProjects.Code code = DesignLabProjects.Rate(session, id, packet.ReadByte(), out UgdPublished? rated);
                session.Send(UgdPacket.Rated(code, id, rated));
                return;
            }
            case UgdSub.Report: {
                if (packet.Available < 8 + 1) return;
                long id = packet.ReadLong();
                session.Send(UgdPacket.Changed(sub, DesignLabProjects.Report(session, id, packet.ReadByte()), id));
                return;
            }
            case UgdSub.Withdraw: {
                if (packet.Available < 8) return;
                long id = packet.ReadLong();
                session.Send(UgdPacket.Changed(sub, DesignLabProjects.Withdraw(session, id), id));
                return;
            }
            case UgdSub.Hide: {
                if (packet.Available < 8 + 1) return;
                long id = packet.ReadLong();
                bool hide = packet.ReadBool();
                session.Send(UgdPacket.Hidden(DesignLabProjects.Hide(session, id, hide), id, hide));
                return;
            }
        }
    }

    // A unicode string (short char count, UTF-16); false when the packet is shorter.
    private static bool TryReadUnicode(IByteReader packet, out string text) {
        text = string.Empty;
        if (packet.Available < 2) return false;
        short length = packet.ReadShort();
        if (length < 0 || packet.Available < length * 2) return false;
        text = Encoding.Unicode.GetString(packet.ReadBytes(length * 2));
        return true;
    }

    // The text after the sub: a u16 byte length and that many UTF-8 bytes. false: the packet is shorter.
    public static bool TryReadText(IByteReader packet, out string text) {
        text = string.Empty;
        if (packet.Available < 2) {
            return false;
        }
        int length = packet.Read<ushort>();
        if (packet.Available < length) {
            return false;
        }
        text = Encoding.UTF8.GetString(packet.ReadBytes(length));
        return true;
    }

    public static void Run(GameSession session, string text, Func<string, bool> banned) {
        FieldManager? field = session.Field;
        if (field == null || field.DesignLabOwner == 0 || field.DesignLabOwner != session.CharacterId
            || field.FieldInstance?.Type != InstanceType.GameMaker) {
            session.Send(NoticePacket.Message(Refused));
            return;
        }
        field.OpenDesignLab(banned).Run(text);
    }
}
