using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Model;

public class FieldInteract : FieldEntity<InteractObjectMetadata> {
    public readonly string EntityId;

    private long nextTick;
    private long reactTick;
    // When an object used with uses left hides (0: no hide pending); its reset (nextTick) runs on from the use.
    private long hideTick;

    public IInteractObject Object { get; init; }
    public InteractType Type => Value.Type;

    private int reactLimit;
    public InteractState State { get; private set; }
    public int SpawnId { get; init; }
    // A map treasure chest (MapChestRules): what it gives when opened.
    public MapChestRules.Kind Chest { get; init; }
    // The timeEventData type 4 row that put the object on the field (0: none).
    public int TimeEventId { get; init; }
    // A map treasure chest is added with the Add packet, which says reactable: it starts so, with no update sent.
    public InteractState InitialState {
        init {
            State = value;
            if (value == InteractState.Reactable) {
                ReactableTick = Environment.TickCount64;
            }
        }
    }
    // When the object last turned reactable (0: never). The client casts on an object it does not find usable without
    // sending the start, and sends the end if the object turned usable meanwhile (CInteractObject::vfunc_8 and vfunc_10
    // test vfunc_4, state 1 among other things; interactobject.cpp:391-400, 596-624).
    public long ReactableTick { get; private set; }

    public FieldInteract(FieldManager field, int objectId, string entityId, InteractObjectMetadata value, IInteractObject interactObject) : base(field, objectId, value) {
        EntityId = entityId;
        // Map interact objects start reactable with no pending timer; StartTriggers then sets trigger-controlled
        // objects to Normal or Hidden without a boot timer flipping them back on the first tick.
        State = InteractState.Reactable;
        nextTick = 0;
        reactLimit = Value.ReactCount > 0 ? Value.ReactCount : int.MaxValue;
        Object = interactObject;
    }

    private readonly GatherRespawn gatherRespawn = new();

    // A gathered object: its state stays as it is for the field; only this character waits resetTime.
    public bool Gather(long characterId) {
        if (State != InteractState.Reactable) {
            return false;
        }
        return gatherRespawn.Take(characterId, Environment.TickCount64, Value.Time.Reset);
    }

    public bool React() {
        if (State != InteractState.Reactable) {
            return false;
        }

        reactTick = Environment.TickCount64;
        reactLimit--;
        // A map treasure chest is opened once: it hides after its hide time, as KMS2 sends it. A timeEventData type 4
        // object is opened once in its run too (chosen here: no rule says when its resetTime would bring it back).
        if (Chest != MapChestRules.Kind.None || TimeEventId != 0) {
            reactLimit = 0;
        }
        if (reactLimit > 0) {
            SetState(InteractState.Normal);
            nextTick = reactTick + Value.Time.Reset;
            // Used with uses left, it still hides its hide time after the use; its reset time brings it back. A reset
            // due by then brings it back with no hide on the way.
            if (InteractHideRules.HideWait(Value.Time.Hide) is var wait and > 0 && (Value.Time.Reset <= 0 || wait < Value.Time.Reset)) {
                hideTick = reactTick + wait;
            }
        } else {
            if (Value.Time.Hide > 0) {
                SetState(InteractState.Normal);
                nextTick = reactTick + InteractHideRules.HideWait(Value.Time.Hide);
            } else if (Chest == MapChestRules.Kind.None && TimeEventId == 0) {
                // A used-up map object with no hide time stays normal: the KR scripts wait on its state 0 (02000385
                // and 02000393 pick a character with interact 10001083-10001085, 52000071 its doors 10001103-10001105,
                // all reactCount 1 and hideTime 0) and never on 2; so do 02000388, 02000441 and 52100011 for their
                // objects with a react count above 1 and no hide time.
                SetState(InteractState.Normal);
                nextTick = 0;
            } else {
                // Immediately hide if no delay.
                SetState(InteractState.Hidden);
                nextTick = 0;
            }
        }

        return true;
    }

    public void SetState(InteractState state) {
        // An explicit state change cancels any pending reset or hide timer, even when the state is unchanged
        // (e.g. a trigger holding a recently reacted object at Normal).
        nextTick = 0;
        hideTick = 0;
        ChangeState(state);
    }

    private void ChangeState(InteractState state) {
        if (State == state) {
            return;
        }

        State = state;
        if (state == InteractState.Reactable) {
            ReactableTick = Environment.TickCount64;
        }
        Field.Broadcast(InteractObjectPacket.Update(this));
    }

    public override void Update(long tickCount) {
        if (Object is InteractBillBoardObject billboard && DateTime.Now.ToEpochSeconds() > billboard.ExpirationTime) {
            SetState(InteractState.Hidden);
            Field.RemoveInteract(Object);
            return;
        }

        if (hideTick != 0 && tickCount >= hideTick) {
            hideTick = 0;
            if (State == InteractState.Normal) {
                ChangeState(InteractState.Hidden); // the reset timer stays
            }
        }

        if (nextTick == 0 || tickCount < nextTick) {
            return;
        }

        // Checks if we should reset (resetTime > 0). An opened map treasure chest hides whatever its resetTime. An
        // object hidden after a use with uses left comes back the same way.
        if ((State == InteractState.Normal || State == InteractState.Hidden && reactLimit > 0 && Value.Time.Hide > 0)
            && MapChestRules.StateAfterWait(Chest, reactLimit, Value.Time.Reset) is { } next) {
            SetState(next);
        }

        nextTick = 0;
    }
}
