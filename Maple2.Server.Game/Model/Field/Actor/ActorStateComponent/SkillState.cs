using System.Numerics;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Model.ActorStateComponent;

public class SkillState {
    private readonly IActor actor;

    public SkillState(IActor actor) {
        this.actor = actor;
    }

    // A GM's mob-attack watch: for a few seconds each attack point of the watched skill reports the actors its
    // range took (debug only, set by the mob-attack command).
    public MobAttackRules.Watch? AttackWatch { get; set; }

    public void SkillCastAttack(SkillRecord cast, byte attackPoint, List<IActor> attackTargets) {
        if (!cast.TrySetAttackPoint(attackPoint)) {
            return;
        }

        SkillMetadataAttack attack = cast.Attack;

        // The actors the attack's range takes, found once: the hit (below) and, for an attack on friends, the aim.
        bool onFriends = NpcFriendlyAim.OnFriends(attack.Range.ApplyTarget);
        Tools.Collision.Prism attackPrism = onFriends
            ? NpcFriendlyAim.GetPrism(attack, actor.Position, actor.Rotation.Z)
            : attack.GetPrism(actor.Position, actor.Rotation.Z);
        var resolvedTargets = new List<IActor>();
        int queryLimit = attack.TargetCount > 0 ? attack.TargetCount : 1;
        // The client never searches for an npc's cast, so its order is the one the client gives a cast it searches for;
        // an attack on friends measures it from its placed area.
        TargetSort sort = onFriends
            ? NpcFriendlyAim.GetTargetSort(attack, actor.Position, actor.Rotation.Z)
            : attack.GetTargetSort(actor.Position, actor.Rotation.Z);
        foreach (IActor target in actor.Field.GetTargets(actor, [attackPrism], attack.Range, queryLimit, sort: sort)) {
            resolvedTargets.Add(target);
        }
        // An attack on friends is aimed at the friends its range takes, not at the npc's battle target (CastTargets
        // gives the hostile one), never at the npc itself, and its records name them (NpcFriendlyAim). The hit keeps
        // the caster an includeCaster range takes.
        if (onFriends) {
            attackTargets = NpcFriendlyAim.Aims<IActor>(resolvedTargets, actor);
        }

        // Region skills that need no hit target (NpcSplashRules). A shot that carries one is aimed first, so the
        // target packet below gives its direction.
        SkillEffectMetadata[] noTarget = attack.Skills.Where(NpcSplashRules.NoTarget).ToArray();
        IReadOnlyList<MagicPath>? paths = null;
        bool flies = attack.MagicPathId != 0
                     && actor.Field.TableMetadata.MagicPathTable.Entries.TryGetValue(attack.MagicPathId, out paths)
                     && paths.Any(NpcSplashRules.Flies);
        if (noTarget.Length > 0 && flies) {
            attackTargets = Aim(attack, paths!, attackTargets);
        }

        // The attack's shots are swept when every path of it flies and sweeps (NpcProjectileRules.Swept).
        bool swept = flies && NpcProjectileRules.Swept(attack.Arrow, paths!);
        // The vibrate objects the area meets, whether or not it hit an actor (FieldManager.VibrateAttack); a swept
        // shot's are those its box passes on its flight (Fire), not the area at the caster. A flying shot that is not
        // swept keeps its hit at the caster, and its box also tags the objects it passes on its flight (FlyTags):
        // the official server sends those from along the flight, a curved one's too (GMS2 50000222 over its arc).
        // Each object is sent once a cast. A cast that can break no object (no broken offence, or a map without
        // objects) flies no tags at all.
        HashSet<int>? tagged = flies && !swept && actor.Field.BreaksAny(attack) ? [] : null;
        if (!swept) {
            actor.Field.VibrateAttack(cast, attackPrism, tagged);
        }
        var shots = new List<(MagicPath Path, IActor? Homing, Vector3 Direction)>();
        List<(MagicPath Path, IActor? Homing, Vector3 Direction)>? tagFlights = null;

        // A Range or Chain arrow bounces on from every first hit (BounceChain, as the client builds it for its own
        // casts; an npc's the server builds). Each object's chain is built once per cast, so the chain a path's
        // target packet draws is the one its hit takes; every chained object takes the attack's hit once, at full
        // damage (the data has no per-bounce rate, and the player path gives none).
        BounceChain.PerCast<IActor>? chain = BounceChain.For<IActor>(attack.Arrow, target => target.ObjectId,
            last => actor.Field.GetBounceTargets(cast, last));
        if (attack.MagicPathId != 0) {
            if (actor.Field.TableMetadata.MagicPathTable.Entries.TryGetValue(attack.MagicPathId, out IReadOnlyList<MagicPath>? magicPaths)) {
                // Each path takes its own target of the list (NpcProjectileRules.PathTargets).
                int[] pathTargets = NpcProjectileRules.PathTargets(magicPaths.Count, attackTargets.Count);
                // The chained records' uids follow the paths' own (2 + path index).
                long chainUid = 2 + magicPaths.Count;
                for (int pathIndex = 0; pathIndex < magicPaths.Count; pathIndex++) {
                    MagicPath path = magicPaths[pathIndex];
                    int targetIndex = pathTargets[pathIndex];
                    IActor? pathTarget = targetIndex >= 0 ? attackTargets[targetIndex] : null;
                    int targetId = 0;

                    // The record names a target the attack's range takes (StateSkill::PickAttackTargets names those
                    // of its range search): the battle target past the range is not named, and the shot flies its path.
                    // A target count may leave the battle target out of the taken ones though the range holds it, so
                    // the area itself is tested too.
                    if (NpcFriendlyAim.NamesTarget(attack.Arrow.NonTarget) && pathTarget != null
                        && (onFriends || resolvedTargets.Contains(pathTarget) || attackPrism.Intersects(SkillUtils.HitShape(pathTarget)))) {
                        targetId = pathTarget.ObjectId;
                    }

                    var targets = new List<TargetRecord>();
                    TargetRecord targetRecord = NpcProjectileRules.PathRecord(pathIndex, targetId);
                    targets.Add(targetRecord);

                    // Only a record that names its target has a hit to bounce from.
                    if (chain != null && targetId != 0) {
                        List<int> chained = chain.Of(pathTarget!).Skip(1).Select(hit => hit.ObjectId).ToList();
                        targets.AddRange(NpcProjectileRules.ChainRecords(targetRecord, chained, chainUid));
                        chainUid += chained.Count;
                    }
                    if (pathTarget != null) {
                        // if attack.direction == 3, use direction to target, if attack.direction == 0, use rotation maybe?
                        cast.Position = actor.Position;
                        // A target on the caster's spot gives no direction: the cast keeps the one it has.
                        Vector3 offset = pathTarget.Position - actor.Position;
                        float length = offset.Length();
                        if (float.IsFinite(length) && length > 1e-3f) {
                            cast.Direction = offset / length;
                        }
                    }

                    actor.Field.Broadcast(SkillDamagePacket.Target(cast, targets));
                    if (AttackWatch is { } aimWatch && aimWatch.SkillId == cast.SkillId && !aimWatch.Expired(Environment.TickCount64)) {
                        aimWatch.ReportAim(attackPoint, pathIndex, targetId != 0 ? pathTarget : null);
                    }

                    // The shot flies in the direction this path's target packet sent.
                    if (swept) {
                        shots.Add((path, targetId != 0 ? pathTarget : null, cast.Direction));
                    } else if (tagged != null && NpcSplashRules.Flies(path)) {
                        // Without a target the shot flies where the caster faces. A shot at a target the attack hits
                        // homes on it and ends there, as a swept shot's (Fire), whether or not its record names it (an
                        // arrow whose nonTarget is 1 names none, yet its shot ends at its hit).
                        bool hits = pathTarget != null && (targetId != 0 || resolvedTargets.Contains(pathTarget));
                        (tagFlights ??= []).Add((path, hits ? pathTarget : null,
                            cast.Direction.LengthSquared() > 1e-6f ? cast.Direction : actor.Transform.FrontAxis));
                    }
                }
            }
        }

        // Apply damage to targets server-side for NPC attacks: the attack range prism's targets (above), so spatial
        // checks are respected.
        if (AttackWatch is { } watch) {
            if (watch.Expired(Environment.TickCount64)) {
                AttackWatch = null;
            } else if (watch.SkillId == cast.SkillId) {
                watch.Report(attackPoint, resolvedTargets);
            }
        }

        NpcSplashRules.Place place = NpcSplashRules.Where(noTarget.Length > 0, flies, resolvedTargets.Count);
        cast.SplashPlaced = place == NpcSplashRules.Place.Landing;
        if (place == NpcSplashRules.Place.Landing) {
            LandSplashes(attack, noTarget, paths!, attackTargets);
        }

        foreach ((MagicPath path, IActor? homing, Vector3 direction) in shots) {
            Fire(cast, path, homing, direction, chain);
        }
        if (tagFlights != null) {
            foreach ((MagicPath path, IActor? homing, Vector3 direction) in tagFlights) {
                FlyTags(cast, path, homing, direction, tagged!);
            }
        }

        // A swept shot hits what it passes (Fire), not the attack range at the caster.
        if (resolvedTargets.Count > 0 && !swept) {
            int limit = attack.TargetCount > 0 ? attack.TargetCount : 1;
            List<IActor> firsts = resolvedTargets.Take(limit).ToList();
            foreach (IActor target in chain != null ? chain.Hits(firsts) : firsts) {
                cast.Targets.TryAdd(target.ObjectId, target);
            }

            // Reuse existing pipeline to calculate and broadcast damage/effects
            actor.TargetAttack(cast);
        }
    }

