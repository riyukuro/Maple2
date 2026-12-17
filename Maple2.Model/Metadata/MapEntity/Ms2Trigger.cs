using System.Numerics;

namespace Maple2.Model.Metadata;

public abstract record Ms2Trigger(int TriggerId, bool Visible) : MapBlock;

public record Ms2TriggerActor(
    string InitialSequence,
    int TriggerId,
    bool Visible)
: Ms2Trigger(TriggerId, Visible);

// Enabled is the agent's state before a trigger sets it; Position is the base of its tool cube (null in data taken
// before agents kept their place), Scale its placement scale.
public record Ms2TriggerAgent(
    int TriggerId,
    bool Visible,
    bool Enabled = false,
    Vector3? Position = null,
    float Scale = 1f)
: Ms2Trigger(TriggerId, Visible);

// Rotation is the box's placement rotation; the client turns the box about Z only (TriggerObject::Contains).
public record Ms2TriggerBox(
    Vector3 Position,
    Vector3 Dimensions,
    int TriggerId,
    bool Visible,
    Vector3 Rotation = default)
: Ms2Trigger(TriggerId, Visible);

public record Ms2TriggerCamera(
    int TriggerId,
    bool Visible)
: Ms2Trigger(TriggerId, Visible);

// Weapon: set when the cube is also an object weapon cube (MapProperties.IsObjectWeapon) that a player can pick up.
public record Ms2TriggerCube(
    int TriggerId,
    bool Visible,
    ObjectWeapon? Weapon = null)
: Ms2Trigger(TriggerId, Visible);

public record Ms2TriggerEffect(
    int TriggerId,
    bool Visible)
: Ms2Trigger(TriggerId, Visible);

public record Ms2TriggerLadder(
    int TriggerId,
    bool Visible)
: Ms2Trigger(TriggerId, Visible);

public record Ms2TriggerMesh(
    float Scale,
    int TriggerId,
    bool Visible,
    bool MinimapInvisible)
: Ms2Trigger(TriggerId, Visible);

public record Ms2TriggerPortal(
    int TriggerId,
    bool Visible)
: Ms2Trigger(TriggerId, Visible);

public record Ms2TriggerRope(
    int TriggerId,
    bool Visible)
: Ms2Trigger(TriggerId, Visible);

public record Ms2TriggerSkill(
    int SkillId,
    short Level,
    Vector3 Position,
    Vector3 Rotation,
    int TriggerId,
    bool Visible,
    int Count,
    int Interval = 0)
: Ms2Trigger(TriggerId, Visible);

public record Ms2TriggerSound(
    int TriggerId,
    bool Visible)
: Ms2Trigger(TriggerId, Visible);
