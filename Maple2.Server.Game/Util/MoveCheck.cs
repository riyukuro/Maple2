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
            // On an npc, held on to or in its grab, the client syncs a node of the npc, which goes as fast as the npc.
            if (npc != null && !MoveRules.TooFar(npc.Position, sync.Position, MoveRules.HoldReach)) {
                player.Moves.Carried(ticks[i], sync.Position, now);
                continue;
            }
            if (player.Moves.Add(ticks[i], sync.Position, now, session.Config.MoveLag, session.Config.SyncClock.IsFast(now), maxDistance) is { } from) {
                pullBack ??= from;
                Log(from, sync, maxDistance);
            }
        }
        if (pullBack is not { } back || !Refuses(session)) {
            return true;
        }
        if (player.Moves.PullBackDue(now)) {
            session.Send(PortalPacket.MoveByPortal(player, back, player.Rotation));
        }
        player.Moves.PulledBack(back, now);
        return false;

        void Log(Vector3 from, StateSync sync, float bound) {
            if (player.Moves.CountFast(now) is > 0 and int count) {
                logger.Information("Fast move: player {Player} ({CharacterId}) from {From} to {To} in state {State} on ride {RideId} beyond {Max} ({Count} since the last line)",
                    session.PlayerName, session.CharacterId, from, sync.Position, sync.State, session.Ride?.Ride?.Metadata.Id ?? 0, bound, count);
            }
        }
    }

    public static bool Refuses(GameSession session) => MoveCheckSetting.Enforce && !CharacterLimits.Exempt(session.Player.AdminPermissions);
}
