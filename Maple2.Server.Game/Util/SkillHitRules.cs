using System.Globalization;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Tools.Collision;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Game.Util;

// Bounds on the attack packets of a player's cast. The client names the cast, the attack point and the positions;
// the server takes them only inside what KMS2 clients send. Every number here is chosen here.
public static class SkillHitRules {
    // A cast position further than this from the player's own position is not taken. KMS2 casts lie within 507 of
    // the position the client synced in the second before (median 0.9, 99 in 100 within 191).
    public const float CastReach = 600f;
    // The player's position counts as known for this long after a sync; a client that stands still sends none.
    public const long FreshSyncMs = 1000;
    // KMS2 attack point packets carry the cast's own position.
    public const float PointSlack = 1f;
    // KMS2 impact positions lie within 730 of the cast and within 3.0 times the attack's range distance
    // (99 in 100 within 450 and 2.3 times).
    public const float ImpactFactor = 3f;
    public const float ImpactExtra = 750f;
    // KMS2 attack point packets declare 0, 1, 3, 4, 10 or 20 attacks, and never more than the attack's target count;
    // an attack whose arrow needs no target (NonTarget 1) declares one with a target count of 0.
    public const int MaxPointAttacks = 20;
    // A held skill sends its attack point again each time its motion's loop comes round: every
    // (loopend - loopstart) / speed, with the speed of SkillCastRules.MotionSpeed. In KMS2 the iterations of
    // a 500 to 600 ms loop arrive 0.91 to 1.02 times that apart; those of a 250 ms loop arrive 270 ms apart in the
    // middle, single ones 51 to 579 ms apart (a burst after a late one).
    // Chosen here: the share of the loop time and the time under it that an iteration may come early.
    public const float HeldIntervalShare = 0.9f;
    public const long HeldIntervalSlackMs = 20;
    // Chosen here: an iteration may arrive this long before its time. The times are counted on from the first
    // iteration, one interval each, so a hold as a whole is not faster than its loop, and iterations that arrive
    // together after a late one (a stall of the link or of the field) are still on time. An iteration that comes
    // sooner still (the first one was held up, the next ones not) draws the rest from the session's LagBudget, and
    // the times after it come sooner by what was drawn.
    public const long HeldArrivalAllowanceMs = 500;
    // KMS2 sends the last attack packet of a cast at most 3.55 s after the cast (99 in 100 within 0.82 s). A skill
    // that continues while held counts from its last taken attack point packet instead (SkillHitBudget).
    public const long HitWindowMs = 5000;

    // A point that is not finite (NaN or infinity) is always too far: every distance with it compares false, so before it
    // passed every check of this class. The client writes only finite world positions (stateskill.cpp:1376, :2110,
    // magicdata.cpp:1163, :1851-1853, :1961-1963).
    public static bool CastTooFar(Vector3 cast, Vector3 player, long sinceSyncMs) {
        return !Finite(cast) || sinceSyncMs <= FreshSyncMs && Vector3.Distance(cast, player) > CastReach;
    }

    public static bool PointMoved(Vector3 point, Vector3 cast) => !Finite(point) || !Finite(cast) || Vector3.Distance(point, cast) > PointSlack;

    // Whether an attack point packet's position is neither the cast's nor, once a held skill's motion went round (loops),
    // the player's own: a held skill that moves the player (GMS2 10100291, a rush with the shield) sends its later points
    // from where the player is by then, up to 13 from the last synced position in the recorded packets.
    public static bool PointElsewhere(Vector3 point, Vector3 cast, Vector3 player, bool held, int loops) =>
        PointMoved(point, cast) && !(held && loops > 0 && Finite(point) && Vector3.Distance(point, player) <= TargetMargin);

    public static float ImpactReach(float rangeDistance) {
        float distance = MathF.Max(0f, rangeDistance);
        return MathF.Max(ImpactFactor * distance, distance + ImpactExtra);
    }

    public static bool ImpactTooFar(Vector3 impact, Vector3 cast, float rangeDistance) {
        return !Finite(impact) || !Finite(cast) || Vector3.Distance(impact, cast) > ImpactReach(rangeDistance);
    }

    // Whether a target packet's impact position drops the packet: past ImpactReach from the cast, except for an arrow
    // whose paths have a distance or a fixed fire point: its impact is the step's last point, held by its paths'
    // reach instead (ReachTooFar, which follows a fixed start and a boomerang coming back to its owner).
    public static bool ImpactRefused(Vector3 impact, Vector3 cast, Vector3 owner, SkillMetadataAttack attack, IReadOnlyList<MagicPath>? paths) {
        if (!ImpactTooFar(impact, cast, attack.Range.Distance)) {
            return false;
        }
        if (attack.AttackMethodType != 1 || paths is not { Count: > 0 }
            || !paths.Any(path => path.FireFixed != Vector3.Zero || path.Distance > 0 || path.NonTargetMoveDistance > 0)) {
            return true;
        }
        return ReachTooFar(impact, cast, attack.Arrow, paths, owner);
    }

    public static bool TooLate(long tick, long windowTick) => tick - windowTick > HitWindowMs;

    // How long after its hit window (the cast, or a held skill's last attack point packet) a cast's magic may still
    // meet something and the client still names the cast (a Breakable tag): the hit window, the longest flight of the
    // cast's magic paths (CastFlightMs), then MagicLagAllowanceMs for the magic's packet to come.
    public static long CastKeepMs(SkillMetadata skill, IReadOnlyDictionary<long, IReadOnlyList<MagicPath>>? paths) =>
        HitWindowMs + CastFlightMs(skill, paths) + MagicLagAllowanceMs;

    // Chosen here: a magic's target or region path packet may come this much later than its flight (the link's lag on
    // that packet past the attack point's), as long as the session's LagBudget holds.
    public const long MagicLagAllowanceMs = LagBudget.CapacityMs;

    // The longest flight of a cast's magic paths. A path's flight is its delay, spawn, trace and destroy times and the
    // longer of its lifeTime and its move (distance or nonTargetMoveDistance over velocity) with the hold at the move's
    // end, both ways for a boomerang. An arrow with a bounce count links up to that many more magics under the same
    // cast id (StateSkill::FUN_1417f3e80, stateskill.cpp:2774-2784), each started when the one before it ends
    // (magicdata.cpp:1140-1148), so its flight is (1 + bounce count) flights. Chosen here: generous (every part added,
    // the bounces counted whatever the bounce type), at most MaxCastFlightMs.
    public const long MaxCastFlightMs = 60_000;

    public static long CastFlightMs(SkillMetadata skill, IReadOnlyDictionary<long, IReadOnlyList<MagicPath>>? paths) {
        float flightMs = 0;
        foreach (SkillMetadataMotion motion in skill.Data.Motions) {
            foreach (SkillMetadataAttack attack in motion.Attacks) {
                int ways = (attack.Arrow?.BounceType == BounceType.Boomerang ? 2 : 1) * (1 + Math.Max(0, attack.Arrow?.BounceCount ?? 0));
                foreach (long id in new[] { attack.MagicPathId, attack.CubeMagicPathId }) {
                    if (id == 0 || paths == null || !paths.TryGetValue(id, out IReadOnlyList<MagicPath>? moves)) {
                        continue;
                    }
                    foreach (MagicPath path in moves) {
                        flightMs = MathF.Max(flightMs, ways * PathFlightMs(path));
                    }
                }
            }
        }
        // A magicControl cast's magics stand at its guide for the guide's duration (MagicControlRules.HoldMs), however
        // short their paths' own flight.
        if (skill.Property.MagicControl is { } control) {
            flightMs = MathF.Max(flightMs, MagicControlRules.HoldMs(control));
        }
        return (long) MathF.Min(MaxCastFlightMs, MathF.Ceiling(flightMs));
    }

    private static float PathFlightMs(MagicPath path) {
        float moveMs = path.Velocity > 0 ? MathF.Max(path.Distance, path.NonTargetMoveDistance) / path.Velocity * 1000 : 0;
        float extraMs = MathF.Max(0, path.DelayTime) + MathF.Max(0, path.SpawnTime) + MathF.Max(0, path.DestroyTime)
                        + MathF.Max(0, path.TraceTargetDuration);
        float flight = extraMs * 1000 + MathF.Max(path.LifeTime * 1000, moveMs + Math.Max(0, path.MoveEndHoldDuration));
        return float.IsFinite(flight) ? MathF.Max(0, flight) : MaxCastFlightMs;
    }

