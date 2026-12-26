using System.Numerics;
using System.Text;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Model.Game;

public class StateSync : IByteSerializable, IByteDeserializable {
    [Flags]
    public enum Flag : byte {
        None = 0,
        Flag1 = 1,
        Flag2 = 2,
        Flag3 = 4,
        Animation = 8,
        Flag5 = 16,
        Flag6 = 32,
    }

    public ActorState State;
    public ActorSubState SubState;
    public Flag Flags;

    public Vector3 Position;
    public short Rotation;
    public byte Animation;
    public float UnknownFloat1;
    public float UnknownFloat2;
    public Vector3 Speed;
    public byte Unknown1; // Always 2...
    public short Rotation2; // Rotation * 10
    public short Unknown3;
    // Not a counter: the cell of the fall return cube the client stands on, int.MaxValue when it is on none or falling.
    public int SyncNumber;

    #region Flag1
    public int Flag1Unknown;
    #endregion

    #region Flag2
    public int Flag2Unknown;
    #endregion

    #region Flag3
    public short Flag3Unknown;
    #endregion

    #region AnimationFlag
    public string? AnimationName;
    #endregion

    #region Flag5
    public Vector3 Flag5Unknown1;
    public string? Flag5Unknown2;
    #endregion

    #region Flag6
    public int Flag6Unknown1;
    public string? Flag6Unknown2;
    #endregion

    #region Gms2
    // Two payloads of the global client's record without a flag in the Korean one: bit 4 (a number and a name) and bit 5,
    // the couple emotion (two object ids, a byte, two vectors), which the Korean client has behind the record of state 58.
    public (int Value, string Name)? Gms2Named;
    public byte[]? Gms2Couple;
    private const int GMS2_COUPLE_LENGTH = 4 + 4 + 1 + 12 + 12;
    #endregion

    public virtual void WriteTo(IByteWriter writer) {
        if (ClientVersion.IsGms2) {
            WriteGms2(writer);
            return;
        }
        writer.Write<ActorState>(State);
        writer.Write<ActorSubState>(SubState);
        writer.Write<Vector3S>(Position);
        writer.WriteShort(Rotation);
        writer.WriteByte(Animation);

        if ((Animation & 0x80) != 0) {
            writer.WriteFloat(UnknownFloat1);
            writer.WriteFloat(UnknownFloat2);
        }

        writer.Write<Vector3S>(Speed);
        writer.WriteByte(Unknown1);
        writer.WriteShort(Rotation2);
        writer.WriteShort(Unknown3);

        writer.Write<Flag>(Flags);
        if (Flags.HasFlag(Flag.Flag1)) {
            writer.WriteInt(Flag1Unknown);
        }
        if (Flags.HasFlag(Flag.Flag2)) {
            writer.WriteInt(Flag2Unknown);
        }
        if (Flags.HasFlag(Flag.Flag3)) {
            writer.WriteShort(Flag3Unknown);
        }
        if (Flags.HasFlag(Flag.Animation)) {
            writer.WriteUnicodeString(AnimationName ?? "");
        }
        if (Flags.HasFlag(Flag.Flag5)) {
            writer.Write<Vector3>(Flag5Unknown1);
            writer.WriteUnicodeString(Flag5Unknown2 ?? "");
        }
        if (Flags.HasFlag(Flag.Flag6)) {
            writer.WriteInt(Flag6Unknown1);
            writer.WriteUnicodeString(Flag6Unknown2 ?? "");
        }
        writer.WriteInt(SyncNumber);
    }

    // The global client's record (0x14047c2f0, 0x14047c4d0): the flags come first, a skill and its level share one bit and
    // stand in front of the position, and the other payloads have other bits. Flags keeps the Korean client's meaning here,
    // so what the server reads of a record is the same with either client; the id behind Flag2 has no place in this one.
    private void WriteGms2(IByteWriter writer) {
        bool skill = (Flags & (Flag.Flag1 | Flag.Flag3)) != 0;
        int bits = (skill ? 1 : 0)
            | (Flags.HasFlag(Flag.Flag5) ? 2 : 0)
            | (Flags.HasFlag(Flag.Flag6) ? 4 : 0)
            | (Flags.HasFlag(Flag.Animation) ? 8 : 0)
            | (Gms2Named != null ? 16 : 0)
            | (Gms2Couple != null ? 32 : 0);
        writer.Write<ActorState>(State);
        writer.Write<ActorSubState>(SubState);
        writer.WriteByte((byte) bits);
        if (skill) {
            writer.WriteInt(Flag1Unknown);
            writer.WriteShort(Flag3Unknown);
        }
        writer.Write<Vector3S>(Position);
        writer.WriteShort(Rotation);
        writer.WriteByte(Animation);
        if ((Animation & 0x80) != 0) {
            writer.WriteFloat(UnknownFloat1);
            writer.WriteFloat(UnknownFloat2);
        }
        writer.Write<Vector3S>(Speed);
        writer.WriteByte(Unknown1);
        writer.WriteShort(Rotation2);
        writer.WriteShort(Unknown3);
        if (Flags.HasFlag(Flag.Flag5)) {
            writer.Write<Vector3>(Flag5Unknown1);
            writer.WriteUnicodeString(Flag5Unknown2 ?? "");
        }
        if (Flags.HasFlag(Flag.Flag6)) {
            writer.WriteInt(Flag6Unknown1);
            writer.WriteUnicodeString(Flag6Unknown2 ?? "");
        }
        if (Flags.HasFlag(Flag.Animation)) {
            writer.WriteUnicodeString(AnimationName ?? "");
        }
        if (Gms2Named is { } named) {
            writer.WriteInt(named.Value);
            writer.WriteUnicodeString(named.Name);
        }
        if (Gms2Couple != null) {
            writer.WriteBytes(Gms2Couple);
        }
        writer.WriteInt(SyncNumber);
    }

