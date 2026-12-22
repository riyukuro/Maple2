using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Model.Enum;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Manager;

/// <summary>
/// Manages animation sequences for actors in the game.
/// </summary>
public class AnimationManager {
    private IActor Actor { get; set; }
    public AnimationRecord? Current;
    private AnimationRecord? queued;

    public readonly AnimationMetadata? RigMetadata;
    public AnimationSequenceMetadata? PlayingSequence => Current?.Sequence;
    public short IdleSequenceId { get; init; }
    public float SequenceSpeed => Current?.Speed ?? 1.0f;

    private bool isHandlingKeyframe;
    // A key event played or cancelled a sequence: the rest of this update's keys belong to the old sequence and are
    // not sent. The client's skill state takes a key only from its actor's target animation (StateSkill::TextKeyEvent,
    // stateskill.cpp:783), so once a key event set the next motion the old sequence's later keys are dropped there;
    // the next motion starts with its own keys.
    private bool sequenceChanged;
    // The sequence has had no update yet: its keys at its start time come on that update. The client's sequence throws
    // its first update's keys including the start frame (NiControllerSequence::ThrowAllTextKeys: m_bNeedFirstTextKey,
    // set on every Activate, passes bIncludeFirst to ThrowTextKeysBetween, which takes [0, t] instead of (0, t]), so a
    // key at 0 s fires once each time the sequence starts: Alon 60000201's attack points at 0 s, move0 at 0 s.
    private bool firstUpdate = true;
    private bool IsPlayerAnimation => Actor is FieldPlayer;
    public float MoveSpeed { get; set; } = 1f;
    public float AttackSpeed { get; set; } = 1f;
    private float lastSequenceTime;
    private long lastTick;
    private long sequenceEndTick;
    private long sequenceLoopEndTick;

    private bool debugPrintAnimations;
    public bool DebugPrintAnimations {
        get { return debugPrintAnimations; }
        set {
            if (Actor is FieldPlayer) {
                debugPrintAnimations = value;
            }
        }
    }

    /// <summary>
    /// Initializes a new instance of the AnimationState class.
    /// </summary>
    /// <param name="actor">The actor this animation state belongs to</param>
    /// <param name="modelName">The model name to load animations for</param>
    public AnimationManager(IActor actor) {
        Actor = actor;

        RigMetadata = actor switch {
            FieldNpc fieldNpc => actor.Field.NpcMetadata.GetAnimation(fieldNpc.Value.Metadata.Model.Name),
            _ => null,
        };

        if (RigMetadata is null) {
            IdleSequenceId = 0;
            return;
        }

        string? actionName = actor is FieldNpc npc ? npc.Value.Metadata.Action.Actions.FirstOrDefault()?.Name : null;
        IdleSequenceId = FindIdleSequenceId(RigMetadata.Sequences, actionName);
    }

    /// <summary>
    /// The sequence an npc idles in: the one named for its first normal action, else the first one whose name
    /// holds that action, else Idle_A, else 0. Names are matched without case: some npc rows write the action
    /// in another case than the rig (npc 21420518 has "down_Idle_A", its rig 11000751_Dwarf1 "Down_Idle_A"),
    /// and some name one the rig does not have at all.
    /// </summary>
    public static short FindIdleSequenceId(IReadOnlyDictionary<string, AnimationSequenceMetadata> sequences, string? actionName) {
        if (!string.IsNullOrEmpty(actionName)) {
            foreach ((string name, AnimationSequenceMetadata sequence) in sequences) {
                if (name.Equals(actionName, StringComparison.OrdinalIgnoreCase)) {
                    return sequence.Id;
                }
            }
            foreach ((string name, AnimationSequenceMetadata sequence) in sequences) {
                if (name.Contains(actionName, StringComparison.OrdinalIgnoreCase)) {
                    return sequence.Id;
                }
            }
        }
        return sequences.TryGetValue("Idle_A", out AnimationSequenceMetadata? idle) ? idle.Id : (short) 0;
    }

    public AnimationManager(GameSession session) {
        Actor = session.Player;
        string model = session.Player.Value.Character.Gender == Gender.Male ? "male" : "female";
        RigMetadata = session.NpcMetadata.GetAnimation(model);

        if (RigMetadata is null) {
            throw new Exception("Failed to initialize AnimationState, could not find metadata for player model " + model);
        }
        IdleSequenceId = RigMetadata!.Sequences.FirstOrDefault(sequence => sequence.Key == "Idle_A").Value.Id;
    }

    public void ResetActor(IActor actor) {
        Actor = actor;
    }

    /// <summary>
    /// Resets the current animation sequence.
    /// </summary>
    private void ResetSequence() {
        // An npc's new sequence goes out with its next control block (NpcControlCadence).
        Current = null;
        lastSequenceTime = 0;
        lastTick = 0;
        firstUpdate = true;
    }