    // The actors the attack's shots are aimed at, one per path: the npc's own targets the first flying path
    // reaches, then the nearest other actors of the attack's target kind it reaches (chosen here). The npc itself
    // is never an aim.
    private List<IActor> Aim(SkillMetadataAttack attack, IReadOnlyList<MagicPath> paths, List<IActor> attackTargets) {
        MagicPath path = paths.First(NpcSplashRules.Flies);
        Vector3 from = actor.Position;
        List<IActor> aims = attackTargets
            .Where(target => target.ObjectId != actor.ObjectId && NpcSplashRules.Reaches(target.Position, from, path))
            .ToList();
        if (aims.Count >= paths.Count) {
            return aims;
        }

        float low = MathF.Min(0, path.ControlEndOffsetValue.Z) - AimHeight;
        var prism = new Tools.Collision.Prism(new Tools.Collision.Circle(new Vector2(from.X, from.Y), path.Distance + NpcSplashRules.AimSlack),
            from.Z + low, MathF.Abs(path.ControlEndOffsetValue.Z) + 2 * AimHeight);
        IEnumerable<IActor> pool = actor.Field.GetTargets(actor, [prism], attack.Range, int.MaxValue, aims)
            .Where(target => target.ObjectId != actor.ObjectId);
        aims.AddRange(NpcSplashRules.Aims(pool, target => target.Position, from, path).Take(paths.Count - aims.Count));
        return aims;
    }