    private void ReadGms2(IByteReader reader) {
        State = reader.Read<ActorState>();
        SubState = reader.Read<ActorSubState>();
        int bits = reader.ReadByte();
        Flags = ((bits & 1) != 0 ? Flag.Flag1 | Flag.Flag3 : Flag.None)
            | ((bits & 2) != 0 ? Flag.Flag5 : Flag.None)
            | ((bits & 4) != 0 ? Flag.Flag6 : Flag.None)
            | ((bits & 8) != 0 ? Flag.Animation : Flag.None);
        if ((bits & 1) != 0) {
            Flag1Unknown = reader.ReadInt();
            Flag3Unknown = reader.ReadShort();
        }
        Position = reader.Read<Vector3S>();
        Rotation = reader.ReadShort();
        Animation = reader.ReadByte();
        if ((Animation & 0x80) != 0) {
            UnknownFloat1 = reader.ReadFloat();
            UnknownFloat2 = reader.ReadFloat();
        }
        Speed = reader.Read<Vector3S>();
        Unknown1 = reader.ReadByte();
        Rotation2 = reader.ReadShort();
        Unknown3 = reader.ReadShort();
        if ((bits & 2) != 0) {
            Flag5Unknown1 = reader.Read<Vector3>();
            Flag5Unknown2 = reader.ReadUnicodeString();
        }
        if ((bits & 4) != 0) {
            Flag6Unknown1 = reader.ReadInt();
            Flag6Unknown2 = reader.ReadUnicodeString();
        }
        if ((bits & 8) != 0) {
            AnimationName = reader.ReadUnicodeString();
        }
        if ((bits & 16) != 0) {
            Gms2Named = (reader.ReadInt(), reader.ReadUnicodeString());
        }
        if ((bits & 32) != 0) {
            Gms2Couple = reader.ReadBytes(GMS2_COUPLE_LENGTH);
        }
        SyncNumber = reader.ReadInt();
    }

    // The tick a client writes behind each record it sends. The global client writes two: its own elapsed time, then the
    // server's time, which is the Korean client's one.
    public static int ReadTick(IByteReader reader) {
        if (ClientVersion.IsGms2) {
            reader.ReadInt();
        }
        return reader.ReadInt();
    }

    public virtual void ReadFrom(IByteReader reader) {
        if (ClientVersion.IsGms2) {
            ReadGms2(reader);
            return;
        }
        State = reader.Read<ActorState>();
        SubState = reader.Read<ActorSubState>();

        Position = reader.Read<Vector3S>();
        Rotation = reader.ReadShort(); // CoordS / 10 (Rotation?)
        Animation = reader.ReadByte();
        // The client tests the top bit, not the whole byte, before the two floats.
        if ((Animation & 0x80) != 0) {
            UnknownFloat1 = reader.ReadFloat();
            UnknownFloat2 = reader.ReadFloat();
        }
        Speed = reader.Read<Vector3S>(); // XYZ Speed?
        Unknown1 = reader.ReadByte();
        Rotation2 = reader.ReadShort(); // CoordS / 10
        Unknown3 = reader.ReadShort(); // CoordS / 1000

        Flags = reader.Read<Flag>();
        if (Flags.HasFlag(Flag.Flag1)) {
            Flag1Unknown = reader.ReadInt();
        }
        if (Flags.HasFlag(Flag.Flag2)) {
            Flag2Unknown = reader.ReadInt();
        }
        if (Flags.HasFlag(Flag.Flag3)) {
            Flag3Unknown = reader.ReadShort();
        }
        if (Flags.HasFlag(Flag.Animation)) {
            AnimationName = reader.ReadUnicodeString();
        }
        if (Flags.HasFlag(Flag.Flag5)) {
            Flag5Unknown1 = reader.Read<Vector3>();
            Flag5Unknown2 = reader.ReadUnicodeString();
        }
        if (Flags.HasFlag(Flag.Flag6)) {
            Flag6Unknown1 = reader.ReadInt();
            Flag6Unknown2 = reader.ReadUnicodeString();
        }

        SyncNumber = reader.ReadInt();
    }

    public override string ToString() {
        var builder = new StringBuilder();
        builder.AppendLine($"State:{State}, SubState:{SubState}, SyncNumber{SyncNumber}");
        builder.AppendLine($" Position:{Position}, Rotation:{Rotation}, Speed:{Speed}");
        builder.AppendLine($" Animation:{Animation} ({UnknownFloat1}, {UnknownFloat2}), Unknown1:{Unknown1}, Rotation2:{Rotation2}, Unknown3:{Unknown3}");
        if (Flags.HasFlag(Flag.Flag1)) {
            builder.Append($"Flag1: {Flag1Unknown}");
        }
        if (Flags.HasFlag(Flag.Flag2)) {
            builder.Append($"Flag2: {Flag2Unknown}");
        }
        if (Flags.HasFlag(Flag.Flag3)) {
            builder.Append($"Flag3: {Flag3Unknown}");
        }
        if (Flags.HasFlag(Flag.Animation)) {
            builder.Append($"Animation: {AnimationName}");
        }
        if (Flags.HasFlag(Flag.Flag5)) {
            builder.Append($"Flag5: {Flag5Unknown1}, {Flag5Unknown2}");
        }
        if (Flags.HasFlag(Flag.Flag6)) {
            builder.Append($"Flag6: {Flag6Unknown1}, {Flag6Unknown2}");
        }

        return builder.ToString();
    }
}
