using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.PacketHandlers;

public class RideSyncHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.RideSync;

    public override void Handle(GameSession session, IByteReader packet) {
        if (session.State != SessionState.Connected || session.Field == null) {
            return;
        }
        // The client sends RideSync only from its mount's controller (StateRideeController, state.cpp:536), and the
        // other clients drop one for a player without a mount (CSceneStateGame::OnRideSync, scenestategame.cpp:2478).
        // Without a ride the records would still move the player and set its state to Ride.
        if (session.Ride?.Ride == null) {
            return;
        }

        // The sync number, as UserSync: a ride sync written before the client had the last new one is dropped.
        if (!session.AcceptsSync(packet.Peek<byte>())) {
            return;
        }
        StateSync[]? stateSyncs = ReadRecords(packet, out int[] ticks);
        if (stateSyncs == null) {
            return;
        }

        // As UserSync: a move further than the ride goes in that time is only logged (RideSpeed, MoveWindow).
        Ride ride = session.Ride.Ride;
        float maxDistance = RideSpeed.MaxDistance(ride.Metadata.Speed,
            session.Player.Stats.Values[SpecialAttribute.RidingSpeed].Multiplier(),
            session.Player.Stats.Values[SpecialAttribute.RidingRunSpeed].Multiplier());
        long now = Environment.TickCount64;
        for (int i = 0; i < stateSyncs.Length; i++) {
            if (session.Player.RideMoves.Add(ticks[i], stateSyncs[i].Position, now, session.Config.MoveLag, session.Config.SyncClock.IsFast(now), maxDistance) is { } from
                && session.Player.RideMoves.CountFast(now) is > 0 and int count) {
                Logger.Information("Fast ride: player {Player} ({CharacterId}) on ride {RideId} from {From} to {To} beyond {Max} ({Count} since the last line)",
                    session.PlayerName, session.CharacterId, ride.Metadata.Id, from, stateSyncs[i].Position, maxDistance, count);
            }
        }
        // A rider getting off mid-air falls from the ride's fall top, a position of these records (pcbase.cpp:3414, 2114).
        FallDamageHandler.LogExcess(Logger, session, session.Config.FallWatch.Seen(stateSyncs.Select(stateSync => stateSync.Position), now), now);

        using (var buffer = new PoolByteWriter()) {
            buffer.Ride(session.Player.ObjectId, stateSyncs);
            session.Field?.Broadcast(buffer, sender: session);
        }

        session.Player.OnStateSync(stateSyncs[^1], maxDistance);
    }

    // The client writes RideSync like UserSync (StateRideeController::vfunc_0): u8, i32 server tick, i32 elapsed,
    // u8 count, then per record the same virtual record writer, so a record of a state with extras (couple
    // emotion, rps, couple dance, wedding emotion) carries them here too, and the client's tick.
    // Null for no record or for a record the other clients' reader would fail on.
    public static StateSync[]? ReadRecords(IByteReader packet) => ReadRecords(packet, out _);

    public static StateSync[]? ReadRecords(IByteReader packet, out int[] ticks) {
        packet.ReadByte(); // Unknown
        packet.ReadInt(); // ServerTicks
        packet.ReadInt(); // ClientTicks

        StateSync[]? stateSyncs = GuideObjectSyncHandler.ReadRecords(packet, out ticks);
        if (stateSyncs == null) {
            return null;
        }
        foreach (StateSync stateSync in stateSyncs) {
            AsRide(stateSync);
        }
        return stateSyncs;
    }

    // A walk record of a rider goes on as the ride state.
    public static void AsRide(StateSync stateSync) {
        if (stateSync.State is ActorState.Walk) {
            stateSync.State = ActorState.Ride;
        }
    }
}
