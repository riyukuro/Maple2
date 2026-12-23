using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Trigger;
using Maple2.Server.Game.Trigger.Helpers;
using Serilog;

namespace Maple2.Server.Game.Model;

public class FieldTrigger : FieldEntity<TriggerModel> {
    public readonly TriggerContext Context;
    private readonly Trigger.Helpers.Trigger trigger;

    private long nextTick;
    private TriggerState? state;
    private TriggerState? nextState;
    private int forceNext;
    private bool deadEndReleased;
    // This step entered a state.
    private bool entered;

    // This step entered the state that the step right before entered too: a state that goes straight back to itself.
    public bool Reentered { get; private set; }

    // The state whose actions run now (its onExit included), for the log; empty before the first one.
    public string StateName => state?.Name ?? string.Empty;

    public FieldTrigger(FieldManager field, int objectId, TriggerModel value) : base(field, objectId, value) {
        Context = new TriggerContext(this);
        if (field.TriggerCache.TryGet(field.Metadata.XBlock, Value.Name.ToLower(), out Trigger.Helpers.Trigger? cachedTrigger)) {
            trigger = cachedTrigger;
        } else {
            Log.Error("Trigger {TriggerName} not found in {MapXBlock}.", Value.Name, field.Metadata.XBlock);
            throw new ArgumentException($"Trigger {Value.Name} not found in {field.Metadata.XBlock}.");
        }

        nextState = new TriggerState(trigger, Context);
        nextTick = field.FieldTick;
    }

    // The script's first set_pvp_zone of one of the types, or null.
    public Trigger.Helpers.Trigger.SetPvpZone? PvpZoneAction(params int[] types) => trigger.PvpZoneAction(types);

    public List<TriggerState> GetStates(string[] names) {
        if (names.Length == 0) {
            throw new ArgumentException("At least one state name must be provided.");
        }

        // In the order of the names: set_state's randomize shuffles the names, and use_state with randomize="0" takes
        // them in that order (61000001_me_001 shuffles 51 states and uses 5). A name the script lacks is skipped.
        List<TriggerState> states = [];
        foreach (string name in names) {
            Trigger.Helpers.Trigger.State? triggerState = trigger.States.FirstOrDefault(state => state.Name == name);
            if (triggerState != null) {
                states.Add(new TriggerState(trigger, triggerState, Context));
            }
        }

        return states;
    }

    public TriggerState? GetState(string name) {
        Trigger.Helpers.Trigger.State? triggerState = trigger.States.FirstOrDefault(x => x.Name == name);
        return triggerState == null ? null : new TriggerState(trigger, triggerState, Context);
    }

    public List<string> GetStateNames() => trigger.States.Select(x => x.Name).ToList();

    public bool Skip() {
        if (Context.TryTakeSkip(out TriggerState? skip)) {
            nextState = skip;
            Field.Broadcast(CinematicPacket.StartSkip());
            return true;
        }

        return false;
    }

    // The field's triggers in one update: every state entered this tick runs its onEnter before any trigger tests
    // its conditions, so no condition depends on the dictionary's order. 02000300's mobspawn waits for monster_dead
    // of spawn point 1099 while main spawns 1099 in its first onEnter: tested first, mobspawn saw no monster of 1099
    // (all dead) and went to its end state before the boss stood.
    public static void UpdateAll(ICollection<FieldTrigger> triggers, long tickCount) {
        foreach (FieldTrigger trigger in triggers) trigger.UpdateEnter(tickCount);
        foreach (FieldTrigger trigger in triggers) trigger.UpdateTick();
    }

    // The field's triggers when the field is made: only their first onEnter. The first condition test comes from the
    // first field update, which runs only once a player is in the field. Tested at once, with nobody in it, a first
    // state that asks whether a player is in a box took its "nobody" branch: 52000091_Trigger routes a player of
    // quest 50100570 to the scene with Orde, but its first state saw nobody in box 9001 and took the negate branch to
    // states with no way back, so Orde never came. Every first onEnter still runs before any condition (UpdateAll).
    public static void EnterAll(ICollection<FieldTrigger> triggers, long tickCount) {
        foreach (FieldTrigger trigger in triggers) trigger.UpdateEnter(tickCount);
    }

    public override void Update(long tickCount) {
        UpdateEnter(tickCount);
        UpdateTick();
    }

    private bool tickDue;

    private void UpdateEnter(long tickCount) {
        tickDue = false;
        Context.Events.InvokeAll();

        if (tickCount < nextTick) {
            return;
        }

        // A step late by less than a step is made up for, so the rate holds. The time the field stood still (no update runs
        // without a player) is not: it would run as one step per update until the whole pause is caught up.
        nextTick += Constant.NextStateTriggerDefaultTick;
        if (nextTick <= tickCount) {
            nextTick = tickCount + Constant.NextStateTriggerDefaultTick;
        }

        bool enteredBefore = entered;
        entered = nextState != null;
        Reentered = false;
        if (nextState != null) {
            Context.DebugLog("[OnExit] {State}", state?.Name ?? "null");
            state?.OnExit();
            Reentered = enteredBefore && state?.Name == nextState.Name;
            state = nextState;
            deadEndReleased = false;
            Context.StartTick = Field.FieldTick;
            Context.DebugLog("[OnEnter] {State}", state.Name);
            nextState = state.OnEnter();

            // If OnEnter transitions to nextState, we skip OnTick.
            if (nextState != null) {
                return;
            }
        }

        tickDue = true;
    }

    private void UpdateTick() {
        if (!tickDue) {
            return;
        }
        tickDue = false;

        if (Interlocked.Exchange(ref forceNext, 0) != 0 && state != null) {
            nextState = state.ForceNext();
            if (nextState != null) {
                return;
            }
        }

        nextState = state?.OnTick();

        // A state that waits for the skip key (set_skip with a state, KR 51000001's intro) is not a dead end.
        if (state is { DeadEnd: true } && !deadEndReleased && Field.FieldTick - Context.StartTick >= TriggerContext.DeadEndReleaseTick
            && !Context.TryGetSkip(out _)) {
            deadEndReleased = true;
            Context.ReleaseDeadEnd(state.Name, Context.StartTick);
        }
    }

    // Trigger 0x04 (the GM "Next Trigger" key): the next update on the field thread moves this trigger on
    // (TriggerState.ForceNext). Set from the session thread, so only a flag is written here.
    public void RequestNext() {
        Interlocked.Exchange(ref forceNext, 1);
    }

    /// <summary>
    /// Should only be used for debugging
    /// </summary>
    public bool SetNextState(string next) {
        TriggerState? stateClass = GetState(next);
        if (stateClass == null) {
            return false;
        }

        nextState = stateClass;
        return nextState != null;
    }
}
