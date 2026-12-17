using System.Numerics;
using Maple2.Model.Common;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model.Skill;

namespace Maple2.Server.Game.Packets;

public static class VibratePacket {
    private enum Command : byte {
        Attack = 1,
        Invoke = 2,
    }

    public static ByteWriter Attack(string entityId, DamageRecord damage) {
        var pWriter = Packet.Of(SendOp.Vibrate);
        pWriter.Write<Command>(Command.Attack);
        pWriter.WriteString(entityId);
        pWriter.WriteLong(damage.SkillUid);
        pWriter.WriteInt(damage.SkillId);
        pWriter.WriteShort(damage.Level);
        pWriter.WriteByte(damage.MotionPoint);
        pWriter.WriteByte(damage.AttackPoint);
        pWriter.Write<Vector3S>(damage.Position);
        pWriter.WriteInt(Environment.TickCount);
        pWriter.WriteString();
        pWriter.WriteByte();

        return pWriter;
    }

    // An npc's cast (SkillState.SkillCastAttack): the cast's uid, skill, level, motion and attack point at the
    // caster's position, no bone and flag 0, as the official server sends it for an npc's attack.
    public static ByteWriter Attack(string entityId, SkillRecord cast, Vector3 position) {
        var pWriter = Packet.Of(SendOp.Vibrate);
        pWriter.Write<Command>(Command.Attack);
        pWriter.WriteString(entityId);
        pWriter.WriteLong(cast.CastUid);
        pWriter.WriteInt(cast.SkillId);
        pWriter.WriteShort(cast.Level);
        pWriter.WriteByte(cast.MotionPoint);
        pWriter.WriteByte(cast.AttackPoint);
        pWriter.Write<Vector3S>(position);
        pWriter.WriteInt(Environment.TickCount);
        pWriter.WriteString();
        pWriter.WriteByte();

        return pWriter;
    }

    public static ByteWriter Invoke(string entityId) {
        var pWriter = Packet.Of(SendOp.Vibrate);
        pWriter.Write<Command>(Command.Invoke);
        pWriter.WriteString(entityId);
        pWriter.WriteString();
        pWriter.WriteByte();

        return pWriter;
    }

    public static ByteWriter Hide(string entityId) {
        var pWriter = Packet.Of(SendOp.HideVibrate);
        pWriter.WriteString(entityId);

        return pWriter;
    }

    public static ByteWriter Show(string entityId) {
        var pWriter = Packet.Of(SendOp.ShowVibrate);
        pWriter.WriteString(entityId);

        return pWriter;
    }
}
