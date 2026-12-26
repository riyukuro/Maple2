using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.Packets;

public static class GuideObjectPacket {
    private enum Command : byte {
        Create = 0,
        Remove = 1,
        Sync = 2,
        Release = 3,
    }

    public static ByteWriter Create(FieldGuideObject guideObject) {
        // the client's create has no ball type; balls go through HomeActionPacket.AddBall
        if (guideObject.Value is BallGuideObject) {
            throw new ArgumentException("ball guide objects are created with HomeActionPacket.AddBall", nameof(guideObject));
        }
        var pWriter = Packet.Of(SendOp.GuideObject);
        pWriter.Write<Command>(Command.Create);
        pWriter.WriteClass<FieldGuideObject>(guideObject);

        return pWriter;
    }

    public static ByteWriter Remove(FieldGuideObject guideObject) {
        var pWriter = Packet.Of(SendOp.GuideObject);
        pWriter.Write<Command>(Command.Remove);
        pWriter.WriteInt(guideObject.ObjectId);
        pWriter.WriteLong(guideObject.CharacterId);

        return pWriter;
    }

    // Mode 3: the client stops the guide where it is (CSkillMagicControlGuide::ReleaseGuide, cubecraft_1.cpp:1380); it
    // stays until its remove.
    public static ByteWriter Release(FieldGuideObject guideObject) {
        if (ClientVersion.IsGms2) return WireNumbers.Lacks(SendOp.GuideObject, (byte) Command.Release);
        var pWriter = Packet.Of(SendOp.GuideObject);
        pWriter.Write<Command>(Command.Release);
        pWriter.WriteInt(guideObject.ObjectId);
        pWriter.WriteLong(guideObject.CharacterId);

        return pWriter;
    }

    public static void GuideObject(this PoolByteWriter buffer, int guideObjectId, params StateSync[] syncStates) {
        buffer.Write<SendOp>(SendOp.GuideObject);
        buffer.Write<Command>(Command.Sync);
        buffer.WriteInt(guideObjectId);
        buffer.WriteByte((byte) syncStates.Length);
        foreach (StateSync entry in syncStates) {
            buffer.WriteClass<StateSync>(entry);
        }
    }
}
