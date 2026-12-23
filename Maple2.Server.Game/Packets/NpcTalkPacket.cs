using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.Packets;

public static class NpcTalkPacket {
    private enum Command : byte {
        Close = 0,
        Respond = 1,
        Continue = 2,
        Action = 3,
        Update = 4,
        AllianceQuestTalk = 8,
        AllianceTalk = 9,
    }

    public static ByteWriter Close() {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.Close);

        return pWriter;
    }

    public static ByteWriter Respond(FieldNpc npc, NpcTalkType type, NpcDialogue dialogue) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.Respond);
        pWriter.WriteInt(npc.ObjectId);
        pWriter.Write<NpcTalkType>(type);
        pWriter.Write<NpcDialogue>(dialogue);

        return pWriter;
    }

    public static ByteWriter Continue(NpcTalkType type, NpcDialogue dialogue, int questId = 0) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.Continue);
        pWriter.Write<NpcTalkType>(type);
        pWriter.WriteInt(questId);
        pWriter.Write<NpcDialogue>(dialogue);

        return pWriter;
    }

    public static ByteWriter MovePlayer(int portalId) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.Action);
        pWriter.Write<NpcTalkAction>(NpcTalkAction.MovePlayer);
        pWriter.WriteInt(portalId);

        return pWriter;
    }

    public static ByteWriter OpenDialog(string name, string tags) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.Action);
        pWriter.Write<NpcTalkAction>(NpcTalkAction.OpenDialog);
        pWriter.WriteUnicodeString(name);
        pWriter.WriteUnicodeString(tags);

        return pWriter;
    }

    public static ByteWriter RewardItem(IList<Item> items) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.Action);
        pWriter.Write<NpcTalkAction>(NpcTalkAction.RewardItem);
        pWriter.WriteInt(items.Count);
        foreach (Item item in items) {
            pWriter.WriteInt(item.Id);
            pWriter.WriteByte((byte) item.Rarity);
            pWriter.WriteInt(item.Amount);
            pWriter.WriteClass<Item>(item);
        }

        return pWriter;
    }

    public static ByteWriter RewardExp(long exp) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.Action);
        pWriter.Write<NpcTalkAction>(NpcTalkAction.RewardExp);
        // An int64, shown as the "exp" line of the page's reward box and in the reward notice (uitalkcinematic.cpp:1280,
        // cinematiccomponent.cpp:361-364). The notice comes from here only: ExpUp with message 0 writes the chat line.
        pWriter.WriteLong(exp);

        return pWriter;
    }

    // The mood line of a maid's talk page: "mood rose (or fell) by n" (uitalkcinematic.cpp:1300, cinematiccomponent.cpp:370-381).
    public static ByteWriter MaidMood(int change) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.Action);
        pWriter.Write<NpcTalkAction>(NpcTalkAction.MaidMood);
        pWriter.WriteInt(change);

        return pWriter;
    }

    // The closeness line of a maid's talk page: "closeness rose by n", and with gradeUp the rank the field's maid has
    // now (uitalkcinematic.cpp:1307, cinematiccomponent.cpp:383-401).
    public static ByteWriter MaidAffinity(int exp, bool gradeUp) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.Action);
        pWriter.Write<NpcTalkAction>(NpcTalkAction.MaidAffinity);
        pWriter.WriteInt(exp);
        pWriter.WriteBool(gradeUp);

        return pWriter;
    }

    public static ByteWriter RewardMeso(long mesos) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.Action);
        pWriter.Write<NpcTalkAction>(NpcTalkAction.RewardMeso);
        pWriter.WriteLong(mesos);

        return pWriter;
    }

    public static ByteWriter Cutscene(string movieString, int mapId) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.Action);
        pWriter.Write<NpcTalkAction>(NpcTalkAction.Cutscene);
        pWriter.WriteInt(mapId);
        pWriter.WriteUnicodeString(movieString);

        return pWriter;
    }

    public static ByteWriter Update(ScriptContent script) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.Update);
        pWriter.WriteUnicodeString(script.Text);
        pWriter.WriteUnicodeString(script.VoiceId);
        pWriter.WriteUnicodeString(script.Illustration);

        return pWriter;
    }

    // The reply to the alliance window's accept (NpcTalk 8): UITalkManager::OnTalkPacket mode 8 reads the talk type,
    // the quest id, the script state, the page and the button as mode 2 does, then loads the quest's talk and opens
    // the talk scene (ReloadScript).
    public static ByteWriter AllianceQuestTalk(NpcTalkType type, NpcDialogue dialogue, int questId) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.AllianceQuestTalk);
        pWriter.Write<NpcTalkType>(type);
        pWriter.WriteInt(questId);
        pWriter.Write<NpcDialogue>(dialogue);

        return pWriter;
    }

    public static ByteWriter AllianceTalk(NpcTalkType type, NpcDialogue dialogue) {
        var pWriter = Packet.Of(SendOp.NpcTalk);
        pWriter.Write<Command>(Command.AllianceTalk);
        pWriter.Write<NpcTalkType>(type);
        pWriter.Write<NpcDialogue>(dialogue);

        return pWriter;
    }
}