    // How the client writes the hits of an attack's target packets (CMagic, magicdata.cpp:2063): an attack with
    // AttackMethodType 1 flies as an arrow (FUN_141465b30), any other is a region (FUN_141464d00). paths: the
    // attack's magic path moves, which hold the arrow's piercing.
    public static SkillHitShape Shape(SkillMetadataAttack attack, IReadOnlyList<MagicPath>? paths) {
        SkillMetadataArrow arrow = attack.Arrow;
        if (attack.AttackMethodType != 1) {
            // A region hits at most TargetCount objects (FUN_141769410), each once; without nonTarget 1
            // (SkillArrow::IsNonTargetOne) only the attack's own target, and an object a point group already hit
            // this cast is left out (CSkillRecord::HasTarget).
            return new SkillHitShape(false, arrow.NonTarget != SkillTargetType.Owner, Math.Max(0, attack.TargetCount), false, false, attack.PointGroup);
        }
        // An arrow hits at most max(1, bounceCount) objects, sending the number it hit before with each one; with
        // nonTarget 0 only the attack's own target. Bounce types 3 and 4 pierce: with a piercing interval the arrow
        // forgets what it pierced each interval and may hit it again (FUN_141466da0); without one at most
        // piercingAttackMaxTargetCount (when set). Bounce type 4 comes back once at its move's end and counts from
        // 0 again (FUN_141460700). Chosen here: the most lenient of the path's moves.
        int max = Math.Max(1, arrow.BounceCount);
        bool pierces = arrow.BounceType is BounceType.Pierce or BounceType.Boomerang;
        bool repierce = false;
        int repierceMs = 0;
        if (pierces && paths is { Count: > 0 }) {
            // One indexed pass over the paths (a foreach over the interface boxes its enumerator): this runs for every
            // target packet.
            int minInterval = int.MaxValue;
            bool allMaxCount = true;
            int maxTargetCount = 0;
            for (int i = 0; i < paths.Count; i++) {
                MagicPath path = paths[i];
                if (path.PiercingAttackInterval != 0) {
                    repierce = true;
                    if (path.PiercingAttackInterval > 0 && path.PiercingAttackInterval < minInterval) {
                        minInterval = path.PiercingAttackInterval;
                    }
                }
                if (path.PiercingAttackMaxTargetCount == 0) {
                    allMaxCount = false;
                } else if (path.PiercingAttackMaxTargetCount > maxTargetCount) {
                    maxTargetCount = path.PiercingAttackMaxTargetCount;
                }
            }
            repierceMs = minInterval == int.MaxValue ? 0 : minInterval;
            if (!repierce && allMaxCount) {
                max = Math.Min(max, maxTargetCount);
            }
        }
        return new SkillHitShape(true, arrow.NonTarget == SkillTargetType.None, max, arrow.BounceType == BounceType.Boomerang, repierce, 0, repierceMs);
    }

    // How many times an attack's arrow sends its packets: a boomerang forgets what it hit at its move's end and
    // sends them again on the way back (FUN_141460700); an arrow with a piercing interval forgets what it pierced
    // each interval (FUN_141466da0), so once more per interval of its flight: the longest of its paths' lifeTime and
    // its move (distance or nonTargetMoveDistance over velocity) with the hold at the move's end, both ways for a boomerang (the hit window when neither is set). Chosen here: at most
    // MaxTargetRounds.
    public const int MaxTargetRounds = 100;

    // holdMs: how long the magics stay up whatever their paths' flight, a magicControl cast's guide time
    // (MagicControlRules.HoldMs); 0 for any other cast.
    public static int TargetRounds(SkillMetadataAttack attack, IReadOnlyList<MagicPath>? paths, float holdMs = 0) {
        if (attack.AttackMethodType != 1) {
            return 1;
        }
        int ways = attack.Arrow.BounceType == BounceType.Boomerang ? 2 : 1;
        if (attack.Arrow.BounceType is not (BounceType.Pierce or BounceType.Boomerang) || paths is not { Count: > 0 }) {
            return ways;
        }
        int interval = int.MaxValue;
        float flightMs = 0;
        foreach (MagicPath path in paths) {
            if (path.PiercingAttackInterval > 0) {
                interval = Math.Min(interval, path.PiercingAttackInterval);
            }
            float moveMs = path.Velocity > 0 ? MathF.Max(path.Distance, path.NonTargetMoveDistance) / path.Velocity * 1000 : 0;
            flightMs = MathF.Max(flightMs, MathF.Max(path.LifeTime * 1000, moveMs + Math.Max(0, path.MoveEndHoldDuration)));
        }
        if (interval == int.MaxValue) {
            return ways;
        }
        flightMs = MathF.Max(flightMs, holdMs);
        if (flightMs <= 0) {
            flightMs = HitWindowMs;
        }
        return (int) Math.Min(MaxTargetRounds, ways + MathF.Ceiling(ways * flightMs / interval));
    }

    // How many region path packets (Skill 1 2) an arrow sends: one when it ends (CMagic::FUN_14145f570, a boomerang
    // only at the end of its way back) and, with a piercing interval, one per interval of its flight both ways
    // (FUN_141466da0 sends at each multiple of the interval after its start, magicdata.cpp:2384: at most
    // floor(F/I); bounce types 3 and 4 only, :1880). Fewer than TargetRounds for a boomerang without an interval
    // (its target packets come again on the way back, its region path does not).
    public static int RegionPathRounds(SkillMetadataAttack attack, IReadOnlyList<MagicPath>? paths) {
        int rounds = TargetRounds(attack, paths);
        if (attack.AttackMethodType != 1 || attack.Arrow.BounceType is not (BounceType.Pierce or BounceType.Boomerang)
            || paths is not { Count: > 0 } || !paths.Any(path => path.PiercingAttackInterval > 0)) {
            return 1;
        }
        // TargetRounds is ways + ceil(ways * F / I); the end send replaces the ways.
        int ways = attack.Arrow.BounceType == BounceType.Boomerang ? 2 : 1;
        return Math.Max(1, rounds - ways + 1);
    }

    // The hit count past which a piercing arrow sends no interval region path (CMagic::FUN_141465b30 returns before
    // FUN_141466da0 once the different objects it hit, m_map1D8, reach max(1, m_n110), the bounce count;
    // magicdata.cpp:1877-1884). 0 when there is no such cap: a boomerang clears the map on its way back
    // (FUN_141460700) and resumes, which the server only sees from later hits.
    public static int RegionPathHitCap(SkillMetadataAttack attack) {
        return attack.AttackMethodType == 1 && attack.Arrow.BounceType == BounceType.Pierce ? Math.Max(1, attack.Arrow.BounceCount) : 0;
    }

    // How far outside the client's own shape a target packet's object may stand and its points may lie (chosen here):
    // the server's player position is the client's detect point within 2 in KMS2 (the client syncs before it sends),
    // so most of it is the objects' movement between the client's frame and the server's.
    public const float TargetMargin = 150f;
    // A region's packet carries the owner's facing when it hit. In KMS2 it lies within 79 degrees of the player's
    // last synced facing (9947 packets), and a cast that turns (10200232, 10400041) strays up to 179 from the
    // cast's rotation. Chosen here: within this of either.
    public const float FacingMargin = 90f;
    // An arrow's packet carries the step it hit on: its last and its current point. KMS2 steps are at most 139 long
    // and 0.1 s of the path's velocity, but the client cuts a step (the time since its last frame) only at the flight
    // time left (magicdata.cpp:976-984; a homing path's is its target's distance, :1490), so a frame hitch makes one
    // as long as the hitch, up to the rest of the flight. The hitch passes on the server's clock too, so the arrow's whole
    // way is held to the time since its attack point came and this long more (chosen here; ArrowLimit). The time a packet
    // was held up by the link is known from the silence before it (SendGap) or drawn from the session's ArrowLag.
    public const long StepArrivalAllowanceMs = 150;
    // An arrow an invincible target turns away flies this much faster (CMagic::FUN_141465b30).
    public const float DeflectedSpeed = 1.2f;
    // A curved path takes the time of the straight line to its end (m_fTotalTime), so its speed is over the velocity on
    // the way. Chosen here.
    public const float CurvedSpeed = 2f;

    // Whether one of the paths bends at control points.
    public static bool Curved(IReadOnlyList<MagicPath>? paths) {
        for (int i = 0; i < paths?.Count; i++) {
            if (paths[i].ControlValue0 != Vector3.Zero || paths[i].ControlValue1 != Vector3.Zero) {
                return true;
            }
        }
        return false;
    }

    // The fastest an arrow of these paths flies, 0 when no path moves.
    public static float ArrowSpeed(IReadOnlyList<MagicPath>? paths) => Velocity(paths) * (Curved(paths) ? CurvedSpeed : DeflectedSpeed);

    // How much longer an arrow's way may be than its speed and time tell: the offset it is fired from, and what a curve
    // goes out of the way of the straight line. The client puts the control point at y times the straight distance along it
    // and x and z beside it (CMagic::FUN_14145d9d0, magicdata.cpp:731), so the way is at most the straight one and twice that
    // offset, and flies it in the straight line's time; a Catmull-Rom path reaches the control point at controlRate of that
    // time (:966). A boomerang draws its curve anew for the way back (:1380).
    public static float ArrowSlack(IReadOnlyList<MagicPath>? paths, bool returns) {
        float offset = 0, curve = 0;
        for (int i = 0; i < paths?.Count; i++) {
            MagicPath path = paths[i];
            offset = MathF.Max(offset, path.FireOffset.Length());
            Vector3 control = Vector3.Max(Vector3.Abs(path.ControlValue0), Vector3.Abs(path.ControlValue1));
            if (control == Vector3.Zero) {
                continue;
            }
            float along = 2 * MathF.Max(0, control.Y - 1);
            if (path.CatmullRom) {
                along = MathF.Max(along, control.Y - CurvedSpeed * path.ControlRate);
            }
            curve = MathF.Max(curve, 2 * new Vector2(control.X, control.Z).Length() + MathF.Max(0, along) * path.Distance);
        }
        return offset + (returns ? 2 : 1) * curve;
    }

