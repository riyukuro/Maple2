using System.Numerics;
using Maple2.Model.Enum;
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
    // A place that is neither the one of a server move nor the one before it is refused without a move, as the server's own is
    // on its way.
    // Refused: a place farther than the window's bound or the budget allows (MoveWindow), and one far outside the map.
    // Only logged: a rise with nothing behind it, and a long step through a wall.
    public static bool Takes(GameSession session, StateSync[] syncs, int[] ticks, ILogger logger) {
        FieldPlayer player = session.Player;
        long now = Environment.TickCount64;
        float maxDistance = player.MoveBound();
        Vector3? pullBack = null;
        bool dropped = false;
        for (int i = 0; i < syncs.Length; i++) {
            StateSync sync = syncs[i];
            if (session.Config.SyncClock.Add(ticks[i], now) && player.MoveLog.Count(MoveFinding.FastClock, now) is > 0 and int fastClocks) {
                logger.Information("Fast clock (log only) on map {MapId}: the position ticks of player object {ObjectId} run ahead of the server's time ({Count} since the last line)",
                    player.Field.MapId, player.ObjectId, fastClocks);
            }
            // A rank duel's onlooker: its client puts it at the zero point and nothing on the field meets it.
            if (player.Field.IsOnlooker(player)) {
                player.Moves.Carried(ticks[i], sync.Position, now);
                player.Climb.Clear();
                continue;
            }
            IActor? carrier = Carrier(player, sync);
            if (carrier == null && player.Field.FarOutside(sync.Position)) {
                pullBack ??= player.Position;
                Log(MoveFinding.OutsideTheMap, player.Position, sync, 0);
                continue;
            }
            // Its first place on the actor is measured like any other, but where the server has it follow one.
            if (carrier != null && (player.Moves.GoesWith(carrier.ObjectId, now) || sync.State is ActorState.TriggerFollowNpc or ActorState.Observer)) {
                player.Moves.Carried(ticks[i], sync.Position, now, carrier.ObjectId);
                player.Climb.Clear();
                continue;
            }
            bool moved = player.Moves.MovedByServer(now);
            // An npc's grab takes the player to it at once: not out of the way the player has.
            float extra = player.Field.ForceZones.SpeedAt(player.Position, now - player.Moves.LateBy(now)) + (OnMapObject(sync) ? player.Field.ObjectSpeed(sync) : 0);
            float perSecond = carrier != null && sync.State == ActorState.GrabTarget ? 0 : player.MovePerSecond(sync) + extra * MoveRules.BudgetSlack;
            Vector3? found = player.Moves.Add(ticks[i], sync.Position, now, session.Config.MoveLag, session.Config.SyncClock.IsFast(now), maxDistance + extra, perSecond);
            if (player.Moves.Elsewhere) {
                dropped = true;
                Log(MoveFinding.AfterAServerMove, player.Position, sync, maxDistance);
                continue;
            }
            if (found is { } from) {
                pullBack ??= from;
                Log(player.Moves.OverBudget ? MoveFinding.InTenSeconds : MoveFinding.InASecond, from, sync, maxDistance);
                continue;
            }
            if (carrier != null) {
                player.Moves.Carried(ticks[i], sync.Position, now, carrier.ObjectId);
            }
            Watch(session, sync, ticks[i], now, moved, logger);
        }
        if (pullBack == null && !dropped || !Refuses(session)) {
            return true;
        }
        if (pullBack is { } back) {
            if (player.Moves.PullBackDue(now)) {
                session.Send(PortalPacket.MoveByPortal(player, back, player.Rotation));
            }
            player.Moves.PulledBack(back, now);
        }
        return false;

        // No names: the object id tells the players of a map apart.
        void Log(MoveFinding kind, Vector3 from, StateSync sync, float bound) {
            if (player.MoveLog.Count(kind, now) is > 0 and int count) {
                logger.Information("Move check {Finding} ({Answer}) on map {MapId}: player object {ObjectId} in state {State} on ride {RideId} went {Distance} units from {From} to {To}, bound {Max} ({Count} since the last line)",
                    kind, Refuses(session) ? "refused" : "log only", player.Field.MapId, player.ObjectId, sync.State, session.Ride?.Ride?.Metadata.Id ?? 0,
                    MoveRules.Distance(from, sync.Position), from, sync.Position, bound, count);
            }
        }
    }

    // The actor the player is put next to by its client and not by its own way, when it is near enough: the npc it holds on
    // to or that has it in its grab, and what the server has it follow (FieldPlayer.Follows).
    private static IActor? Carrier(FieldPlayer player, StateSync sync) {
        IActor? actor = player.Field.LivingNpc(AiTargetState.ActorOf(sync)) as IActor ?? player.Followed(sync.State);
        return actor != null && !MoveRules.TooFar(actor.Position, sync.Position, MoveRules.HoldReach) ? actor : null;
    }

    public static bool Refuses(GameSession session) => MoveCheckSetting.Enforce && !CharacterLimits.Exempt(session.Player.AdminPermissions);

    private static void Watch(GameSession session, StateSync sync, int tick, long now, bool moved, ILogger logger) {
        FieldPlayer player = session.Player;
        // moved: the server had moved the player before this position, which can be the first from the new place.
        if (MoveRules.Climbs(sync.State) || session.Ride?.Ride != null || OnMapObject(sync) || moved) {
            player.Climb.Clear();
        } else if (player.Climb.Add(tick, sync.Position.Z, now) is { } rise && player.MoveLog.Count(MoveFinding.Climb, now) is > 0 and int climbs) {
            logger.Information("Climb (log only) on map {MapId}: player object {ObjectId} rose {Rise} units within a second to {To} in state {State} ({Count} since the last line)",
                player.Field.MapId, player.ObjectId, rise, sync.Position, sync.State, climbs);
        }
        if (player.Moves.LongStepFrom is { } from && player.Field.WallBetween(from, sync.Position)
            && player.MoveLog.Count(MoveFinding.ThroughAWall, now) is > 0 and int steps) {
            logger.Information("Step through a wall (log only) on map {MapId}: player object {ObjectId} went {Distance} units from {From} to {To} in state {State} ({Count} since the last line)",
                player.Field.MapId, player.ObjectId, MoveRules.Distance(from, sync.Position), from, sync.Position, sync.State, steps);
        }
    }

    // The client names the map object it stands on (field 4 of the sync), a moving platform or a tram.
    public static bool OnMapObject(StateSync sync) => (sync.Flags & StateSync.Flag.Flag5) != 0;
}
