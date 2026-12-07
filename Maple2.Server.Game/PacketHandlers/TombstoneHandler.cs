using Maple2.Model.Enum;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.PacketHandlers;

public class TombstoneHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Tombstone;

    public override void Handle(GameSession session, IByteReader packet) {
        if (session.Field is null) return;
        int objectId = packet.ReadInt();
        int hits = packet.ReadInt();

        if (!session.Field.TryGetPlayer(objectId, out FieldPlayer? player) || player.Tombstone == null) {
            return;
        }

        // The count used to be cut to a byte and subtracted in a byte: a count above what was left wrapped around
        // and filled the tombstone again, and 255 broke it in one packet.
        if (!TombstoneRules.IsHit(hits, objectId, session.Player.ObjectId)) {
            return;
        }
        if (!TombstoneRules.PlayerCanHit(player.Tombstone.HitsRemaining, player.DeathState, BuffManager.BlocksRevival(player.Buffs.EnumerateBuffs()))) {
            return;
        }

        // The hit is the hitter's skill meeting the tombstone (worldservice_1.cpp:9330-9376): a live hitter near it, at
        // a skill's pace.
        if (session.Player.IsDead
            || !TombstoneRules.InHitRange(session.Player.Position, player.Position, InteractRules.ReachSlack)
            || !TombstoneRules.TakeHit(Environment.TickCount64, ref session.Player.TombstoneHitWindowTick, ref session.Player.TombstoneHitsInWindow)) {
            return;
        }
        player.Tombstone.Hit();
        session.ConditionUpdate(ConditionType.hit_tombstone);
    }
}