    // Whether a path starts at a fixed place of the map and not at its owner (magicdata.cpp:1411).
    public static bool FiresFixed(IReadOnlyList<MagicPath>? paths) {
        for (int i = 0; i < paths?.Count; i++) {
            if (paths[i].FireFixed != Vector3.Zero) {
                return true;
            }
        }
        return false;
    }

    // How far the point lies from the line between two others.
    public static float DistanceToLine(Vector3 point, Vector3 from, Vector3 to) {
        Vector3 way = to - from;
        float length = way.LengthSquared();
        return Vector3.Distance(point, length > 0 ? from + way * Math.Clamp(Vector3.Dot(point - from, way) / length, 0, 1) : from);
    }

    // How far an arrow of this speed can have flown in this time between two arrivals.
    public static float ArrowLimit(float speed, long ms) => speed * (Math.Max(0, ms) + StepArrivalAllowanceMs) / 1000f + TargetMargin;

    // Whether a region packet's facing is near the cast's rotation or the player's synced facing (degrees).
    public static bool FacingNear(float facing, float castFacing, float syncedFacing) {
        return AngleBetween(facing, castFacing) <= FacingMargin || AngleBetween(facing, syncedFacing) <= FacingMargin;
    }

    // Whether a region is the same for every facing: a cylinder or ring around its owner, without an offset. Its packet's
    // facing decides nothing and is not checked: a turning cast (10200232) sends one up to 150 degrees from the cast's
    // rotation and the synced facing.
    public static bool AnyFacing(SkillMetadataRange range) => range.Type is SkillRegion.Cylinder or SkillRegion.HoleCylinder
        && range.RangeOffset is { X: 0, Y: 0 };

    private static float AngleBetween(float a, float b) {
        float d = (a - b) % 360;
        if (d < 0) {
            d += 360;
        }
        return d > 180 ? 360 - d : d;
    }

    // An npc's hit box as the client places it: width by depth and height high (CNpc::BuildCollision,
    // unit_14108e1e0_npcactorandvibrate.cpp:1648), times the model's scale (CBoxCollision::vfunc_3 with GetScale(), the
    // row's model scale, :2103), turned to the npc's facing, at its position moved by the collision's offsets, the depth
    // offset ahead of it and none of them scaled (CNpc::vfunc_51, :2215, through GameObject::vfunc_50, gameobject.cpp:1031).
    // The lift of the playing animation (m_unk_108) and a scale a buff changes are left out here and tried for the hits a
    // client names (FieldNpc.DrawnShapes). Not known: the boxes on the model's nodes an npc with <nodeCollisions> is hit on
    // instead (its whole box stands for them, chosen here). The box of an npc bound to another object stands at that object
    // (m_nF20, :2217), but only a FieldAddNpc or NpcRide packet binds one and this server never sends either so. A dead npc with a corpse that
    // can be hit turns its corpse box by the dead animation's rotation (CNpc::vfunc_50, :2180; FieldNpc.HitShape keeps
    // the capsule for it).
    public static IPrism NpcBox(Vector3 position, float yaw, NpcMetadataCollision collision, float scale) {
        Vector3 size = collision.Dimensions * (scale > 0 ? scale : 1);
        Vector3 at = position + SkillUtils.TurnOffset(collision.Offset, yaw);
        return new Prism(new Rectangle(new Vector2(at.X, at.Y), size.X, size.Y, yaw), at.Z, size.Z);
    }

    // The box the server hits a large boss on when it searches itself, as the client places it (<nodeServerCollisions>;
    // CNpc::BuildCollision, unit_14108e1e0_npcactorandvibrate.cpp:1672): the client tests a shot the server started on it
    // (CMagic::m_n534, scenestategame.cpp:5584, to CBaseCollision::Detect, basecollision.cpp:260) and any other on the
    // boxes of the model's nodes. Its offset is scaled and turned by the facing alone (CBoxCollision::vfunc_3,
    // boxcollision.cpp:46), without the half turn the offsets of <collision> take, so x and y point the other way there.
    public static IPrism NpcServerBox(Vector3 position, float yaw, NpcMetadataServerBox box, float scale) {
        scale = scale > 0 ? scale : 1;
        Vector3 size = box.Volume * scale;
        Vector3 at = position + SkillUtils.TurnOffset(new Vector3(-box.Offset.X, -box.Offset.Y, box.Offset.Z) * scale, yaw);
        return new Prism(new Rectangle(new Vector2(at.X, at.Y), size.X, size.Y, yaw), at.Z, size.Z);
    }

    // Whether an attack's area touches an actor's hit box (SkillUtils.HitShape: a rider's is the ride's box); a player
    // hit outside it is refused as Outside.
    // tick: also on the shapes the client may draw it with instead (HitPlaces); only for the hits a client names.
    public static bool Reaches(Prism area, IActor actor, long tick) {
        if (area.Intersects(SkillUtils.HitShape(actor))) {
            return true;
        }
        foreach ((_, IPrism shape) in HitPlaces(actor, tick)) {
            if (area.Intersects(shape)) {
                return true;
            }
        }
        return false;
    }

    // The places and shapes a hit a client names is tested on: the actor's position and hit box, an npc's others
    // (FieldNpc.DrawnShapes) and the box of a player on foot as large as its buffs draw it.
    public static IEnumerable<(Vector3 Position, IPrism Shape)> HitPlaces(IActor actor, long tick) {
        yield return (actor.Position, SkillUtils.HitShape(actor));
        if (actor is FieldNpc npc) {
            foreach ((Vector3 Position, IPrism Shape) drawn in npc.DrawnShapes(tick)) {
                yield return drawn;
            }
        } else if (actor is FieldPlayer player && player.Buffs.GrownScale(tick) is var grown and > 1 && SkillUtils.RideBox(player) == null) {
            yield return (player.Position, NpcProjectileRules.PlayerBox(player.Position, player.Rotation.Z, grown: grown));
        }
    }

    // The heights the animations of a model lift it to: the client reads a text key "HeightFromGround_<height>" of the
    // playing animation (Unk_AnimTable::AddTextToItem, animationcallbackmanager.cpp:277) and moves the hit box up by it.
    public static float[] Lifts(AnimationMetadata? model) => model == null ? [] : model.Sequences.Values
        .SelectMany(sequence => sequence.Keys)
        .Where(key => key.Name.StartsWith(LiftKey, StringComparison.Ordinal))
        .Select(key => float.TryParse(key.Name.AsSpan(LiftKey.Length), NumberStyles.Float, CultureInfo.InvariantCulture, out float height) ? height : 0)
        .Where(height => height != 0 && float.IsFinite(height)).Distinct().Order().ToArray();

    private const string LiftKey = "HeightFromGround_";

    // How long an npc that jumps (a blink, a pull: more than TargetMargin in one update) is still hit at the place it left.
    // The client hits what it draws: in the recorded GMS2 packets the original paid hits at the old place up to 185 ms
    // after the client got the new one, and the server hears of them a round trip later still. Chosen here.
    public const long JumpKeepMs = 500;

    // A region's area as the client searches it (FUN_141464d00): the attack's range at the owner's position, turned
    // to its facing, grown by TargetMargin on every side. reach: the cast's key move reach (SkillUtils.KeyMoveReach),
    // which the client's search adds to a box or frustum's depth as it does for every PickAttackTargets search.
    public static Prism RegionArea(SkillMetadataAttack attack, Vector3 position, float facing, float reach = 0) {
        SkillMetadataRange range = attack.Range;
        SkillMetadataRange grown = range.Type == SkillRegion.HoleCylinder
            ? range with {
                Width = MathF.Max(0, range.Width - TargetMargin),
                EndWidth = range.EndWidth + TargetMargin,
                Height = range.Height + TargetMargin,
                RangeAdd = range.RangeAdd + new Vector3(0, 0, TargetMargin),
            }
            : range with {
                Distance = range.Distance + TargetMargin,
                Width = range.Width + 2 * TargetMargin,
                EndWidth = range.EndWidth + 2 * TargetMargin,
                Height = range.Height + TargetMargin,
                RangeAdd = range.RangeAdd + new Vector3(0, TargetMargin, TargetMargin),
            };
        return grown.GetPrism(position, facing, range.ApplyTarget, attack.AttackMethodType != 1, reach);
    }

