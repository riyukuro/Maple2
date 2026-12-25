using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;

namespace Maple2.Server.Game.Model;

public class FieldLiftable : FieldEntity<Liftable> {
    public readonly string EntityId;

    public int Count;
    public LiftableState State;
    public long FinishTick;

    public long RespawnTick { get; private set; }

    public FieldLiftable(FieldManager field, int objectId, string entityId, Liftable value) : base(field, objectId, value) {
        EntityId = entityId;
        Count = Value.ItemStackCount;
    }

    // One player at a time: two who lifted the last piece at the same moment both got it.
    public LiftableCube? Pickup() {
        lock (Field.LiftLock) {
            if (Count <= 0 || State != LiftableState.Default) {
                return null;
            }

            Count--;
            // Only respawn if we have a regen time
            if (RespawnTick == 0 && Value.RegenCheckTime > 0) {
                RespawnTick = Field.FieldTick + Value.RegenCheckTime;
            }

            if (Count > 0) {
                Field.Broadcast(LiftablePacket.Update(this));
            } else if (FinishTick > 0) {
                // This is a temp liftable, so we need to remove it. Run out meanwhile: there is nothing to lift.
                if (!Field.RemoveLiftable(this)) {
                    return null;
                }
            } else {
                State = LiftableState.Removed;
                // The last piece taken after that time: the object starts it again, or it would never come back. Chosen here
                // (FORK.md, "Carry object with several pieces").
                if (Value.RegenCheckTime > 0 && RespawnTick <= Field.FieldTick) {
                    RespawnTick = Field.FieldTick + Value.RegenCheckTime;
                }
                Field.Broadcast(LiftablePacket.Update(this));

                // The state hides the object (CLiftableObject::SetState 1). A map liftable is no cube the client holds: a
                // cube remove at its cell makes the client log "[ERROR] No cube on that position", which shows in chat
                // (CubeMapInformationService::FUN_1410c1910, cubemapinformationservice_3.cpp:5208), so none is sent. A
                // plot cube on the same cell is another object (a placed liftable) and stays.
            }

            return new LiftableCube(Value);
        }
    }

    public override void Update(long tickCount) {
        switch (State) {
            case LiftableState.Removed:
                // Also when the time ran out before this update.
                if (RespawnTick != 0) {
                    State = LiftableState.Respawning;
                }
                break;
            case LiftableState.Respawning:
                if (tickCount >= RespawnTick) {
                    lock (Field.LiftLock) {
                        State = LiftableState.Default;
                        Count = Value.ItemStackCount;
                        RespawnTick = 0;
                        Field.Broadcast(LiftablePacket.Update(this));
                    }
                }
                break;
            case LiftableState.Default:
                if (FinishTick != 0 && tickCount > FinishTick) {
                    Field.RemoveLiftable(this);
                    return;
                }
                break;
            case LiftableState.Disabled:
                return;
        }
    }
}