    /// <summary>
    /// Attempts to play an animation sequence with the specified name, speed, and type.
    /// </summary>
    /// <param name="name">The name of the animation sequence to play</param>
    /// <param name="speed">The speed at which to play the animation</param>
    /// <param name="type">The type of animation (Move, Skill, or Misc)</param>
    /// <param name="skill">Optional skill metadata associated with this animation</param>
    /// <param name="repeats">How many more times the sequence plays its loop (loopstart to loopend) before it goes on</param>
    /// <returns>True if the sequence was found and started (or queued), false otherwise</returns>
    public bool TryPlaySequence(string name, float speed, AnimationType type, SkillMetadata? skill = null, int repeats = 0) {
        // Can't play animations without metadata
        if (RigMetadata is null || !RigMetadata.Sequences.TryGetValue(name, out AnimationSequenceMetadata? sequence)) {
            DebugPrint($"Attempt to play nonexistent sequence '{name}' at x{speed} speed, previous: '{PlayingSequence?.Name ?? "none"}' x{SequenceSpeed}");
            ResetSequence();
            return false;
        }

        // If we're currently processing a keyframe event, queue this sequence for later
        if (isHandlingKeyframe) {
            queued = new AnimationRecord(sequence, speed, type, skill, repeats);
            sequenceChanged = true;
            return true;
        }

        // Play the sequence immediately
        PlaySequence(sequence, speed, type, skill, repeats);
        return true;
    }