    // An arrow's step as the client sweeps it (FUN_141465b30): the collision box from the last point to the current
    // one along the arrow's axis, grown by TargetMargin on every side.
    // A step without a horizontal move and without a horizontal axis stands along y (chosen here).
    public static Prism ArrowArea(SkillMetadataArrow arrow, Vector3 last, Vector3 current, Vector3 axis) {
        if (axis.X * axis.X + axis.Y * axis.Y < 1e-6f) {
            axis = Vector3.UnitY;
        }
        SkillMetadataArrow grown = arrow with {
            Collision = arrow.Collision + new Vector3(2 * TargetMargin, TargetMargin, TargetMargin),
            CollisionAdd = arrow.CollisionAdd + new Vector3(0, TargetMargin, TargetMargin),
        };
        return NpcProjectileRules.SweepBox(last, current, axis, grown);
    }

    // The fastest of the attack's paths; 0 when none moves.
    public static float Velocity(IReadOnlyList<MagicPath>? paths) {
        float velocity = 0;
        if (paths != null) {
            foreach (MagicPath path in paths) {
                velocity = MathF.Max(velocity, path.Velocity);
            }
        }
        return velocity;
    }

    // Whether an arrow's point lies further from the cast than its paths fly: the longest path's distance (or
    // nonTargetMoveDistance) from its fire offset, and for a chain or range bounce each link's bounce radius (a link
    // starts where the one before it hit, BounceChain.PicksAround). Not checked when no path has a distance, or when
    // a path fires from a fixed world point (the client's start is that point, magicdata.cpp:1411). Measured from the
    // nearer of the cast and the owner's position now: the client starts a magic at the owner's fire node when it
    // spawns (:1408), after any dash or leap of the motion, and a boomerang's way back homes on its owner (:1386).
    public static bool ReachTooFar(Vector3 point, Vector3 cast, SkillMetadataArrow arrow, IReadOnlyList<MagicPath>? paths, Vector3 owner) {
        if (!Finite(point) || !Finite(cast) || !Finite(owner)) {
            return true;
        }
        float? reach = ArrowReach(arrow, paths);
        if (reach is not > 0) {
            return false;
        }
        return MathF.Min(Vector3.Distance(point, cast), Vector3.Distance(point, owner)) > reach.Value + TargetMargin;
    }

    // How far from the cast or its owner an arrow's paths take it (ReachTooFar): the longest path's distance with
    // its fire and end offsets, and a chain's or range bounce's links. Null when a path fires from a fixed point (no
    // reach from the cast), 0 when no path has a distance.
    public static float? ArrowReach(SkillMetadataArrow arrow, IReadOnlyList<MagicPath>? paths) {
        if (paths is not { Count: > 0 }) {
            return 0;
        }
        float reach = 0;
        foreach (MagicPath path in paths) {
            if (path.FireFixed != Vector3.Zero) {
                return null;
            }
            reach = MathF.Max(reach, MathF.Max(path.Distance, path.NonTargetMoveDistance) + path.FireOffset.Length() + path.ControlEndOffsetValue.Length());
        }
        if (reach > 0 && arrow.BounceType is BounceType.Chain or BounceType.Range) {
            reach += Math.Max(0, arrow.BounceCount) * Math.Max(0, arrow.BounceRadius);
        }
        return reach;
    }

    // How much farther than a hit a breakable may lie, besides its own box and travel (BreakableReach): the client
    // tests the tag's area against the box at the object's moved position. Chosen generous (old map data has neither).
    public const float BreakableMargin = 600f;

    // How far a breakable's box reaches from its position: the client moves it up to moveDistance along its move
    // direction (breakableobject.cpp:424, :596-605), and a hit meets its box of ShapeDimensions (m_ptSize), taken
    // whole as half sizes.
    public static float BreakableReach(float moveDistance, Vector3 shapeDimensions) =>
        MathF.Max(0, moveDistance) + shapeDimensions.Length();

    // Whether a breakable at the position is past where the cast's attack can reach it. The client registers the
    // tag's own magic area for a breakable (WorldService::FUN_141bc3470, worldservice_1.cpp:4205), the area the
    // attack hits with, so the reach is the hit's: a region's ImpactReach of its largest side (distance, height,
    // width or end width) with its range offsets, or the reach of the attack's magic paths (ArrowReach), from the
    // cast or the player's position now (a held cast or a dash moves), with the breakable's own reach (boxReach,
    // BreakableReach) and BreakableMargin. A path from a fixed point is not checked.
    public static bool BreakableTooFar(Vector3 breakable, Vector3 cast, Vector3 player, SkillMetadataAttack attack,
                                       IReadOnlyList<MagicPath>? paths, IReadOnlyList<MagicPath>? cubePaths, float boxReach = 0) {
        if (!Finite(breakable) || !Finite(cast) || !Finite(player)) {
            return true;
        }
        SkillMetadataRange range = attack.Range;
        float extent = MathF.Max(MathF.Max(range.Distance, range.Height), MathF.Max(range.Width, range.EndWidth));
        float reach = ImpactReach(extent) + range.RangeAdd.Length() + range.RangeOffset.Length();
        foreach (IReadOnlyList<MagicPath>? moves in new[] { paths, cubePaths }) {
            float? arrow = ArrowReach(attack.Arrow, moves);
            if (arrow == null) {
                return false;
            }
            reach = MathF.Max(reach, arrow.Value + TargetMargin);
        }
        return MathF.Min(Vector3.Distance(breakable, cast), Vector3.Distance(breakable, player)) > reach + MathF.Max(0, boxReach) + BreakableMargin;
    }

    // What an arrow packet's points refuse its hits for: only a current point past the paths' reach (ReachTooFar).
    // How far it flew since the server last heard of it is SkillHitBudget.TakeStep's.
    public static HitRefusal ArrowRefusal(Vector3 current, Vector3 cast, Vector3 owner, SkillMetadataArrow arrow, IReadOnlyList<MagicPath>? paths) {
        return ReachTooFar(current, cast, arrow, paths, owner) ? HitRefusal.Reach : HitRefusal.None;
    }

    // How far from the server's player position a region packet's owner position is trusted. The client syncs the
    // player's position right before it writes the packet (MyPC::FUN_14152e0c0, magicdata.cpp:1840), so a legit one is
    // within a few units; the slack keeps a late sync and a mount's offset from its rider (:1837).
    public const float RegionOwnerTrust = 2 * TargetMargin;

    // Where a region's area stands: the owner's position the packet carries (impactPosition2, magicdata.cpp:1831),
    // when it lies within RegionOwnerTrust of the server's player position; the server's position otherwise.
    public static Vector3 RegionCentre(Vector3 owner, Vector3 player) {
        return RegionOwnerTrusted(owner, player) ? owner : player;
    }

    public static bool RegionOwnerTrusted(Vector3 owner, Vector3 player) {
        return Vector3.Distance(owner, player) <= RegionOwnerTrust;
    }

    // A box collider counts as standing in the line of sight only where it rises this far above the ray (the owner's
    // feet): the floor the owner stands on, and a server position a little below the client's, never count.
    public const float SightFloorMargin = 20f;

    // The ray's shape groups: 0x201 is groups 0 and 9 (CPhysXHelper::RayCastFromPoint, physxhelper.cpp:433, into
    // raycastAllShapes over all shapes, physxhelper.cpp:218). Most whiteboxes are group 7, which it passes; live players
    // and NPCs are group 2. A cube's own group-8 shapes are mesh colliders, which SightBlocker never tests.
    public static bool SightGroup(ushort group) => group is 0 or 9;

    // What the client's line of sight does with a region's hit (SightTest).
    public enum SightDrop { None, Blocked, Overhead }

    // The client's line of sight for a region's hits (CMagic::FUN_141464d00, magicdata.cpp:1781-1799): with the
    // attack's arrow rayPhysxTest set, each hit but the owner's own is kept only when a PhysX ray (groups 0x201) from
    // the owner's position (where the region stands, spCtx->m_ptOwner :1768: the packet's owner position) to the hit's
    // point, flattened to the owner's height, is not blocked; a point straight above or below the owner (flattened
    // length 0) is dropped too (:1793). The hit's point is the centre of the target's collision part nearest the magic
    // (FUN_141467100, magicdata.cpp:2420), the target's position when it has no parts. The server has neither the parts
    // nor a PhysX scene, so it leans toward keeping: a hit counts as blocked only when the rays to the target's position,
    // to the middle of its hit box (SkillUtils.HitShape; an npc's may stand off its position) and to the box's point
    // nearest the owner are all blocked (none when the owner stands in the box, where a part may be), and as dropped
    // overhead only when its position is straight above or below and it has no box. That lean is not strict: a part
    // elsewhere may see past a wall's edge where these rays are blocked, so a hit refused as blocked can still be one the
    // client keeps.
    public static SightDrop SightTest(Vector3 owner, Vector3 position, IPolygon? shape, IReadOnlyCollection<FieldBoxColliderEntity> boxes, out FieldBoxColliderEntity? blocker) {
        blocker = null;
        var from = new Vector2(owner.X, owner.Y);
        if (shape != null && shape.Contains(from)) {
            return SightDrop.None;
        }
        if (shape == null && from == new Vector2(position.X, position.Y)) {
            return SightDrop.Overhead;
        }
        if (SightBlocker(owner, position, boxes) is not { } box) {
            return SightDrop.None;
        }
        if (shape != null && (SightBlocker(owner, new Vector3(shape.Center(), position.Z), boxes) == null
                || SightBlocker(owner, new Vector3(shape.Nearest(from), position.Z), boxes) == null)) {
            return SightDrop.None;
        }
        blocker = box;
        return SightDrop.Blocked;
    }

