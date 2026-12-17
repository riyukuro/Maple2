using System.Collections.Immutable;
using System.Numerics;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Game.Manager.Field;

// The gates that close a passage (PassageGateRules): while a gate lives no npc walks through its wall, and a monster
// whose target stands beyond it hits the gate.
public partial class FieldManager {
    public readonly record struct PassageGate(FieldNpc Gate, PassageGateRules.Wall Wall);

    // Replaced whole on a change (a gate spawns or is removed, rare); read on the field's thread by every walk step.
    // Default (never set) reads as empty.
    private ImmutableArray<PassageGate> passageGates = ImmutableArray<PassageGate>.Empty;
    public ImmutableArray<PassageGate> PassageGates => passageGates.IsDefault ? ImmutableArray<PassageGate>.Empty : passageGates;

    private void AddPassageGate(FieldNpc npc) {
        NpcMetadata metadata = npc.Value.Metadata;
        NpcMetadataBasic basic = metadata.Basic;
        bool showsHpBar = basic.HasPropertyTag("big_hp_bar") || basic.HasPropertyTag("always_display_hp_bar");
        if (!PassageGateRules.IsCandidate(metadata.Model.Name, basic.Friendly, showsHpBar, !string.IsNullOrEmpty(metadata.AiPath))
            || Navigation.Collision is not { } collision) {
            return;
        }
        Vector3 body = metadata.Property.Collision?.Dimensions ?? Vector3.Zero;
        if (PassageGateRules.GateWall(collision, npc.Position, npc.Rotation.Z, MathF.Max(body.X, body.Y)) is not { } wall) {
            return;
        }
        ImmutableInterlocked.Update(ref passageGates, gates => (gates.IsDefault ? ImmutableArray<PassageGate>.Empty : gates).Add(new PassageGate(npc, wall)));
        logger.Debug("[PassageGate] npc {NpcId} object {ObjectId} closes the passage {A} to {B}", metadata.Id, npc.ObjectId, wall.A, wall.B);
    }

    private void RemovePassageGate(FieldNpc npc) {
        // Looked up first: most npcs removed in a gated field are not gates, and the update allocates.
        bool isGate = false;
        foreach (PassageGate gate in PassageGates) {
            if (gate.Gate == npc) {
                isGate = true;
                break;
            }
        }
        if (isGate) {
            ImmutableInterlocked.Update(ref passageGates, gates => gates.RemoveAll(gate => gate.Gate == npc));
        }
    }

    // Where the walk of <paramref name="walker"/> from <paramref name="from"/> to <paramref name="to"/> ends with the
    // living gates' walls in the way (PassageGateRules.Clip). A pet walks with its owner, whom no gate holds.
    public Vector3 HoldAtGates(FieldNpc walker, Vector3 from, Vector3 to) {
        ImmutableArray<PassageGate> gates = PassageGates;
        if (gates.IsEmpty || walker is FieldPet) {
            return to;
        }
        float fraction = 1;
        foreach (PassageGate gate in gates) {
            if (gate.Gate != walker && !gate.Gate.IsDead) {
                fraction = MathF.Min(fraction, PassageGateRules.Allowed(gate.Wall, from, to));
            }
        }
        return fraction >= 1 ? to : Vector3.Lerp(from, to, fraction);
    }

    // The living gate whose wall the straight way from <paramref name="from"/> to <paramref name="to"/> crosses first
    // (two gates close each Cusp lane in a line: the outer one is in the way), else null.
    public FieldNpc? GateInWay(Vector3 from, Vector3 to) {
        FieldNpc? nearest = null;
        float best = float.PositiveInfinity;
        foreach (PassageGate gate in PassageGates) {
            if (!gate.Gate.IsDead && PassageGateRules.CrossFraction(gate.Wall, from, to) is float t && t < best) {
                best = t;
                nearest = gate.Gate;
            }
        }
        return nearest;
    }
}
