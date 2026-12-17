using System.Numerics;
using Maple2.Model.Game.Field;

namespace Maple2.Model.Validators;

// A gate that closes a passage between two walls (the Cusp of Life gates 24000208-24000215: a friendly Dummy npc with a
// health bar that stands in a corridor between two pillars). While it lives no npc walks through it: the monsters stop
// at it and hit it, the battle npcs behind it wait. In the retail dungeon no monster or battle npc passes a gate line
// while that gate has health; once the gate's health is 0 they walk on. The npcs' walk is the
// server's (the client draws the positions it is sent), and the gate is an npc, not a map solid, so the server makes
// the wall itself. Chosen here: the wall runs from the gate across the passage, along the gate's side axis, to the
// solids on both sides; a guarded object in the open (a core, an engine), with no solid on both sides within reach,
// makes no wall.
public static class PassageGateRules {
    // How far from the gate to each side a solid is looked for: the Cusp corridors are 750 wide.
    public const float MaxHalfWidth = 600f;
    // How deep the wall reaches into the side solids, so a body at the corner does not slip past.
    public const float EndOverlap = 30f;
    // How far short of the wall a walking npc stops (its body).
    public const float StandOff = 50f;
    // The height window of the wall from the gate's floor: npcs on the corridor floor meet it, the floors above and
    // below do not.
    public const float Below = 200f;
    public const float Above = 400f;

    private const float CastStep = 70f;
    private const float CastBody = 140f;
    private const float CastRadius = 1f;
    private const float GroundUp = 150f;
    private const float GroundDown = 450f;
    private static readonly float[] Depths = [0, -75, 75, -150, 150];

    public readonly record struct Wall(Vector2 A, Vector2 B, float Bottom, float Top) {
        public float Length => Vector2.Distance(A, B);
    }

    // A gate: a friendly npc of the Dummy model (nothing drawn but the map's gate object) whose bar shows (an object to
    // guard, NpcTargetRules.IsScriptMarker) and that has no AI: it stands and is hit. A guarded machine with an AI (the
    // Aetherine Spectrometer 25100307, Standby_Forever) is not a gate.
    public static bool IsCandidate(string model, int friendly, bool showsHpBar, bool hasAi) =>
        friendly > 0 && model == "Dummy" && showsHpBar && !hasAi;

    // The wall of a gate at <paramref name="position"/> turned by <paramref name="rotationZ"/> degrees: the narrowest
    // passage measured across its side axis (cos, sin of the turn; the Cusp gates of turn 180 close a corridor along y,
    // of turn 270 one along x) or across the other axis, whichever is narrower. Null when no solid is found on both
    // sides within MaxHalfWidth on either axis.
    public static Wall? FindWall(FieldCollision collision, Vector3 position, float rotationZ) {
        if (collision.IsEmpty) {
            return null;
        }
        float floor = collision.GroundAt(position.X, position.Y, position.Z, GroundUp, GroundDown) ?? position.Z;
        var from = position with { Z = floor };
        float radians = rotationZ * MathF.PI / 180f;
        var side = new Vector2(MathF.Round(MathF.Cos(radians), 4), MathF.Round(MathF.Sin(radians), 4));
        Wall? best = null;
        foreach (Vector2 axis in (ReadOnlySpan<Vector2>) [side, new Vector2(-side.Y, side.X)]) {
            if (axis.LengthSquared() < 1e-6f) {
                continue;
            }
            Vector2 unit = Vector2.Normalize(axis);
            var facing = new Vector3(-unit.Y, unit.X, 0);
            // The side solids may stand a little in front of or behind the gate (the inner Cusp gates stand on top of
            // a ramp, their pillars 75 behind, where the retail monsters stop): the passage is measured across a band
            // of the gate's depth and the wall stands where it is narrowest.
            foreach (float depth in Depths) {
                Vector3 cast = from + depth * facing;
                if (Reach(collision, cast, unit) is not float right || Reach(collision, cast, -unit) is not float left) {
                    continue;
                }
                var center = new Vector2(cast.X, cast.Y);
                var wall = new Wall(center - (left + EndOverlap) * unit, center + (right + EndOverlap) * unit, floor - Below, floor + Above);
                if (best is null || wall.Length < best.Value.Length) {
                    best = wall;
                }
            }
        }
        return best;
    }