    // The first of the map's box colliders (in a group the ray tests, not fluid, turned only by quarter turns about Z, so
    // its bounds are the box) that the flattened ray from the owner to the target passes through: one that rises past
    // SightFloorMargin above the owner's feet, reaches below them, and does not hold the owner.
    public static FieldBoxColliderEntity? SightBlocker(Vector3 owner, Vector3 target, IEnumerable<FieldBoxColliderEntity> boxes) {
        var start = new Vector2(owner.X, owner.Y);
        var delta = new Vector2(target.X - owner.X, target.Y - owner.Y);
        if (delta.LengthSquared() <= 0) {
            return null;
        }
        foreach (FieldBoxColliderEntity box in boxes) {
            BoundingBox3 bounds = ClientBox(box);
            if (!SightGroup(box.CollisionGroup) || box.IsFluid || !QuarterTurned(box.Rotation) || owner.Z <= bounds.Min.Z || owner.Z >= bounds.Max.Z - SightFloorMargin) {
                continue;
            }
            if (start.X >= bounds.Min.X && start.X <= bounds.Max.X && start.Y >= bounds.Min.Y && start.Y <= bounds.Max.Y) {
                continue;
            }
            if (SegmentCrosses(start, delta, new Vector2(bounds.Min.X, bounds.Min.Y), new Vector2(bounds.Max.X, bounds.Max.Y))) {
                return box;
            }
        }
        return null;
    }

    // The map's box colliders near the rays from the owner to the targets (HitPlaces), in one query for a packet; none
    // when the field has no map data.
    public static List<FieldBoxColliderEntity> SightBoxes(FieldAccelerationStructure? map, Vector3 owner, IEnumerable<(Vector3 Position, IPrism Shape)> targets) {
        var boxes = new List<FieldBoxColliderEntity>();
        if (map == null) {
            return boxes;
        }
        Vector3 min = owner, max = owner;
        // The points SightTest sends its rays to.
        void Hold(Vector2 point) {
            min = Vector3.Min(min, new Vector3(point, owner.Z));
            max = Vector3.Max(max, new Vector3(point, owner.Z));
        }
        foreach ((Vector3 position, IPrism shape) in targets) {
            Hold(new Vector2(position.X, position.Y));
            Hold(shape.Polygon.Center());
            Hold(shape.Polygon.Nearest(new Vector2(owner.X, owner.Y)));
        }
        var pad = new Vector3(1, 1, FieldAccelerationStructure.BLOCK_SIZE);
        map.QueryBox(min - pad, max + pad, entity => {
            if (entity is FieldBoxColliderEntity box) {
                boxes.Add(box);
            }
        });
        return boxes;
    }

    // How far inside a box collider an arrow's step must reach to count as passing through it (StepBlocker): float noise
    // between the client's box and the server's.
    public const float StepWallMargin = 2f;

    // The client moves an arrow with rayPhysxTest frame by frame (CMagic::FUN_14145ec50, magicdata.cpp:1011-1019): a
    // PhysX ray (groups 0x201) from the arrow's point along its direction over the frame's step and 1 more stops it 5
    // short of what it hits, and the arrow goes no further. A target packet's step (m_ptLast to m_ptCurrent, :1961) is
    // one frame's, so an honest step never enters a box the ray tests. The first box collider on the way (in a group the
    // ray tests, not fluid, turned only by quarter turns, not holding the step's start) the step passes more than
    // StepWallMargin into. Not strict: the client's ray runs along the arrow's direction, which on a curved path is not
    // the step's.
    public static FieldBoxColliderEntity? StepBlocker(Vector3 last, Vector3 current, List<FieldBoxColliderEntity> boxes) {
        return StepBlocker(last, current, boxes, out _);
    }

    // How far from what it hit the client stops an arrow.
    public const float StepWallStop = 5f;

    // stop: where the step ends short of the box; its current point without one.
    public static FieldBoxColliderEntity? StepBlocker(Vector3 last, Vector3 current, List<FieldBoxColliderEntity> boxes, out Vector3 stop) {
        stop = current;
        Vector3 delta = current - last;
        if (delta.LengthSquared() <= 0) {
            return null;
        }
        FieldBoxColliderEntity? first = null;
        float at = float.PositiveInfinity;
        var margin = new Vector3(StepWallMargin);
        foreach (FieldBoxColliderEntity box in boxes) {
            BoundingBox3 bounds = ClientBox(box);
            if (!SightGroup(box.CollisionGroup) || box.IsFluid || !QuarterTurned(box.Rotation)) {
                continue;
            }
            if (Vector3.Clamp(last, bounds.Min, bounds.Max) == last) {
                continue;
            }
            Vector3 min = bounds.Min + margin, max = bounds.Max - margin;
            if (min.X < max.X && min.Y < max.Y && min.Z < max.Z && SegmentCrosses(last, delta, min, max, out float enter) && enter < at) {
                first = box;
                at = enter;
            }
        }
        if (first != null) {
            float length = delta.Length();
            stop = last + delta * (MathF.Max(0, at * length - StepWallStop) / length);
        }
        return first;
    }

    // The map's box colliders near an arrow's step; none when the field has no map data, or when a point is not finite
    // (a NaN passes the reach check). The list is the thread's own and holds until its next call: an arrow hits often.
    public static List<FieldBoxColliderEntity> StepBoxes(FieldAccelerationStructure? map, Vector3 last, Vector3 current) {
        List<FieldBoxColliderEntity> boxes = stepBoxes ??= [];
        boxes.Clear();
        if (map == null || !Finite(last) || !Finite(current)) {
            return boxes;
        }
        var pad = new Vector3(FieldAccelerationStructure.BLOCK_SIZE);
        map.QueryBox(Vector3.Min(last, current) - pad, Vector3.Max(last, current) + pad, AddStepBox);
        return boxes;
    }

    [ThreadStatic] private static List<FieldBoxColliderEntity>? stepBoxes;
    private static readonly Action<FieldEntity> AddStepBox = entity => {
        // Only what StepBlocker tests.
        if (entity is FieldBoxColliderEntity { IsFluid: false } box && SightGroup(box.CollisionGroup)) {
            stepBoxes!.Add(box);
        }
    };

    // How long a shown trigger mesh is not yet a wall: a client on a slow line hears of it later (the most a session's lag
    // allowance holds).
    public const long MeshShownMs = 2000;

    // Leaves out the colliders the map's triggers have hidden, or shown only now: the client moves the shapes of a hidden
    // mesh, rope or ladder to a group no ray tests (FUN_140b60e40 @0x140b60e40, triggeractioncli.cpp:679,746). tick: when
    // the ray can have been cast at the earliest. An object players use or carry off is never a wall here: the server does
    // not know whether the client still has its shape.
    public static List<FieldBoxColliderEntity> Standing(this List<FieldBoxColliderEntity> boxes, FieldManager? field, long tick) {
        if (field == null) {
            return boxes;
        }
        for (int i = boxes.Count - 1; i >= 0; i--) {
            string id = boxes[i].Id.Id;
            bool standing = field.TriggerObjects?.OfEntity(id) is { } shown
                ? shown.Visible && tick - shown.ShownTick >= MeshShownMs
                : !field.TryGetInteract(id, out _) && !field.TryGetLiftable(id, out _);
            if (!standing) {
                boxes.RemoveAt(i);
            }
        }
        return boxes;
    }