    // One region per flying path: on the cell of the actor the shot is aimed at, else at the path's end.
    private void LandSplashes(SkillMetadataAttack attack, SkillEffectMetadata[] effects, IReadOnlyList<MagicPath> paths, List<IActor> aims) {
        Vector3 from = actor.Position;
        Vector3 rotation = actor.Rotation;
        IActor caster = actor;
        FieldManager field = actor.Field;
        int index = 0;
        foreach (MagicPath path in paths) {
            if (!NpcSplashRules.Flies(path)) {
                index++;
                continue;
            }

            Vector3 point = aims.Count > index
                ? NpcSplashRules.LandPoint(aims[index].Position)
                : NpcSplashRules.EndPoint(from, rotation, path);
            index++;
            field.Scheduler.Schedule(() => {
                // With a cube magic path the region covers its cells around the landing (NpcRegionPoints).
                Vector3[] points = field.NpcRegionPoints(attack, point, rotation);
                if (points.Length == 0) {
                    return;
                }
                foreach (SkillEffectMetadata effect in effects) {
                    field.AddSkill(caster, effect, points, rotation);
                }
            }, NpcSplashRules.Flight(from, point, path));
        }
    }

    // Flies one shot along a straight path and hits the actors its arrow box sweeps (NpcProjectileRules), with a
    // copy of the cast as it is now, so a later attack point of the cast does not change it.
    private void Fire(SkillRecord cast, MagicPath path, IActor? homing, Vector3 direction, BounceChain.PerCast<IActor>? chain) {
        var shot = new SkillRecord(cast.Metadata, cast.CastUid, actor) {
            TargetUid = cast.TargetUid,
            ServerTick = cast.ServerTick,
            Position = cast.Position,
            CastPosition = cast.CastPosition,
            SentPosition = cast.SentPosition,
            Direction = direction,
            Rotation = cast.Rotation,
            SplashPlaced = cast.SplashPlaced,
        };
        if (!shot.TrySetMotionPoint(cast.MotionPoint) || !shot.TrySetAttackPoint(cast.AttackPoint)) {
            return;
        }

        SkillMetadataAttack attack = shot.Attack;
        SkillMetadataArrow arrow = attack.Arrow;
        FieldManager field = actor.Field;
        Vector3 forward = NpcProjectileRules.Forward(direction, path);
        Vector3 start = NpcProjectileRules.Start(actor.Position, forward, path);
        Vector3 end = homing != null
            ? NpcProjectileRules.AimPoint(homing.Position, SkillUtils.HitHeight(homing))
            : NpcProjectileRules.End(start, forward, path);
        var flight = new NpcProjectileRules.Flight(start, end, path, homing != null);
        var hits = new NpcProjectileRules.Hits(arrow, path);
        var hitActors = new Dictionary<int, IActor>();
        HashSet<int>? vibrated = null;

        void Tick() {
            // The shot flies on when the caster dies or leaves (chosen here); it ends with the field.
            Vector3? aim = null;
            if (homing != null) {
                if (homing.IsDead) {
                    homing = null;
                } else {
                    aim = NpcProjectileRules.AimPoint(homing.Position, SkillUtils.HitHeight(homing));
                }
            }
            if (flight.Next(aim) is not { } step) {
                return;
            }
            (Vector3 from, Vector3 next, bool arrived) = step;

            IReadOnlySet<int> excluded = hits.Excluded(flight.ElapsedMs);
            Tools.Collision.Prism box = NpcProjectileRules.SweepBox(from, next, forward, arrow);
            field.VibrateSweep(shot, box, ref vibrated);
            Vector3 travel = next - from;
            Vector3 facing = travel.LengthSquared() > 1e-6f ? Vector3.Normalize(travel) : forward;
            List<IActor> found = field.GetStepTargets(actor, NpcProjectileRules.QueryBox(box), attack.Range,
                target => !excluded.Contains(target.ObjectId) && NpcProjectileRules.StepTouches(box, target),
                NpcProjectileRules.StepSort(attack, from, facing));
            foreach (IActor target in found) {
                hitActors[target.ObjectId] = target;
            }
            List<int> hit = hits.Take(found.Select(target => target.ObjectId).ToList(), arrived);

            if (hit.Count > 0) {
                shot.Targets.Clear();
                // A bouncing shot's hit bounces on from where it hit (chain); a chained object that died since the
                // chain was drawn takes no hit.
                List<IActor> firsts = hit.Select(id => hitActors[id]).ToList();
                foreach (IActor target in chain != null ? chain.Hits(firsts, target => target.IsDead) : firsts) {
                    shot.Targets.TryAdd(target.ObjectId, target);
                }
                shot.ImpactPosition = next;
                actor.TargetAttack(shot);
            }

            if (!flight.Ended && !hits.Done) {
                field.Scheduler.Schedule(Tick, NpcProjectileRules.Step);
            }
        }

        // The shot spawns at the delay and first moves one step later.
        field.Scheduler.Schedule(Tick, NpcProjectileRules.Delay(path) + NpcProjectileRules.Step);
    }