    /// <summary>
    /// Attempts to play an animation sequence and returns the sequence metadata if successful.
    /// </summary>
    /// <param name="name">The name of the animation sequence to play</param>
    /// <param name="speed">The speed at which to play the animation</param>
    /// <param name="type">The type of animation (Move, Skill, or Misc)</param>
    /// <param name="sequence">When this method returns, contains the animation sequence metadata if found; otherwise, null</param>
    /// <param name="skill">Optional skill metadata associated with this animation</param>
    /// <param name="repeats">How many more times the sequence plays its loop (loopstart to loopend) before it goes on</param>
    /// <returns>True if the sequence was found and started (or queued), false otherwise</returns>
    public bool TryPlaySequence(string name, float speed, AnimationType type, out AnimationSequenceMetadata? sequence, SkillMetadata? skill = null, int repeats = 0) {
        // Try to play the sequence
        if (!TryPlaySequence(name, speed, type, skill, repeats)) {
            sequence = null;
            return false;
        }

        // Return the appropriate sequence metadata
        // If we're in a keyframe event, return the queued sequence metadata
        // Otherwise, return the currently playing sequence metadata
        sequence = queued?.Sequence ?? PlayingSequence;

        // Double-check that we have a valid sequence
        if (sequence == null) {
            DebugPrint($"Warning: Failed to get sequence metadata for '{name}' after successful TryPlaySequence");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Plays the specified animation sequence.
    /// </summary>
    /// <param name="sequenceMetadata">The animation sequence to play</param>
    /// <param name="speed">The speed at which to play the animation</param>
    /// <param name="type">The type of animation (Move, Skill, or Misc)</param>
    /// <param name="skill">Optional skill metadata associated with this animation</param>
    /// <param name="repeats">How many more times the sequence plays its loop</param>
    private void PlaySequence(AnimationSequenceMetadata sequenceMetadata, float speed, AnimationType type, SkillMetadata? skill = null, int repeats = 0) {
        // Log the sequence change
        DebugPrint($"Playing sequence '{sequenceMetadata.Name}' at x{speed} speed, previous: '{PlayingSequence?.Name ?? "none"}' x{SequenceSpeed}");

        // Reset current sequence state
        ResetSequence();

        // Set the new sequence properties
        Current = new AnimationRecord(sequenceMetadata, speed, type, skill, repeats);

        // Start tracking from current tick
        lastTick = Actor.Field.FieldTick;
    }

    /// <summary>
    /// Cancels the currently playing animation sequence.
    /// </summary>
    public void CancelSequence() {
        // Log the cancellation if a sequence is playing
        if (PlayingSequence is not null) {
            DebugPrint($"Canceled playing sequence: '{PlayingSequence.Name}' x{SequenceSpeed}");
        }

        // If we're processing a keyframe event, queue the reset for later
        if (isHandlingKeyframe) {
            queued = null;
            sequenceChanged = true;
            return;
        }

        // Reset the sequence state
        ResetSequence();
    }

    /// <summary>
    /// Updates the animation state based on the current tick count.
    /// </summary>
    /// <param name="tickCount">The current server tick count</param>
    public void Update(long tickCount) {
        // Skip update if no animation metadata is available
        if (RigMetadata is null) {
            return;
        }

        // Reset if no valid sequence is playing
        if (PlayingSequence?.Keys.Count == 0) {
            ResetSequence();
            return;
        }

        // Calculate the current sequence time
        float sequenceSpeedModifier = Current?.Type switch {
            AnimationType.Move => MoveSpeed,
            AnimationType.Skill => AttackSpeed,
            _ => 1,
        };

        long lastServerTick = lastTick == 0 ? tickCount : lastTick;
        float speed = SequenceSpeed * sequenceSpeedModifier / 1000;
        float delta = (float) (tickCount - lastServerTick) * speed;
        float sequenceTime = lastSequenceTime + delta;

        // The passes of a repeated loop that end in this update (AnimationRecord.RepeatsLeft): each one's keys up to its
        // loopend, then the time goes back to loopstart with what is left of the update. The end key waits for the last
        // pass (StateSkill::EndOfSequence does nothing while repeats are left); some sequences have it at loopend.
        while (Current is { RepeatsLeft: > 0 } repeated && sequenceTime >= repeated.Repeat.end) {
            foreach (AnimationKey key in repeated.Sequence!.Keys) {
                if (key.Name != "end" && KeyComes(key.Time, lastSequenceTime, repeated.Repeat.end, firstUpdate)) {
                    HitKeyframe(sequenceTime, key, speed);
                    if (sequenceChanged) {
                        EndKeyEvents();
                        return;
                    }
                }
            }
            firstUpdate = false;
            isHandlingKeyframe = false;
            repeated.RepeatsLeft--;
            sequenceTime -= repeated.Repeat.end - repeated.Repeat.start;
            lastSequenceTime = repeated.Repeat.start;
        }

        // Process keyframe events
        if (PlayingSequence != null && PlayingSequence.Keys.Count > 0) {
            foreach (AnimationKey key in PlayingSequence.Keys) {
                if (HasHitKeyframe(sequenceTime, key)) {
                    HitKeyframe(sequenceTime, key, speed);
                    if (sequenceChanged) {
                        break;
                    }
                }
            }
            firstUpdate = false;
        }
        if (sequenceChanged) {
            EndKeyEvents();
            return;
        }

        // Handle sequence looping
        if (Current != null && Current.IsLooping && Current.Loop.end != 0 && sequenceTime > Current.Loop.end) {
            if (!IsPlayerAnimation || tickCount <= sequenceLoopEndTick + Constant.ClientGraceTimeTick) {
                if (Current.LoopOnlyOnce) {
                    Current.IsLooping = false;
                    Current.LoopOnlyOnce = false;
                }

                sequenceTime -= Current.Loop.end - Current.Loop.start;
                lastSequenceTime = sequenceTime - Math.Max(delta, sequenceTime - Current.Loop.end + 0.001f);

                // Play all keyframe events from loopstart to current
                if (PlayingSequence?.Keys != null) {
                    foreach (AnimationKey key in PlayingSequence.Keys) {
                        if (HasHitKeyframe(sequenceTime, key)) {
                            HitKeyframe(sequenceTime, key, speed);
                            if (sequenceChanged) {
                                break;
                            }
                        }
                    }
                }
                if (sequenceChanged) {
                    EndKeyEvents();
                    return;
                }
            }
        }

        // Check for sequence end
        if (Current != null && Current.EndTime != 0 && sequenceTime > Current.EndTime) {
            if (!IsPlayerAnimation || tickCount <= sequenceEndTick) {
                ResetSequence();
            }
        }

        // Update timing state
        lastTick = tickCount;
        lastSequenceTime = sequenceTime;
        isHandlingKeyframe = false;

        // A play or a cancel that came after the key loops, while the update still handled its keys.
        if (sequenceChanged) {
            EndKeyEvents();
        }
    }

    // A key event played another sequence (or cancelled this one): start it now, or reset.
    private void EndKeyEvents() {
        isHandlingKeyframe = false;
        sequenceChanged = false;
        if (queued != null) {
            AnimationRecord next = queued;
            queued = null;
            PlaySequence(next.Sequence!, next.Speed, next.Type, next.Skill, next.RepeatsLeft);
        } else {
            ResetSequence();
        }
    }

    /// <summary>
    /// Sets whether the current sequence should loop.
    /// </summary>
    /// <param name="shouldLoop">Whether the sequence should loop</param>
    /// <param name="loopOnlyOnce">Whether the sequence should only loop once</param>
    public void SetLoopSequence(bool shouldLoop, bool loopOnlyOnce) {
        if (Current is null) {
            return;
        }

        Current.IsLooping = shouldLoop;
        Current.LoopOnlyOnce = loopOnlyOnce;
    }

    /// <summary>
    /// Determines if a keyframe has been hit in the current update.
    /// </summary>
    /// <param name="sequenceTime">The current sequence time</param>
    /// <param name="key">The keyframe to check</param>
    /// <returns>True if the keyframe has been hit, false otherwise</returns>
    private bool HasHitKeyframe(float sequenceTime, AnimationKey key) {
        // While it loops, a sequence plays up to its loopend. Without the brackets "??" took in all that follows, and a
        // looping sequence had no keys at all, not even the loopend that turns it back.
        bool keyBeforeLoop = (!Current?.IsLooping ?? true) || Current?.Loop.end == 0 || key.Time <= Current?.Loop.end + 0.001f;

        return keyBeforeLoop && KeyComes(key.Time, lastSequenceTime, sequenceTime, firstUpdate);
    }

    /// <summary>
    /// Whether a key at keyTime comes in an update from lastTime to time: keys after the last time up to this one, and
    /// on a sequence's first update also the key at the start time (a key at 0 s).
    /// </summary>
    public static bool KeyComes(float keyTime, float lastTime, float time, bool firstUpdate) {
        return (keyTime > lastTime || firstUpdate && keyTime == lastTime) && keyTime <= time;
    }

    /// <summary>
    /// Gets the normalized time within a segment defined by two keyframes.
    /// </summary>
    /// <param name="keyframe1">The name of the first keyframe</param>
    /// <param name="keyframe2">The name of the second keyframe</param>
    /// <returns>A value between 0 and 1 representing the position within the segment, or -1 if not in the segment</returns>
    public float GetSequenceSegmentTime(string keyframe1, string keyframe2) {
        if (PlayingSequence is null) {
            return -1;
        }

        float keyframe1Time = -1;
        float keyframe2Time = -1;

        foreach (AnimationKey key in PlayingSequence.Keys) {
            if (key.Name == keyframe1) {
                keyframe1Time = key.Time;
            }

            if (key.Name == keyframe2) {
                keyframe2Time = key.Time;
                break;
            }
        }

        // Segment doesn't exist or is malformed
        if (keyframe1Time == -1 || keyframe2Time == -1 || keyframe1Time > keyframe2Time) {
            return -1;
        }

        // Current time out of segment
        if (lastSequenceTime < keyframe1Time || lastSequenceTime >= keyframe2Time) {
            return -1;
        }

        if (keyframe1Time == keyframe2Time) {
            // Can only be in the segment, and at the end, or not in the segment
            return lastSequenceTime == keyframe1Time ? 1 : -1;
        }

        return (lastSequenceTime - keyframe1Time) / (keyframe2Time - keyframe1Time);
    }

    /// <summary>
    /// Processes a keyframe event.
    /// </summary>
    /// <param name="sequenceTime">The current sequence time</param>
    /// <param name="key">The keyframe that was hit</param>
    /// <param name="speed">The current animation speed</param>
    private void HitKeyframe(float sequenceTime, AnimationKey key, float speed) {
        isHandlingKeyframe = true;

        if (PlayingSequence != null) {
            DebugPrint($"Sequence '{PlayingSequence.Name}' keyframe event '{key.Name}'");
        }

        try {
            Actor.KeyframeEvent(key.Name);
        } catch {
            // The update ends here: with the flag left set, every later sequence was only queued.
            isHandlingKeyframe = false;
            throw;
        }

        if (Current == null) return;

        switch (key.Name) {
            case "loopstart":
                Current.Loop = new AnimationRecord.LoopData(key.Time, 0);
                break;
            case "loopend":
                Current.Loop = new AnimationRecord.LoopData(Current.Loop.start, key.Time);
                Current.LoopEndTick = Actor.Field.FieldTick + (long) ((key.Time - sequenceTime) / speed);
                sequenceLoopEndTick = Current.LoopEndTick;
                break;
            case "end":
                Current.EndTime = key.Time + Constant.ClientGraceTimeTick;
                Current.EndTick = Actor.Field.FieldTick + (long) ((key.Time - sequenceTime) / speed) + Constant.ClientGraceTimeTick;
                sequenceEndTick = Current.EndTick;
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// Prints a debug message if debug printing is enabled.
    /// </summary>
    /// <param name="message">The message to print</param>
    private void DebugPrint(string message) {
        if (debugPrintAnimations && Actor is FieldPlayer player) {
            player.Session.Send(NoticePacket.Message(message));
        }
    }

    /// <summary>
    /// Checks if an animation is currently playing.
    /// </summary>
    /// <returns>True if an animation is playing, false otherwise</returns>
    public bool IsAnimationPlaying() {
        return Current != null && PlayingSequence != null;
    }
}