    public static bool Finite(Vector3 point) => float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);

    // Whether the segment from start over delta passes through the inside of the box; enter is the part of it before.
    private static bool SegmentCrosses(Vector3 start, Vector3 delta, Vector3 min, Vector3 max, out float enter) {
        enter = 0;
        float leave = 1;
        for (int axis = 0; axis < 3; axis++) {
            float p = axis switch { 0 => start.X, 1 => start.Y, _ => start.Z };
            float d = axis switch { 0 => delta.X, 1 => delta.Y, _ => delta.Z };
            float lo = axis switch { 0 => min.X, 1 => min.Y, _ => min.Z };
            float hi = axis switch { 0 => max.X, 1 => max.Y, _ => max.Z };
            if (Math.Abs(d) < 1e-6f) {
                if (p <= lo || p >= hi) {
                    return false;
                }
                continue;
            }
            float t1 = (lo - p) / d, t2 = (hi - p) / d;
            enter = Math.Max(enter, Math.Min(t1, t2));
            leave = Math.Min(leave, Math.Max(t1, t2));
        }
        return enter < leave;
    }

    // The box of a collider turned by quarter turns as the client makes it; the map data's Bounds may differ. A whitebox
    // reaches half its ShapeDimensions each way from its middle (PhysXWhiteboxService); in map data ingested before the
    // Bounds were made so, they hold the whole width and depth each way. A cube's GeneratePhysX box stands on the entity's position at its own size, not scaled with the entity
    // (cubemapinformationservice_3.cpp:4307-4345), Bounds is scaled.
    public static BoundingBox3 ClientBox(FieldBoxColliderEntity box) {
        Vector3 half = 0.5f * box.Size;
        if (Math.Abs(MathF.Round(box.Rotation.Z / 90f)) % 2 == 1) {
            half = new Vector3(half.Y, half.X, half.Z);
        }
        Vector3 middle = box.Position + new Vector3(0, 0, half.Z);
        if (box.IsWhiteBox) {
            half *= box.Scale;
            middle = 0.5f * (box.Bounds.Min + box.Bounds.Max);
        }
        return new BoundingBox3(middle - half, middle + half);
    }

    private static bool QuarterTurned(Vector3 rotation) {
        const float slack = 0.5f;
        float z = Math.Abs(rotation.Z % 90f);
        return Math.Abs(rotation.X) < slack && Math.Abs(rotation.Y) < slack && (z < slack || z > 90f - slack);
    }

    // Whether the segment from start over delta passes through the inside of the rectangle (not only along an edge).
    private static bool SegmentCrosses(Vector2 start, Vector2 delta, Vector2 min, Vector2 max) {
        float enter = 0, leave = 1;
        for (int axis = 0; axis < 2; axis++) {
            float p = axis == 0 ? start.X : start.Y;
            float d = axis == 0 ? delta.X : delta.Y;
            float lo = axis == 0 ? min.X : min.Y;
            float hi = axis == 0 ? max.X : max.Y;
            if (Math.Abs(d) < 1e-6f) {
                if (p <= lo || p >= hi) {
                    return false;
                }
                continue;
            }
            float t1 = (lo - p) / d, t2 = (hi - p) / d;
            enter = Math.Max(enter, Math.Min(t1, t2));
            leave = Math.Min(leave, Math.Max(t1, t2));
        }
        return enter < leave;
    }

    // The most attacks an attack point packet declares for an attack.
    public static int MaxAttacks(int targetCount, bool nonTarget) {
        return Math.Min(MaxPointAttacks, Math.Max(targetCount, nonTarget ? 1 : 0));
    }

    // The shortest time between two iterations of a held skill; 0 for a motion without a loop (not checked).
    public static long HeldInterval(float loopSeconds, float speed) {
        if (loopSeconds <= 0 || speed <= 0) {
            return 0;
        }
        return Math.Max(0, (long) (loopSeconds / speed * 1000 * HeldIntervalShare) - HeldIntervalSlackMs);
    }

    // Whether an iteration arrives before its time.
    public static bool IterationTooEarly(long tick, long dueTick) => IterationEarlyBy(tick, dueTick) > 0;

    // The time an iteration arrives before its time by, past the allowance.
    public static long IterationEarlyBy(long tick, long dueTick) => Math.Max(0, dueTick - HeldArrivalAllowanceMs - tick);
}

// How the client writes an attack's hits (SkillHitRules.Shape). Arrow: each hit carries the number of objects the
// arrow hit before it; a region's carry 0. Targeted: only the attack's own target (the attack point packet's
// TargetId). Max: the most objects one attack hits. Returns: the arrow comes back once and counts from 0 again.
// Repierce: the arrow may hit an object again. PointGroup: a region's point group, 0 for none.
// RepierceMs: the shortest piercing interval of a re-piercing arrow's paths (0 when none).
public readonly record struct SkillHitShape(bool Arrow, bool Targeted, int Max, bool Returns, bool Repierce, int PointGroup, int RepierceMs = 0);

// Why a hit of a target packet pays nothing.
public enum HitRefusal {
    None,
    Undeclared, // no attack declared under the uid
    NotTarget, // a targeted attack naming another object
    Ordinal, // a region's hit with a number before it (only an arrow's carry one)
    Again, // the attack hit the object before
    Full, // the attack hit its most objects
    PointGroup, // the point group hit the object this cast
    NoActor, // no actor the range takes (FieldManager.FindTargets)
    Facing, // a region packet's facing far from the cast's and the player's
    Reach, // an arrow packet's point further from the cast than its paths fly
    Wall, // an arrow packet's step starts past the box collider the arrow was stopped at (SkillHitRules.StepBlocker)
    Step, // an arrow packet's step starts further from the arrow's last point than it can have flown
    Outside, // the object stands outside the attack's area (SkillHitRules.RegionArea, ArrowArea)
    Behind, // a region's hit past a box collider its line of sight stops at (SkillHitRules.SightTest)
    Overhead, // a region's hit straight above or below its owner, which its line of sight drops (SkillHitRules.SightTest)
}

// What one cast may still hit. An attack point packet declares attacks by uid; a target packet pays damage for one
// declared attack. In KMS2 each attack point is sent once per cast, a skill that continues while held sends it again
// with the iteration one higher, and every target packet names an attack declared for its attack point, once
// (a bouncing arrow once per target it can reach). The time window for these packets starts at the cast; each taken
// iteration of a held skill starts it again, so a hold pays for as long as its iterations keep coming, and each loop of
// a charge moves it on by the loop's time (CountLoop).
public sealed class SkillHitBudget {
    private long windowTick;
    private long syncTick; // the cast's tick, or the time the last sync taken was due (Sync)
    private readonly Dictionary<byte, int> iterations = new();

    // Whether the cast took an attack point packet.
    public bool HasPoint => iterations.Count > 0;
    private readonly Dictionary<byte, long> dueTicks = new(); // when an attack point's next iteration is due
    private readonly Dictionary<long, Attack> attacks = new();
    // The objects each point group hit since the cast's last tick sync: (point group << 32) | object id.
    private readonly HashSet<long> pointGroupHits = new();
    // The arrows attack point packets declared, by (attack point, send count, arrow index), and the region path
    // packets each key sent.
    private readonly Dictionary<(byte, int, int), int> arrows = new();
    private readonly Dictionary<(byte, int, int), int> regionPaths = new();
    // The attack uids each key declared, and the region paths the key had sent when all of them reached the hit cap.
    private readonly Dictionary<(byte, int, int), List<long>> arrowAttacks = new();
    private readonly Dictionary<(byte, int, int), int> cappedAt = new();

    // Where an arrow's step ends for the server (TakeStep). Over: how much further than it can have flown the client put it,
    // 0 when it did not. Lost: the step starts out of reach already, so nothing on it is hit.
    public readonly record struct ArrowStep(Vector3 End, float Over, bool Lost);

    // How an arrow flies (TakeStep). Speed: SkillHitRules.ArrowSpeed, 0 for no check. Slack: SkillHitRules.ArrowSlack and, on
    // a curved path, the way its target moved. Cast, Owner: the cast's place and the player's now, null when the path does
    // not start at its owner (SkillHitRules.FiresFixed).
    public readonly record struct ArrowFlight(float Speed, float Slack = 0, Vector3? Cast = null, Vector3? Owner = null);

    // What the server knew when an attack was declared. Since: the earliest time it can have been fired at (SendGap).
    // Position: the attack point's place. Owner: the player's. Target: its target's, when it had one. Link: how many arrows
    // of its chain fly before it.
    public readonly record struct ArrowShot(long Since, Vector3 Position, Vector3 Owner, Vector3? Target = null, int Link = 0);

    // Longer than any map (chosen here).
    private const float MaxWay = 1e6f;

    private sealed class Attack(byte attackPoint, int targetId, long since, ArrowShot? shot) {
        public readonly byte AttackPoint = attackPoint;
        public readonly int TargetId = targetId;
        public int Uses;
        public HashSet<int>? Hit;
        public int Next; // the number the arrow's next hit carries at least
        public bool Returned;
        public readonly ArrowShot? Shot = shot;
        public Vector3? Point; // where the arrow's last taken step ended
        public long Since = since; // when its flight began at the earliest
        public float Flown; // the way it is known to have flown since
        public Vector3? Stopped; // where a wall stopped the arrow
        public Dictionary<int, (int Hits, long DueTick)>? Repierced; // per object: hits taken, the next one's time
    }

    // The cast: the time window starts here.
    public void Open(long tick) {
        windowTick = tick;
        syncTick = tick;
    }

    // The cast's tick, moved on by the loops of its charge, or a held skill's last taken attack point packet's.
    public long WindowTick => windowTick;

