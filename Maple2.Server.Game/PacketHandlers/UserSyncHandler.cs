using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.PacketHandlers;

public class UserSyncHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.UserSync;

    public override void Handle(GameSession session, IByteReader packet) {
        if (session.State != SessionState.Connected || session.Field == null) {
            return;
        }

        // The sync number: a sync written before the client had the last new one is dropped (SyncNumberRules).
        if (!session.AcceptsSync(packet.ReadByte())) {
            return;
        }
        packet.ReadInt(); // ServerTicks
        packet.ReadInt(); // ClientTicks

        byte segments = packet.ReadByte();
        if (segments == 0) {
            return;
        }

        var stateSyncs = new StateSync[segments];
        int[] ticks = new int[segments];
        for (int i = 0; i < segments; i++) {
            var playerState = packet.Peek<ActorState>();
            StateSync stateSync = playerState switch {
                ActorState.CoupleEmotion => new StateSyncCoupleEmotion(),
                ActorState.MicroGameRps => new StateSyncRps(),
                ActorState.MicroGameCoupleDance => new StateSyncCoupleDance(),
                ActorState.WeddingEmotion => new StateSyncWeddingEmotion(),
                _ => new StateSync()
            };

            stateSync.ReadFrom(packet);
            // The other clients' reader fails the whole packet on a sub state of 179 or more, or on the byte
            // after the speed outside 0..0x13: such a record is not sent on.
            if (!StateSyncRules.IsRelayable((byte) stateSync.SubState, stateSync.Unknown1)) {
                return;
            }
            stateSyncs[i] = stateSync;

            ticks[i] = packet.ReadInt(); // ClientTicks
        }

        // Chosen here: a move further than a player goes in that time is only logged, nothing is refused or reset.
        long now = Environment.TickCount64;
        for (int i = 0; i < segments; i++) {
            if (session.Config.SyncClock.Add(ticks[i], now)) {
                Logger.Information("Fast clock: the position ticks of {Player} ({CharacterId}) run ahead of the server's time", session.PlayerName, session.CharacterId);
            }
            if (session.Player.Moves.Add(ticks[i], stateSyncs[i].Position, now, session.Config.MoveLag, session.Config.SyncClock.IsFast(now)) is { } from
                && session.Player.Moves.CountFast(now) is > 0 and int count) {
                Logger.Information("Fast move: player {Player} ({CharacterId}) from {From} to {To} in state {State} ({Count} since the last line)",
                    session.PlayerName, session.CharacterId, from, stateSyncs[i].Position, stateSyncs[i].State, count);
            }
        }
        FallDamageHandler.LogExcess(Logger, session, session.Config.FallWatch.Seen(stateSyncs.Select(stateSync => stateSync.Position), now), now);

        using (var buffer = new PoolByteWriter()) {
            buffer.Player(session.Player.ObjectId, stateSyncs);
            session.Field?.Broadcast(buffer, sender: session);
        }

        session.Player.OnStateSync(stateSyncs[^1]);
    }
}