    // The flight of a shot that is not swept (its hit stays at the caster): its arrow box sends Vibrate to the
    // objects it passes, one step at a time as a swept shot's (Fire), along its curve when the path has one
    // (NpcProjectileRules.Flight), and skips those the cast already sent (tagged). A shot whose record names its
    // target (homing) flies to the target's aim point, followed each step, and ends there, as a swept one's (Fire):
    // the official server sends nothing past it (GMS2 50000222: each shot's objects end at its hit point).
    private void FlyTags(SkillRecord cast, MagicPath path, IActor? homing, Vector3 direction, HashSet<int> tagged) {
        FieldManager field = actor.Field;
        SkillMetadataArrow arrow = cast.Attack.Arrow;
        Vector3 forward = NpcProjectileRules.Forward(direction, path);
        Vector3 start = NpcProjectileRules.Start(actor.Position, forward, path);
        Vector3 end = homing != null
            ? NpcProjectileRules.AimPoint(homing.Position, SkillUtils.HitHeight(homing))
            : NpcProjectileRules.End(start, forward, path);
        var flight = new NpcProjectileRules.Flight(start, end, path, homing != null);

        void Tick() {
            Vector3? aim = null;
            if (homing != null) {
                if (homing.IsDead) {
                    homing = null;
                } else {
                    aim = NpcProjectileRules.AimPoint(homing.Position, SkillUtils.HitHeight(homing));
                }
            }
            if (flight.Next(aim) is not { } step) {
                return;
            }
            HashSet<int>? sent = tagged;
            field.VibrateSweep(cast, NpcProjectileRules.SweepBox(step.From, step.To, forward, arrow), ref sent);
            if (!flight.Ended) {
                field.Scheduler.Schedule(Tick, NpcProjectileRules.Step);
            }
        }

        field.Scheduler.Schedule(Tick, NpcProjectileRules.Delay(path) + NpcProjectileRules.Step);
    }

    // The height band above and below the shot's start and end an aim is looked for in: chosen here.
    private const float AimHeight = 300f;
}