    // A loop of a held motion the client told with a tick sync, taken or not: its count is what the attack point packets
    // carry as their iteration (CSkillRecord::m_nSendCount, one more after each sync, skillrecord.cpp:441-450). A charged
    // skill fires its first attack point only after the loops it was held for, so that one starts at any count up to here.
    // Its time window then starts later by the loops it was charged for: the longest charge of a KR job skill, 11100314's
    // eight loops of 0.5 s, fires 4.6 s after the cast at the earliest. loopCount: how many loops the motion has
    // (SkillMetadataMotionProperty.LoopCount), the ones after them give no more time. intervalMs: the shortest time of
    // one (SkillHitRules.HeldInterval), 0 when not known.
    public void CountLoop(long tick = 0, long intervalMs = 0, int loopCount = 0) {
        Loops++;
        if (Loops <= loopCount) {
            windowTick = Math.Max(windowTick, Math.Min(tick, windowTick + intervalMs));
        }
    }

    public int Loops { get; private set; }

    public bool TooLate(long tick) => SkillHitRules.TooLate(tick, windowTick);

    // The longest flight of the cast's magic paths (SkillHitRules.CastFlightMs), 0 when it has none.
    public long FlightMs { get; set; }

    // Whether a magic's packet (target or region path) comes past the hit window and the flight after it: a magic the
    // last attack point packet fired still flies its path and sends its hits and its end then (magicdata.cpp:1846,
    // 1956, 2402); one whose path is longer than the 5 s window (KMS2 job skills fly up to 4.6 s, fired after the
    // cast's attack point) sends past the window. The packet may then come up to SkillHitRules.MagicLagAllowanceMs late.
    public bool MagicTooLate(long tick) => tick - windowTick > SkillHitRules.HitWindowMs + FlightMs + SkillHitRules.MagicLagAllowanceMs;

    // What the last taken attack point packet would have been refused for with enforce set; null when nothing.
    public string? Unenforced { get; private set; }

    // maxCount: the most attacks the packet may declare (SkillHitRules.MaxAttacks). intervalMs: the shortest time
    // between two iterations of a held skill (SkillHitRules.HeldInterval), 0 when not known. lag: the session's
    // budget for an iteration that arrives early, none when null. enforce: false takes a packet that declares more
    // attacks than maxCount (never more than SkillHitRules.MaxPointAttacks) or whose iteration comes too early, and
    // names the reason in Unenforced.
    public bool TakePoint(byte attackPoint, int iteration, bool held, int count, long tick,
                          int maxCount = SkillHitRules.MaxPointAttacks, long intervalMs = 0, LagBudget? lag = null, bool enforce = true) {
        Unenforced = null;
        if (TooLate(tick)) {
            return false;
        }
        // More than any attack point declares: not a matter of timing, refused whatever enforce says.
        if (count > SkillHitRules.MaxPointAttacks) {
            return false;
        }
        if (count > maxCount) {
            if (enforce) {
                return false;
            }
            Unenforced = $"{count} attacks declared, at most {maxCount}";
        }
        long due = tick;
        bool early = false;
        if (iterations.TryGetValue(attackPoint, out int last)) {
            // The next one, or a later one the client told the loops of: two syncs can come in one frame, and the point
            // between them is never sent.
            if (!held || iteration != last + 1 && (iteration <= last || iteration > Loops)) {
                return false;
            }
            due = dueTicks.GetValueOrDefault(attackPoint, tick);
            long earlyBy = SkillHitRules.IterationEarlyBy(tick, due);
            if (earlyBy > 0 && lag != null && lag.TryDraw(earlyBy, tick)) {
                due -= earlyBy;
            } else if (earlyBy > 0 && !enforce) {
                Unenforced = $"iteration {earlyBy} ms early";
                due -= earlyBy;
            } else {
                early = earlyBy > 0;
            }
        } else if (iteration != 0 && (!held || iteration < 0 || iteration > Loops)) {
            return false;
        }

        // An iteration that only comes too early is counted and pays nothing: the ones after it go on.
        iterations[attackPoint] = iteration;
        dueTicks[attackPoint] = due + intervalMs;
        if (early) {
            return false;
        }
        if (held) {
            windowTick = tick;
        }
        return true;
    }

    // How many attacks (the client's tags, bounce links included) the attack point's taken packets declared.
    public int PointAttacks(byte attackPoint) => attacks.Values.Count(attack => attack.AttackPoint == attackPoint);

    // targetId: the object the attack point packet names for the attack (the client's tag caster id).
    // tick: when the packet came. shot: what is known of an arrow's start, null for none (TakeStep).
    public void Declare(long attackUid, byte attackPoint, int targetId, long tick = 0, ArrowShot? shot = null) {
        attacks.TryAdd(attackUid, new Attack(attackPoint, targetId, Math.Min(tick, shot?.Since ?? tick), shot));
    }

    // The target the attack was declared with and where it stood then; null without one.
    public (int ObjectId, Vector3 Position)? TargetAt(long attackUid) =>
        attacks.TryGetValue(attackUid, out Attack? attack) && attack.Shot?.Target is { } place ? (attack.TargetId, place) : null;

    // An arrow the attack point packet declares: the tag's index among the attack's (SkillTargetRecord::m_n84,
    // StateSkill::PickAttackTargets numbers them from 0; a bounce's linked tag carries 0) at the cast's send count
    // the packet carries (both are what the tag's Init took, so the region path packet the arrow sends carries them
    // too, magicdata.cpp:1161).
    // attackUid: the tag's uid (Declare), whose hits tell when a piercing arrow stops its interval sends.
    public void DeclareArrow(byte attackPoint, int sendCount, int arrow, long attackUid = 0) {
        var key = (attackPoint, sendCount, arrow);
        arrows[key] = arrows.GetValueOrDefault(key) + 1;
        if (!arrowAttacks.TryGetValue(key, out List<long>? uids)) {
            arrowAttacks[key] = uids = new List<long>();
        }
        uids.Add(attackUid);
    }

    // A region path packet (Skill 1 2): false when its cast is past the hit window and its magic's flight (MagicTooLate),
    // when no attack point packet declared its arrow, or when the arrows declared under its key already sent rounds each: an arrow
    // sends one when it ends (CMagic::FUN_14145f570) and a piercing one per interval (FUN_141466da0, bounce types 3
    // and 4 only, magicdata.cpp:1880), so SkillHitRules.RegionPathRounds. hitCap (SkillHitRules.RegionPathHitCap,
    // 0 for none): once every arrow under the key hit that many different objects (the target packets that did so
    // came before, the client sends them first), each sends only its end one more. Counted only when taken.
    public bool TakeRegionPath(byte attackPoint, int sendCount, int arrow, int rounds, long tick, int hitCap = 0) {
        if (MagicTooLate(tick)) {
            return false;
        }
        var key = (attackPoint, sendCount, arrow);
        if (!arrows.TryGetValue(key, out int declared)) {
            return false;
        }
        int used = regionPaths.GetValueOrDefault(key);
        int allowed = declared * Math.Max(1, rounds);
        if (hitCap > 0 && rounds > 1) {
            if (!cappedAt.ContainsKey(key) && arrowAttacks.TryGetValue(key, out List<long>? uids)
                && uids.All(uid => attacks.TryGetValue(uid, out Attack? attack) && attack.Hit?.Count >= hitCap)) {
                cappedAt[key] = used;
            }
            if (cappedAt.TryGetValue(key, out int capped)) {
                allowed = Math.Min(allowed, capped + declared);
            }
        }
        if (used >= allowed) {
            return false;
        }
        regionPaths[key] = used + 1;
        return true;
    }

    // rounds: how many times the attack's arrow may send its 1 + bounceCount packets (SkillHitRules.TargetRounds).
    // hits: the packet's hit count; a packet without hits (the client clamps a crowd to piercingAttackMaxTargetCount
    // and still sends, magicdata.cpp:1925) pays nothing and uses up nothing.
    public bool TakeTarget(long attackUid, byte attackPoint, int bounceCount, int rounds = 1, int hits = 1) {
        if (!attacks.TryGetValue(attackUid, out Attack? attack) || attack.AttackPoint != attackPoint) {
            return false;
        }
        if (hits <= 0) {
            return true;
        }
        if (attack.Uses >= (1 + Math.Max(0, bounceCount)) * Math.Max(1, rounds)) {
            return false;
        }

        attack.Uses++;
        return true;
    }