    // The wall of a gate whose body (its collision box, the wider side) is <paramref name="bodyWidth"/> wide: FindWall,
    // when the passage (the wall without its EndOverlap at each end) is wider than the body. A guarded object wider
    // than the narrow way beside it (the Sky Fortress in Crisis bridge pillar 29000402, 550 wide by a 148 wide bridge
    // neck its monsters walk through to reach it) is what the way leads to, not a gate standing in it.
    public static Wall? GateWall(FieldCollision collision, Vector3 position, float rotationZ, float bodyWidth) =>
        FindWall(collision, position, rotationZ) is { } wall && wall.Length - 2 * EndOverlap > bodyWidth ? wall : null;

    private static float? Reach(FieldCollision collision, Vector3 from, Vector2 direction) {
        Vector3 to = from + new Vector3(direction * MaxHalfWidth, 0);
        return collision.Blocked(from, to, CastRadius, CastBody, CastStep, out float fraction) ? fraction * MaxHalfWidth : null;
    }

    // Where a walk from <paramref name="from"/> to <paramref name="to"/> ends with the walls in the way: short of the
    // first wall it comes to by StandOff, or at its start when it is already that close and walks on towards the wall.
    // A walk away from a wall, along it, or past its ends is not held.
    public static Vector3 Clip(Vector3 from, Vector3 to, IEnumerable<Wall> walls) {
        float fraction = 1;
        foreach (Wall wall in walls) {
            fraction = MathF.Min(fraction, Allowed(wall, from, to));
        }
        return fraction >= 1 ? to : Vector3.Lerp(from, to, fraction);
    }

    // Whether the straight line from <paramref name="from"/> to <paramref name="to"/> crosses the wall (a monster
    // whose target stands behind a gate hits the gate).
    public static bool Crosses(Wall wall, Vector3 from, Vector3 to) => CrossFraction(wall, from, to).HasValue;

    // Where along the straight line from <paramref name="from"/> to <paramref name="to"/> (0 at from, 1 at to) it
    // crosses the wall, else null: of two gates in a line the nearer one is crossed first.
    public static float? CrossFraction(Wall wall, Vector3 from, Vector3 to) {
        if (!InHeight(wall, from) && !InHeight(wall, to)) {
            return null;
        }
        (float d0, float d1) = (Side(wall, from), Side(wall, to));
        if (d0 * d1 > 0 || d0 == d1) {
            return null;
        }
        float t = d0 / (d0 - d1);
        return WithinEnds(wall, Vector2.Lerp(new Vector2(from.X, from.Y), new Vector2(to.X, to.Y), t), 0) ? t : null;
    }

    // The fraction of the walk from <paramref name="from"/> to <paramref name="to"/> one wall allows (1: it does not
    // hold the walk).
    public static float Allowed(Wall wall, Vector3 from, Vector3 to) {
        if (!InHeight(wall, from)) {
            return 1;
        }
        float d0 = Side(wall, from), d1 = Side(wall, to);
        float a0 = MathF.Abs(d0);
        bool crosses = d0 * d1 < 0;
        bool comesClose = MathF.Abs(d1) < StandOff && MathF.Abs(d1) < a0;
        if (!crosses && !comesClose) {
            return 1;
        }
        // The point of the line where the walk meets the wall (or comes nearest to it) must lie between its ends.
        float meet = d0 == d1 ? 0 : Math.Clamp(d0 / (d0 - d1), 0, 1);
        var at = Vector2.Lerp(new Vector2(from.X, from.Y), new Vector2(to.X, to.Y), meet);
        if (!WithinEnds(wall, at, StandOff)) {
            return 1;
        }
        float approach = a0 - (crosses ? -MathF.Abs(d1) : MathF.Abs(d1)); // how much nearer to the wall line the walk takes it
        if (approach <= 0) {
            return 1;
        }
        return Math.Clamp((a0 - StandOff) / approach, 0, 1);
    }

    private static bool InHeight(Wall wall, Vector3 point) => point.Z >= wall.Bottom && point.Z <= wall.Top;

    // The signed distance from the wall's line.
    private static float Side(Wall wall, Vector3 point) {
        Vector2 along = wall.B - wall.A;
        float length = along.Length();
        Vector2 rel = new Vector2(point.X, point.Y) - wall.A;
        return (along.X * rel.Y - along.Y * rel.X) / length;
    }

    private static bool WithinEnds(Wall wall, Vector2 point, float margin) {
        Vector2 along = wall.B - wall.A;
        float length = along.Length();
        float t = Vector2.Dot(point - wall.A, along) / length;
        return t >= -margin && t <= length + margin;
    }
}
