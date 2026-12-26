using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

public class GuideObjectSyncHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.GuideObjectSync;

    public override void Handle(GameSession session, IByteReader packet) {
        if (session.State != SessionState.Connected || session.Field == null) {
            return;
        }

        var type = packet.Read<GuideObjectType>();
        if (type == GuideObjectType.SkillGuide) {
            HandleMagicGuide(session, packet);
            return;
        }
        if (session.GuideObject == null || type != session.GuideObject.Value.Type) {
            return;
        }

        StateSync[]? stateSyncs = ReadRecords(packet);
        if (stateSyncs == null) {
            return;
        }

        using (var buffer = new PoolByteWriter()) {
            buffer.GuideObject(session.GuideObject.ObjectId, stateSyncs);
            session.Field.Broadcast(buffer, sender: session);
        }

        // The record's rotation is in tenths of a degree, as in UserSync (FieldPlayer); the heading a later
        // GuideObject create sends follows the last move too.
        float degrees = stateSyncs[^1].Rotation / 10f;
        session.GuideObject.Position = stateSyncs[^1].Position;
        session.GuideObject.Rotation = new Vector3(0, 0, degrees);
        session.GuideObject.Heading = new Vector3(0, 0, degrees < 0 ? degrees + 360f : degrees);
    }

    // The owner steering its magic guide (StateSkillMagicControl, kind 2): taken only for a live guide its client still
    // steers (not released) and only while every record stays where that client can put it (MagicControlRules.MoveAllowed:
    // within maxDistance of where it was made, on that z; a guide with maxDistance 0 does not move). Anything else is
    // dropped whole and the other clients keep the guide where it was. The guide keeps the direction it was made with.
    private static void HandleMagicGuide(GameSession session, IByteReader packet) {
        if (session.MagicGuide is not { Value: SkillMagicControlGuide { Released: false } control } guide) {
            return;
        }
        StateSync[]? stateSyncs = ReadRecords(packet);
        if (stateSyncs == null || stateSyncs.Any(sync => !MagicControlRules.MoveAllowed(control.Origin, sync.Position, control.MaxDistance))) {
            return;
        }

        using (var buffer = new PoolByteWriter()) {
            buffer.GuideObject(guide.ObjectId, stateSyncs);
            session.Field!.Broadcast(buffer, sender: session);
        }
        guide.Position = stateSyncs[^1].Position;
    }

    // After the kind: u8 count, then per record the UserSync record and the client's tick (StateSync.ReadTick).
    // Null for no record or for a record the other clients' reader would fail on.
    public static StateSync[]? ReadRecords(IByteReader packet) => ReadRecords(packet, out _);

    // ticks: the client's tick of each record.
    public static StateSync[]? ReadRecords(IByteReader packet, out int[] ticks) {
        ticks = [];
        byte segments = packet.ReadByte();
        if (segments == 0) {
            return null;
        }

        var stateSyncs = new StateSync[segments];
        int[] recordTicks = new int[segments];
        for (int i = 0; i < segments; i++) {
            StateSync? stateSync = ReadRecord(packet);
            if (stateSync == null) {
                return null;
            }
            stateSyncs[i] = stateSync;

            recordTicks[i] = StateSync.ReadTick(packet); // ClientTicks
        }

        ticks = recordTicks;
        return stateSyncs;
    }

    // One record, without its tick. Null for a record the other clients' reader would fail on: as UserSync, it is not
    // sent on.
    public static StateSync? ReadRecord(IByteReader packet) {
        var playerState = packet.Peek<ActorState>();
        StateSync stateSync = playerState switch {
            ActorState.CoupleEmotion => new StateSyncCoupleEmotion(),
            ActorState.MicroGameRps => new StateSyncRps(),
            ActorState.MicroGameCoupleDance => new StateSyncCoupleDance(),
            ActorState.WeddingEmotion => new StateSyncWeddingEmotion(),
            _ => new StateSync(),
        };

        stateSync.ReadFrom(packet);
        return StateSyncRules.IsRelayable((byte) stateSync.SubState, stateSync.Unknown1) ? stateSync : null;
    }
}
