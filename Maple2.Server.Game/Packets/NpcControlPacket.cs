using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;
using System.Numerics;

namespace Maple2.Server.Game.Packets;

public static class NpcControlPacket {
    public const short ANI_JUMP_A = -2;
    public const short ANI_JUMP_B = -3;

    public static ByteWriter Control(params FieldNpc[] npcs) {
        var pWriter = Packet.Of(SendOp.NpcControl);
        pWriter.WriteShort((short) npcs.Length);

        foreach (FieldNpc npc in npcs) {
            using var buffer = new PoolByteWriter();
            buffer.NpcBuffer(npc);
            pWriter.WriteShort((short) buffer.Length);
            pWriter.WriteBytes(buffer.ToArray());
        }

        return pWriter;
    }

    // flags=0: no HP bar, no additional effects (used for dead/corpse states)
    public static ByteWriter Dead(FieldNpc npc) =>
        SingleNpcPacket(npc, flags: 0, velocity: default, animSpeed: 100,
            bossTargetId: 0, state: ActorState.None, seqId: -1);

    public static ByteWriter CorpseHit(FieldNpc npc) =>
        SingleNpcPacket(npc, flags: 0, velocity: default, animSpeed: 100,
            bossTargetId: 0, state: ActorState.Hit, seqId: -1);

    public static ByteWriter Talk(FieldNpc npc) {
        var pWriter = Packet.Of(SendOp.NpcControl);
        pWriter.WriteShort(1);

        using var buffer = new PoolByteWriter();
        buffer.NpcBuffer(npc, isTalk: true);
        pWriter.WriteShort((short) buffer.Length);
        pWriter.WriteBytes(buffer.ToArray());

        return pWriter;
    }

    /// <summary>
    /// The AI jump node: state 6 (gosJump, the client's StateJumpNpc) with sequence -2 or -3 and the absolute jump
    /// block. Send it once: every packet with sequence -2 / -3 starts the arc again.
    /// </summary>
    public static ByteWriter Jump(FieldNpc npc, short seqId, Vector3 from, Vector3 to, float duration, float scale) =>
        SingleNpcPacket(npc, flags: NpcControlRules.JumpFlags(npc.ControlFlags), velocity: default, animSpeed: 100,
            bossTargetId: npc.BattleState.TargetId, state: ActorState.Jump, seqId: seqId, jump: (from, to, duration, scale, true));

    /// <summary>
    /// A 1-block step jump: state 0 (gosNone) with sequence -2 (Jump_A) and the relative jump block (isAbsolute = false,
    /// end point only). The client plays Jump_A immediately and arcs from the entry's position to <paramref name="to"/>
    /// over 0.45 s (CNpc::ApplySyncBlock, Unk_ArcMover::Set).
    /// </summary>
    public static ByteWriter StepJump(FieldNpc npc, Vector3 from, Vector3 to) =>
        SingleNpcPacket(npc, flags: npc.ControlFlags, velocity: default, animSpeed: 100,
            bossTargetId: npc.BattleState.TargetId, state: ActorState.None, seqId: ANI_JUMP_A,
            jump: (from, to, 0, 0, false), positionOverride: from);

    private static ByteWriter SingleNpcPacket(FieldNpc npc, byte flags, Vector3S velocity,
            short animSpeed, int bossTargetId, ActorState state, short seqId,
            (Vector3 From, Vector3 To, float Duration, float Scale, bool IsAbsolute)? jump = null,
            Vector3? positionOverride = null) {
        var pWriter = Packet.Of(SendOp.NpcControl);
        pWriter.WriteShort(1);

        using var buffer = new PoolByteWriter();
        buffer.WriteNpcEntry(npc, flags, velocity, animSpeed, bossTargetId, state, seqId, jump, positionOverride: positionOverride);
        pWriter.WriteShort((short) buffer.Length);
        pWriter.WriteBytes(buffer.ToArray());
        return pWriter;
    }

