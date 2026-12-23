using System.Numerics;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Serilog;

namespace Maple2.Server.Game.Util;

// The checks on the positions a client syncs, on foot (UserSync) and on a mount (RideSync) alike.
public static class MoveCheck {
    // Takes the records of a sync. False: they are refused, not passed on, and the player is put back (one move by the
    // server in MoveRules.PullBackEveryMs). MS2_MOVE_CHECKS=log and a GM (CharacterLimits.Exempt) only log.
    // Refused: a place farther than the window's bound or the budget allows (MoveWindow), and one far outside the map.
    // Only logged: a rise with nothing behind it, and a long step through a wall.
    public static bool Takes(GameSession session, StateSync[] syncs, int[] ticks, ILogger logger) {
        FieldPlayer player = session.Player;
        long now = Environment.TickCount64;
        float maxDistance = player.MoveBound();
        Vector3? pullBack = null;
        for (int i = 0; i < syncs.Length; i++) {
            StateSync sync = syncs[i];
            if (session.Config.SyncClock.Add(ticks[i], now)) {
                logger.Information("Fast clock: the position ticks of {Player} ({CharacterId}) run ahead of the server's time", session.PlayerName, session.CharacterId);
            }
            FieldNpc? npc = player.Field.LivingNpc(AiTargetState.ActorOf(sync));
            if (npc == null && player.Field.FarOutside(sync.Position)) {
                pullBack ??= player.Position;
                Log("outside the map", player.Position, sync, 0);
                continue;
            }
            // On an npc, held on to or in its grab, the client syncs a node of the npc, which goes as fast as the npc.
            if (npc != null && !MoveRules.TooFar(npc.Position, sync.Position, MoveRules.HoldReach)) {
                player.Moves.Carried(ticks[i], sync.Position, now);
                player.Climb.Clear();
                continue;
            }
            bool moved = player.Moves.MovedByServer(now);
            if (player.Moves.Add(ticks[i], sync.Position, now, session.Config.MoveLag, session.Config.SyncClock.IsFast(now), maxDistance,
                    player.MovePerSecond(sync)) is { } from) {
                pullBack ??= from;
                Log(player.Moves.OverBudget ? "in 10 seconds" : "in a second", from, sync, maxDistance);
                continue;
            }
            Watch(session, sync, ticks[i], now, moved, logger);
        }
        if (pullBack is not { } back || !Refuses(session)) {
            return true;
        }
        if (player.Moves.PullBackDue(now)) {
            session.Send(PortalPacket.MoveByPortal(player, back, player.Rotation));
        }
        player.Moves.PulledBack(back, now);
        return false;

        void Log(string check, Vector3 from, StateSync sync, float bound) {
            if (player.Moves.CountFast(now) is > 0 and int count) {
                logger.Information("Fast move ({Check}): player {Player} ({CharacterId}) from {From} to {To} in state {State} on ride {RideId} beyond {Max} ({Count} since the last line)",
                    check, session.PlayerName, session.CharacterId, from, sync.Position, sync.State, session.Ride?.Ride?.Metadata.Id ?? 0, bound, count);
            }
        }
    }

    public static bool Refuses(GameSession session) => MoveCheckSetting.Enforce && !CharacterLimits.Exempt(session.Player.AdminPermissions);

    private static void Watch(GameSession session, StateSync sync, int tick, long now, bool moved, ILogger logger) {
        FieldPlayer player = session.Player;
        // moved: the server had moved the player before this position, which can be the first from the new place.
        if (MoveRules.Climbs(sync.State) || session.Ride?.Ride != null || OnMapObject(sync) || moved) {
            player.Climb.Clear();
        } else if (player.Climb.Add(tick, sync.Position.Z, now) is { } rise) {
            logger.Information("Climb (log only): player {Player} ({CharacterId}) rose {Rise} within a second to {To} in state {State}",
                session.PlayerName, session.CharacterId, rise, sync.Position, sync.State);
        }
        if (player.Moves.LongStepFrom is { } from && player.Field.WallBetween(from, sync.Position) && player.Climb.LogsStep(now)) {
            logger.Information("Step through a wall (log only): player {Player} ({CharacterId}) from {From} to {To} in state {State}",
                session.PlayerName, session.CharacterId, from, sync.Position, sync.State);
        }
    }

    // The client names the map object it stands on (field 4 of the sync), a moving platform or a tram.
    public static bool OnMapObject(StateSync sync) => sync.Flags.HasFlag(StateSync.Flag.Flag5);
}