    // The step of an arrow's target packet, from the last point to the current one, against what the arrow can have flown
    // since it was fired (SkillHitRules.ArrowLimit): the whole way the server knows of, from where it was shot over the points
    // of its packets. The points lie on its path in their order, so the way over them is never longer than the path. The
    // first packet's way starts at the nearest place the arrow can have been shot from: the cast, the attack point, or the
    // line from where the player stood then to where he is now (an arrow may leave its owner after the attack point); a
    // chain's later arrow starts at what the one before hit, for which each link adds TargetMargin. Time missing is drawn
    // from lag. With refuse set a step past the limit ends where the arrow can have come to, and its next step is measured
    // from there; one that starts past it is lost and leaves the arrow where it was, so an arrow only shown too early is
    // taken again as its time passes. Without it the arrow goes on from where the client put it.
    public ArrowStep TakeStep(long attackUid, Vector3 last, Vector3 current, long tick, in ArrowFlight flight, ArrowLag? lag = null, bool refuse = true) {
        if (!attacks.TryGetValue(attackUid, out Attack? attack)) {
            return new ArrowStep(last, 0, true);
        }
        float toLast = 0;
        if (attack.Point is { } point) {
            toLast = Vector3.Distance(point, last);
        } else if (attack.Shot is { } shot && flight is { Cast: { } cast, Owner: { } owner }) {
            toLast = MathF.Min(MathF.Min(Vector3.Distance(last, cast), Vector3.Distance(last, shot.Position)), SkillHitRules.DistanceToLine(last, shot.Owner, owner));
        }
        float length = Vector3.Distance(last, current);
        // Points so far apart that a float does not hold the way: no arrow's, and the sums below would not hold either.
        if (flight.Speed > 0 && toLast + length is not < MaxWay) {
            return new ArrowStep(last, MaxWay, true);
        }
        float left = float.PositiveInfinity;
        if (flight.Speed > 0) {
            left = SkillHitRules.ArrowLimit(flight.Speed, tick - attack.Since) + flight.Slack + (attack.Shot?.Link ?? 0) * SkillHitRules.TargetMargin - attack.Flown;
        }
        float over = MathF.Max(0, toLast + length - left);
        long missing = over > 0 ? (long) MathF.Ceiling(over / flight.Speed * 1000) : 0;
        if (over > 0 && lag != null && lag.TryDraw(missing, tick)) {
            attack.Since -= missing;
            (over, left) = (0, toLast + length);
        }

        bool lost = over > 0 && toLast > left;
        Vector3 end = over <= 0 ? current : lost || length <= 0 ? last : last + (current - last) * ((left - toLast) / length);
        if (over > 0 && !refuse) {
            attack.Since -= missing;
            attack.Point = current;
            attack.Flown += toLast + length;
        } else if (!lost) {
            attack.Point = end;
            attack.Flown += toLast + Vector3.Distance(last, end);
        }
        return new ArrowStep(end, over, lost);
    }

    // Ends the arrow's flight at the point, short of a wall: its next steps are measured and tested from there.
    public void StopArrow(long attackUid, Vector3 point) {
        if (attacks.TryGetValue(attackUid, out Attack? attack)) {
            attack.Flown -= attack.Point is { } flownTo ? Vector3.Distance(flownTo, point) : 0;
            attack.Point = attack.Stopped = point;
        }
    }

    // Where a wall stopped the arrow, null when none did.
    public Vector3? StoppedAt(long attackUid) => attacks.TryGetValue(attackUid, out Attack? attack) ? attack.Stopped : null;

    // One hit of a target packet the attack's uid took (TakeTarget): objectId with the number the client sent with
    // it. A taken hit counts whether or not the field finds its object, as the client counted it.
    // rounds, tick and lag bound a re-piercing arrow's hits of one object (TakeRepierce); the defaults do not.
    public HitRefusal TakeHit(long attackUid, int objectId, byte ordinal, in SkillHitShape shape, int rounds = int.MaxValue,
                              long tick = 0, LagBudget? lag = null) {
        if (!attacks.TryGetValue(attackUid, out Attack? attack)) {
            return HitRefusal.Undeclared;
        }
        if (shape.Targeted && objectId != attack.TargetId) {
            return HitRefusal.NotTarget;
        }
        HashSet<int> hit = attack.Hit ??= new HashSet<int>();
        if (!shape.Arrow) {
            if (ordinal != 0) {
                return HitRefusal.Ordinal;
            }
            if (hit.Contains(objectId)) {
                return HitRefusal.Again;
            }
            if (hit.Count >= shape.Max) {
                return HitRefusal.Full;
            }
            if (shape.PointGroup != 0 && !pointGroupHits.Add(((long) shape.PointGroup << 32) | (uint) objectId)) {
                return HitRefusal.PointGroup;
            }
            hit.Add(objectId);
            return HitRefusal.None;
        }

        // The client's number is the count of different objects the arrow hit before (m_map1D8), never its most. It
        // only tells a boomerang's way back (both maps cleared, FUN_141460700): the first number below the one the
        // hit before left. A number off the server's count is not refused: a packet the server dropped (late, or
        // past the packet cap) held the hits between, and the number cannot tell that from a cheat; Max and Again
        // bound what the arrow pays.
        if (ordinal >= shape.Max) {
            return HitRefusal.Full;
        }
        if (ordinal < attack.Next && shape.Returns && !attack.Returned) {
            attack.Returned = true;
            hit.Clear();
        }
        if (hit.Count >= shape.Max) {
            return HitRefusal.Full;
        }
        bool added = hit.Add(objectId);
        if (!added && !shape.Repierce && shape.Returns && !attack.Returned) {
            // A boomerang that hits an object again without re-piercing is on its way back, though the number did
            // not show it (the packets that started the way back were dropped).
            attack.Returned = true;
            hit.Clear();
            added = hit.Add(objectId);
        }
        if (!added && !shape.Repierce) {
            return HitRefusal.Again;
        }
        if (shape.Repierce && !TakeRepierce(attack, objectId, rounds, shape.RepierceMs, tick, lag)) {
            return HitRefusal.Again;
        }
        attack.Next = ordinal + (added ? 1 : 0);
        return HitRefusal.None;
    }

    // A re-piercing arrow hits one object at most once per piercing interval: the client forgets the objects of the
    // interval (m_map220) every interval counted from the arrow's spawn and never the arrow's whole count (m_map1D8,
    // magicdata.cpp:1883, :2380-2387), so one object takes at most the arrow's rounds (SkillHitRules.TargetRounds),
    // and from its third hit on not sooner than an interval after the one before (the second may come right after the
    // first, across the spawn-counted interval's end), by HeldArrivalAllowanceMs and then the session's LagBudget, as
    // a held attack point's iterations (TakePoint). Before, the arrow's packet cap (1 + bounceCount) * rounds all went
    // to one object, at once.
    private static bool TakeRepierce(Attack attack, int objectId, int rounds, int intervalMs, long tick, LagBudget? lag) {
        Dictionary<int, (int Hits, long DueTick)> repierced = attack.Repierced ??= new Dictionary<int, (int Hits, long DueTick)>();
        repierced.TryGetValue(objectId, out (int Hits, long DueTick) taken);
        if (taken.Hits >= Math.Max(1, rounds)) {
            return false;
        }
        long due = taken.DueTick;
        if (taken.Hits == 1) {
            due = tick + intervalMs;
        } else if (taken.Hits >= 2 && intervalMs > 0) {
            long earlyBy = SkillHitRules.IterationEarlyBy(tick, due);
            if (earlyBy > 0) {
                if (lag == null || !lag.TryDraw(earlyBy, tick)) {
                    return false;
                }
                due -= earlyBy;
            }
            due += intervalMs;
        }
        repierced[objectId] = (taken.Hits + 1, due);
        return true;
    }

    // The cast's tick sync: the client forgets what its point groups hit (CSkillRecord::SendSkill). The client
    // sends one only at the loop end of a held motion (StateSkill, stateskill.cpp:867-927), so once per loop: a sync
    // forgets the hits only when the motion loops (loops) and, when the loop's length is known (intervalMs:
    // SkillHitRules.HeldInterval, 0 when not), not before that length after the cast or the last sync it took, with
    // the iterations' allowance and the session's lag budget (lag) for one that arrives early. False, and the hits
    // kept, for any other: a sync that only comes early does not move the next one's time. earlyDrawn: the time the
    // sync is early by (SyncEarlyBy) was already drawn from the lag budget with the repeat's other checks
    // (ConfigManager.SyncTimingRefusal), so it is not drawn again.
    public bool Sync(long tick, bool loops, long intervalMs = 0, LagBudget? lag = null, bool earlyDrawn = false) {
        if (!loops) {
            return false;
        }
        long due = syncTick + intervalMs;
        long earlyBy = SyncEarlyBy(tick, intervalMs);
        if (earlyBy > 0 && !earlyDrawn && (lag == null || !lag.TryDraw(earlyBy, tick))) {
            return false;
        }
        // An honest loop restarts up to 50 ms past its loopstart (stateskill.cpp:1647) and a sync may come up to the
        // iterations' allowance early; the schedule follows the sync taken, so it may move up by the allowance at
        // each sync and loops shorter than about the allowance are not held. Accepted: an honest client with a short
        // loop never falls behind, and a sync outside a looping motion (the hits reset between target packets) is
        // still refused.
        syncTick = intervalMs > 0 ? Math.Min(tick, due - earlyBy) : tick;
        pointGroupHits.Clear();
        return true;
    }

    // The time a sync at this tick comes before the loop's length (intervalMs, 0 when not known) after the cast or
    // the last sync taken, past the iterations' allowance (Sync).
    public long SyncEarlyBy(long tick, long intervalMs) =>
        intervalMs > 0 ? SkillHitRules.IterationEarlyBy(tick, syncTick + intervalMs) : 0;
}