    private static void NpcBuffer(this PoolByteWriter buffer, FieldNpc npc, bool isTalk = false) {
        ActorState state;
        short seqId;
        Vector3S velocity = npc.MovementState.Velocity;
        NpcControlRules.HitEntry? hit = null;

        if (isTalk) {
            state = ActorState.Talk;
            seqId = -1;
        } else if (npc.MovementState.IsStepJumping) {
            // Keep playing Jump_A on the client while the 1-block step jump arc runs (state 0, seq -1, vel 0).
            state = ActorState.None;
            seqId = -1;
            velocity = default;
        } else if (npc.MovementState.ShowsJump) {
            // An AI jump in flight: the jump block's state goes on, no new sequence.
            state = ActorState.Jump;
            seqId = -1;
            velocity = default;
        } else {
            hit = npc.MovementState.HitEntry;
            state = npc.ControlState;
            seqId = NpcControlRules.WireSequence(npc.MovementState.State, npc.Animation.PlayingSequence?.Id ?? npc.Animation.IdleSequenceId, hit);
            if (npc.MovementState.State == ActorState.Spawn && npc.SpawnPointSequence != null) {
                seqId = NpcControlRules.SpawnSequenceId(npc.MovementState.SpawnPlays, npc.MovementState.SpawnEnding, seqId);
            }
        }

        buffer.WriteNpcEntry(npc,
            flags: npc.ControlFlags,
            velocity: velocity,
            animSpeed: NpcControlRules.WireAnimSpeed(npc.Animation.SequenceSpeed, !isTalk && npc.MovementState.State == ActorState.Hit),
            bossTargetId: npc.BattleState.TargetId,
            state: state,
            seqId: seqId,
            hit: hit);

        // Set -1 to continue previous animation
        npc.SequenceId = -1;
    }

    // Client: CNpc::ApplySyncBlock (sequence -2 / -3): byte absolute, then two points and two floats, or one
    // point. Nothing follows the block before the state's own fields. Both points are world points: Unk_NpcBeam::Set
    // keeps the end as it is and moves the npc from the start (the relative form: the entry's own position) to it.
    // The first float is the arc's duration in seconds, the second its height scale.
    internal static void WriteJump(this IByteWriter buffer, bool isAbsolute, Vector3 start, Vector3 end, float duration, float scale) {
        buffer.WriteBool(isAbsolute);
        if (isAbsolute) {
            buffer.Write<Vector3>(start);
            buffer.Write<Vector3>(end);
            buffer.WriteFloat(duration);
            buffer.WriteFloat(scale);
        } else {
            buffer.Write<Vector3>(end); // the end as a world point, not an offset
        }
    }

    private static void WriteNpcEntry(this PoolByteWriter buffer, FieldNpc npc,
            byte flags, Vector3S velocity, short animSpeed, int bossTargetId,
            ActorState state, short seqId, (Vector3 From, Vector3 To, float Duration, float Scale, bool IsAbsolute)? jump = null,
            NpcControlRules.HitEntry? hit = null, Vector3? positionOverride = null) {
        buffer.WriteInt(npc.ObjectId);
        buffer.WriteByte(flags);
        buffer.Write<Vector3S>(positionOverride ?? npc.Position);
        buffer.WriteShort((short) (npc.Transform.RotationAnglesDegrees.Z * 10));
        buffer.Write<Vector3S>(velocity);
        buffer.WriteShort(animSpeed);

        if (npc.Value.IsBoss) {
            buffer.WriteInt(bossTargetId);
        }

        buffer.Write<ActorState>(state);
        buffer.WriteShort(seqId);
        buffer.WriteShort(npc.SequenceCounter);

        // Animation (-2 = Jump_A, -3 = Jump_B). The relative block used to send (0, 0, 0) as the end, which flew the
        // npc to the world origin; without a jump the npc now hops on the spot.
        if (seqId is ANI_JUMP_A or ANI_JUMP_B) {
            if (jump is { } arc) {
                buffer.WriteJump(isAbsolute: arc.IsAbsolute, arc.From, arc.To, arc.Duration, arc.Scale);
            } else {
                buffer.WriteJump(isAbsolute: false, default, npc.Position, 0, 0);
            }
        }

        switch (state) {
            case ActorState.Hit:
                // Client: StateHitData (see NpcControlRules.HitEntry).
                buffer.WriteFloat(hit?.Delay ?? 0);
                buffer.WriteFloat(hit?.PushTime ?? 0);
                buffer.WriteFloat(hit?.Lift ?? 0);
                buffer.WriteBool(hit?.Down ?? false);
                break;
            case ActorState.Spawn:
                buffer.WriteInt(npc.SpawnPointId);
                break;
        }
    }
}
