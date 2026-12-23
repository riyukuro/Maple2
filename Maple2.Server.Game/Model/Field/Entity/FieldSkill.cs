using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using Maple2.Tools.Extensions;
using Serilog;

namespace Maple2.Server.Game.Model;

public enum SkillSource {
    Region,
    Cube,
}

public class FieldSkill : FieldEntity<SkillMetadata> {
    public IActor Caster { get; init; }
    public SkillSource Source { get; init; } = SkillSource.Region;
    public int Interval { get; }
    public int FireCount { get; private set; }
    public bool Enabled => FireCount > 0 || NextTick <= endTick || Field.FieldTick <= endTick;
    public bool Active { get; private set; } = true;
    public int TriggerId { get; init; }

    public readonly Vector3[] Points;
    public readonly bool UseDirection;
    // The end of the region's life; once it is spent, the tick it is taken off the field at (Spend).
    private long endTick;
    // How long it stands after its last fire (SplashTiming.Linger), and whether it stays when the npc that placed it
    // leaves the field (the row's independent).
    private readonly long linger = SplashTiming.LingerMs;
    private readonly bool independent;
    // It fires no more and only waits to be taken off the field.
    public bool Spent { get; private set; }
    // The time between two fires, and whether the second fire is due with the first (SplashTiming.SecondAtOnce).
    private readonly int spacing;
    private bool secondAtOnce;
    public long NextTick { get; private set; }
    // Fires on the field's next update instead of one interval after it is placed.
    public bool FiresAtOnce {
        init {
            if (value) {
                NextTick = Field.FieldTick;
            }
        }
    }
    // A region of a skill that fires only when made to (OnlyManualActiveSplash): it never fires on its own, and the
    // caster's attacks that name it (SplashActiveSkillIds) fire it through Invoke.
    public bool ManualOnly { get; }
    // A region that fires only once something enters it (onlySensingActive): it ends once its fires are spent, or
    // once its life is over, fires left or not. A region with a sensor and without that flag also fires when something
    // enters it, and at its own time (forceTick) when no one came.
    private readonly bool sensing;
    // A player's region that ends when its caster leaves the skill state (dependOnCasterState, SkillCastRules.HoldsRegions).
    private readonly FieldPlayer? holder;
    // The cast it was placed by, and since when a fire of it waits for its caster to be back in the skill state.
    private readonly long holderCastUid;
    private long? waitsSince;
    // Its first fire comes as it is placed, whatever the caster does by then: a region path packet comes up to 0.3 s
    // after the cast's cancel, and KMS2 regions of 10400122 (one fire) placed that late still hit.
    private bool firesOnPlace;
    // The first fire's tick the placement packet names: the row's own time, though the sensor may bring it forward. A
    // player who enters once the region is spent is told of its last fire.
    private long? ownTick;
    public long FirstTick => ownTick ?? NextTick;
    // The region's prisms per motion and attack, made on its first look or fire: a sensing region looks on every field
    // update, one of many fires fires every 100 ms, and the region does not move.
    private Prism[][][]? prisms;
    // The skill's sensor (SkillMetadataSensor): the range the region looks in, and its prisms made on the first look.
    private readonly SkillMetadataSensor? sensor;
    private SkillMetadataRange? sensorRange;
    private Prism[]? sensorPrisms;
    // When a sensing region with sensorForceInvokeByInterval fires though no one came, and whether its fire is owed:
    // a fire the sensor has started is not dropped by the region's life ending before it.
    private readonly long forceTick = long.MaxValue;
    private bool owed;
    private readonly int invokeCoolTick;
    private long nextInvokeTick;
    private readonly ILogger logger = Log.ForContext<FieldSkill>();

    // How many tags each attack of the region's fires has placed, and how many of them each vibrate object has taken
    // (VibrateHandler): a tag sends once per object it meets.
    private readonly Dictionary<(byte MotionPoint, byte AttackPoint), int> tags = new();
    private readonly Dictionary<(string EntityId, byte MotionPoint, byte AttackPoint), int> vibrates = new();

    // The tags one fire of an attack places: one, or for a bouncing attack one per bounce target its SkillDamage
    // Target packet lists, each with its own entered set (at least one, never fewer than the client may send).
    public static int FireTags(bool bounce, int targetRecords) => bounce ? Math.Max(1, targetRecords) : 1;

    // Counts a fire's tags of an attack.
    public void AddTags(byte motionPoint, byte attackPoint, int count) {
        lock (vibrates) {
            tags.TryGetValue((motionPoint, attackPoint), out int placed);
            tags[(motionPoint, attackPoint)] = placed + count;
        }
    }

    // Takes one of the attack's tags for the vibrate object, false when each tag placed has already sent for it.
    public bool TakeVibrate(string entityId, byte motionPoint, byte attackPoint) {
        lock (vibrates) {
            tags.TryGetValue((motionPoint, attackPoint), out int placed);
            vibrates.TryGetValue((entityId, motionPoint, attackPoint), out int taken);
            if (taken >= placed) {
                return false;
            }
            vibrates[(entityId, motionPoint, attackPoint)] = taken + 1;
            return true;
        }
    }

    // The point a cube skill's tile packets give: one block below the cube (SplashTiming.TilePoint).
    public Vector3 CubePosition { get; init; }

    // The placed cube that casts a home trap's skill, 0 for a map's cube skill: its tile packets name it.
    public long CubeUid { get; init; }
    // Who a home trap's attack hits (HomeTraps.Targets) in place of the field's search.
    public Func<Prism[], SkillMetadataAttack, IEnumerable<IActor>>? OwnTargets { get; init; }

    // The point a region's hit on a target at a position comes from and the direction from there to the target, as
    // its packet sends them (the cube's position for a cube skill, else the region's nearest point). The target's
    // damage record takes them (DamageRecord.RegionFire), and the npc's push reads them from there.
    public (Vector3 Position, Vector3 Direction) Fire(Vector3 target) {
        Vector3 point = Source == SkillSource.Cube ? CubePosition : SplashTiming.FirePoint(Points, target, Position);
        return (point, SplashTiming.FireDirection(point, target));
    }

    // The damage record of one of the region's attacks.
    internal DamageRecord Damage(SkillRecord record, SkillMetadataAttack attack, long targetUid = 0) {
        return new DamageRecord(record.Metadata, attack) {
            TargetUid = targetUid,
            CasterId = Caster.ObjectId, // the attacking actor; OwnerId stays the region id the client finds the region by
            OwnerId = ObjectId,
            SkillId = Value.Id,
            Level = Value.Level,
            MotionPoint = record.MotionPoint,
            AttackPoint = record.AttackPoint,
            Position = Position,
            Direction = Rotation,
            RegionFire = Fire,
        };
    }

    private void BroadcastDamage(DamageRecord record) {
        if (Source != SkillSource.Cube) {
            Field.Broadcast(SkillDamagePacket.Region(record));
            return;
        }

        foreach (DamageRecordTarget target in record.Targets.Values) {
            Field.Broadcast(SkillDamagePacket.Tile(record.SkillId, record.Level,
                new SkillDamagePacket.RegionTarget(target.ObjectId, target.Position, target.Direction, target.Damage, target.HealthTaken), CubeUid));
        }
    }

    public FieldSkill(FieldManager field, int objectId, IActor caster,
                      SkillMetadata value, int interval, params Vector3[] points) : base(field, objectId, value) {
        Caster = caster;
        Points = points;
        Interval = interval;
        spacing = interval > 0 ? interval : SplashTiming.FireStep;
        FireCount = int.MaxValue;
        NextTick = Field.FieldTick + interval;
    }

    public FieldSkill(FieldManager field, int objectId, IActor caster,
                      SkillMetadata value, int interval, int fireCount, params Vector3[] points) : base(field, objectId, value) {
        Caster = caster;
        Points = points;
        Interval = interval;
        spacing = interval > 0 ? interval : SplashTiming.FireStep;
        FireCount = fireCount;
        NextTick = Field.FieldTick + interval;
    }

    // TODO: check if duration of field skill is correct.
    // Example: Heaven's Wrath says duration is 20s but it's lasting ~22s (Probably the splash.Delay being added to the endTick).
    public FieldSkill(FieldManager field, int objectId, IActor caster,
                      SkillMetadata value, int fireCount, SkillEffectMetadataSplash splash, params Vector3[] points) : base(field, objectId, value) {
        Caster = caster;
        Points = points;
        Interval = splash.Interval;
        spacing = SplashTiming.Spacing(splash.Interval);
        secondAtOnce = SplashTiming.SecondAtOnce(splash.ImmediateActive, splash.Interval, fireCount);
        FireCount = fireCount;
        UseDirection = splash.UseDirection;
        holder = splash.DependOnCasterState ? caster as FieldPlayer : null;
        holderCastUid = holder?.LastCastUid ?? 0;
        firesOnPlace = splash.ImmediateActive;
        linger = SplashTiming.Linger(splash.RemoveDelay);
        independent = splash.Independent;

        long baseTick = Field.FieldTick;
        NextTick = baseTick + SplashTiming.FirstFire(splash.ImmediateActive, splash.OnlySensingActive, splash.Delay, splash.Interval);
        endTick = baseTick + SplashTiming.LastFire(splash.ImmediateActive, splash.Delay, splash.Interval, fireCount) + splash.RemoveDelay;
        if (splash.OnlySensingActive) {
            FireCount = Math.Max(1, fireCount);
            sensor = value.Data.Sensor;
            NextTick = baseTick + (sensor?.StartDelay ?? 0);
            endTick = baseTick + SplashTiming.SensingLife(splash.Delay, splash.Interval, splash.RemoveDelay, FireCount);
            if (sensor is { ForceInvokeByInterval: true } && splash.Interval > 0) {
                forceTick = baseTick + SplashTiming.ForcedFire(sensor.StartDelay, splash.Delay, splash.Interval);
            }
            Active = false;
            sensing = true;
        } else if (value.Data.Sensor != null && !splash.ImmediateActive) {
            // In both games' packets such a region fires as soon as someone comes: 50100161 (delay 99999000) after 0.7 to
            // 0.8 s (4 of 4), 50100864 (the same delay) 4 times of 8 and 50002219/50002207 (delay 300000) 4 of 4, each on
            // a target; 50100730 (delay 23000) and 60300013 (15000) fire at their own time when no one does.
            sensor = value.Data.Sensor;
            ownTick = NextTick;
            forceTick = Math.Max(NextTick, baseTick + sensor.StartDelay);
            NextTick = baseTick + sensor.StartDelay;
            Active = false;
            sensing = true;
        }
        if (value.Data.OnlyManualActiveSplash) {
            SkillMetadataMotionProperty? motion = value.Data.Motions.FirstOrDefault()?.MotionProperty;
            ManualOnly = true;
            Active = true;
            // It fires only through Invoke, so its fire count never runs down: its life alone ends it.
            FireCount = 0;
            NextTick = long.MaxValue;
            endTick = baseTick + (motion?.SplashLifeTick ?? 0);
            invokeCoolTick = motion?.SplashInvokeCoolTick ?? 0;
            nextInvokeTick = baseTick;
        }
    }

    // The npc that placed the region left the field: the region fires no more and goes LingerMs later. In packets no
    // region fires after its npc was taken away, though it still does while the npc lies dead: an area 99999731 (240
    // fires) stops with its npc after 159, eight areas of 60200012 (delay up to 4500) go with their npc before they
    // fire. Chosen here: a region of an independent row stays (KR 50003121, 50003241, 50003242 and 90000603; no
    // packets show one).
    public void CasterLeft() {
        if (independent) {
            return;
        }
        long gone = Field.FieldTick + SplashTiming.LingerMs;
        Spend(Spent ? Math.Min(endTick, gone) : gone);
    }

    // The player whose skill state the region depends on left the field: it goes as an npc's does.
    public void HolderLeft(FieldPlayer player) {
        if (holder == player) {
            CasterLeft();
        }
    }

    // The region fires no more and is taken off the field after the tick.
    private void Spend(long removeAfter) {
        Spent = true;
        ownTick ??= Field.FieldTick;
        FireCount = 0;
        NextTick = long.MaxValue;
        endTick = removeAfter;
    }

    // Fires a region that fires only when made to, once, unless it is gone or its invoke cool time has not passed.
    public bool Invoke() {
        long now = Field.FieldTick;
        if (!ManualOnly || Spent || !SplashTiming.CanInvoke(now, endTick, nextInvokeTick)) {
            return false;
        }
        nextInvokeTick = now + invokeCoolTick;
        Fire();
        return true;
    }

    public override void Update(long tickCount) {
        if (!Enabled) {
            Field.RemoveSkill(ObjectId);
            return;
        }

        if (tickCount < NextTick) {
            return;
        }

        // Looked at when a fire is due, as the original does: after the caster left the skill state no fire follows and
        // the region goes LingerMs later. In GMS2 packets it goes about 0.2 s after the fire that does not come, and a
        // caster whose next cast comes in that time (a step between two casts) keeps it: the due fire comes with the
        // cast (regions of 10900156 and 10900154 due at 200 fire at 217, 224, 234 and 306, as their caster is back).
        // With its fires spent (NextTick at its maximum) it stays for its removeDelay.
        if (holder != null && !firesOnPlace && !holder.HoldsRegion(holderCastUid)) {
            waitsSince ??= tickCount;
            if (tickCount - waitsSince >= SplashTiming.LingerMs) {
                Field.RemoveSkill(ObjectId);
            }
            return;
        }
        waitsSince = null;
        firesOnPlace = false;

        // Check Activation for OnlySensingActive
        if (!Active) {
            if (tickCount >= forceTick) {
                Active = true;
                owed = true;
                NextTick = tickCount;
                goto activated;
            }
            if (tickCount > endTick) {
                // No one came: it goes now.
                Spend(tickCount - 1);
                return;
            }
            if (sensor != null) {
                sensorRange ??= SensorRange(sensor, Value.Data.Motions);
                sensorPrisms ??= SensorPrisms(sensorRange);
                if (Field.GetTargets(Caster, sensorPrisms, sensorRange, 1).Any()) {
                    Active = true;
                    // Its first fire follows sensorSplashStartDelay after the look that found the target, and its
                    // fires every Interval from there.
                    NextTick = tickCount + sensor.SplashStartDelay;
                    if (sensor.SplashStartDelay > 0) {
                        owed = true;
                        return;
                    }
                    goto activated;
                }
                NextTick = tickCount + 1;
                return;
            }
            prisms ??= RegionPrisms();
            SkillMetadataMotion[] motions = Value.Data.Motions;
            for (int m = 0; m < motions.Length; m++) {
                SkillMetadataAttack[] attacks = motions[m].Attacks;
                for (int a = 0; a < attacks.Length; a++) {
                    SkillMetadataAttack attack = attacks[a];
                    if (Field.GetTargets(Caster, prisms[m][a], attack.Range, attack.TargetCount).Any()) {
                        Active = true;
                        // Its fires follow every Interval from the one that found the target.
                        NextTick = tickCount;
                        goto activated;
                    }
                }
            }

            // Not reached yet: it looks again on the field's next update until its life ends, and a look that finds
            // no one takes none of its fires.
            NextTick = tickCount + 1;
            return;
        }

    activated:
        // A sensing region's fires end with its life, fires left or not: Mesla Coil 10600262 (30 fires, 15 s) found
        // at 14 s fires twice more, not 30 times.
        if (sensing && tickCount > endTick && !owed) {
            Spend(tickCount - 1);
            return;
        }
        owed = false;
        Fire();
        if (Interval == 0 && FireCount == int.MaxValue) {
            FireCount = 0;
        } else if (secondAtOnce) {
            // NextTick stays: the second fire goes out on the field's next update.
            secondAtOnce = false;
            FireCount--;
        } else {
            if (FireCount != int.MaxValue) {
                FireCount--;
            }

            bool hitch = FireCount != int.MaxValue && tickCount - NextTick < SplashTiming.HitchMs;
            NextTick += spacing;
            // Fires owed from ticks the field did not run (an empty field stops its updates) are dropped, not sent
            // one per frame when it runs again: KMS2 sends a map region's fires at least 500 ms apart. Chosen here:
            // the region keeps its rhythm, and a region of a few fires spends the dropped ones, so it ends when it
            // would have.
            if (NextTick <= tickCount && hitch) {
                NextTick = tickCount + spacing;
            } else if (NextTick <= tickCount) {
                long missed = (tickCount - NextTick) / spacing + 1;
                NextTick += missed * spacing;
                if (FireCount != int.MaxValue) {
                    FireCount -= (int) Math.Min(missed, FireCount);
                }
            }
        }

        // Its last fire is out: it stands a little longer, a sensing region too, whatever is left of its life.
        if (FireCount <= 0) {
            Spend(tickCount + linger);
        }
    }

    // The range the sensor looks in: its shape, includeCaster and buff filters, for the target kinds its region's
    // attacks hit. Chosen here (the client never reads the sensor): the sensor's own kind is 0 on Ice Cream Time
    // 10300193 (attacks hostile) and friendly on a pet snare 93000002 (attacks hungry mobs) and on Mesla Coil 10600262
    // (attacks hostile), so a snare that took its kind would fire on its player at once, not on a pet coming near.
    private static SkillMetadataRange SensorRange(SkillMetadataSensor sensor, SkillMetadataMotion[] motions) {
        ApplyTargetType kinds = ApplyTargetType.None;
        foreach (SkillMetadataAttack attack in motions.SelectMany(motion => motion.Attacks)) {
            kinds |= attack.Range.ApplyTarget;
        }
        return kinds == ApplyTargetType.None ? sensor.Range : sensor.Range with { ApplyTarget = kinds };
    }

    private Prism[] SensorPrisms(SkillMetadataRange range) {
        float skillAngle = UseDirection ? Rotation.Z : 0;
        return Points.Select(point => range.GetPrism(point + range.RangeOffset, skillAngle + range.RotateZDegree, range.ApplyTarget, placed: false)).ToArray();
    }

    private Prism[][][] RegionPrisms() {
        float skillAngle = UseDirection ? Rotation.Z : 0;
        return Value.Data.Motions
            .Select(motion => motion.Attacks
                .Select(attack => Points.Select(point => attack.GetRegionPrism(point, skillAngle)).ToArray())
                .ToArray())
            .ToArray();
    }

    private void Fire() {
        // TODO: These are buffs? seems irrelevant to FieldSkill?
        // foreach (SkillEffectMetadata skill in Value.Data.Skills) {
        //     if (skill.Condition != null) {
        //         ConditionSkill(Field.Players.Values, skill);
        //     } else if (skill.Splash != null) {
        //         SplashSkill(skill);
        //     }
        // }

        var record = new SkillRecord(Value, 0, Caster) {
            TargetUid = (long) ObjectId << 32,
            Position = Position,
            Rotation = Rotation,
        };
        for (byte i = 0; record.TrySetMotionPoint(i); i++) {
            for (byte j = 0; record.TrySetAttackPoint(j); j++) {
                SkillMetadataAttack attack = record.Attack;
                record.TargetUid++;
                DamageRecord damage = Damage(record, attack);
                var targetRecords = new List<TargetRecord>();
                if (BounceChain.PicksAround(attack.Arrow.BounceType)) {
                    FireChain(record, attack, damage);
                } else if (NpcProjectileRules.Pierces(attack.Arrow)
                           && Field.TableMetadata.MagicPathTable.Entries.TryGetValue(attack.MagicPathId, out IReadOnlyList<MagicPath>? paths)
                           && NpcProjectileRules.Swept(attack.Arrow, paths)) {
                    FirePiercing(record, attack, damage, paths);
                } else {
                    prisms ??= RegionPrisms();
                    Prism[] area = prisms[i][j];
                    IActor[] targets = (OwnTargets?.Invoke(area, attack)
                                        ?? Field.GetTargets(Caster, area, attack.Range, attack.TargetCount)).ToArray();
                    // if (targets.Length > 0) {
                    //     logger.Debug("[{Tick}] {ObjectId}:{AttackPoint} Targeting: {Count}/{Limit} {Type}",
                    //         NextTick, ObjectId, attack.Point, targets.Length, attack.TargetCount, attack.Range.ApplyTarget);
                    //     foreach (IActor target in targets) {
                    //         logger.Debug("- {Id} @ {Position}", target.ObjectId, target.Position);
                    //     }
                    // }
                    // else if (Caster.ObjectId != 0) { // Not Ms2RegionSkill
                    //     logger.Debug("[{Tick}] {ObjectId}:{AttackPoint} has {Count}/{Limit} {Type}",
                    //         NextTick, ObjectId, attack.Point, 0, attack.TargetCount, attack.Range.ApplyTarget);
                    //     logger.Debug("{Range}", attack.Range);
                    //     foreach (Prism prism in area) {
                    //         logger.Debug("- {Prism}", prism);
                    //     }
                    // }

                    AddTags(i, j, FireTags(bounce: false, targetRecords.Count));
                    if (Caster is not FieldPlayer) {
                        Field.VibrateRegion(damage, area);
                    }
                    foreach (IActor target in targets) {
                        target.ApplyDamage(Caster, damage, attack);
                        // TODO: Set PrevUid?
                        targetRecords.Add(new TargetRecord {
                            Uid = (long) ObjectId << 32 | (uint) targetRecords.Count,
                            TargetId = target.ObjectId,
                            Index = (byte) targetRecords.Count,
                        });
                    }
                    (bool sendTargets, bool sendDamage) = SplashTiming.FirePackets(Source == SkillSource.Cube, targetRecords.Count);
                    if (sendTargets) {
                        Field.Broadcast(SkillDamagePacket.Target(record, targetRecords));
                    }
                    if (sendDamage) {
                        BroadcastDamage(damage);
                    }

                    Caster.ApplyEffects(attack.SkillsOnDamage, Caster, damage, targets: targets);
                    Caster.ApplyEffects(attack.Skills, Caster, Caster, skillId: Value.Id, targets: targets);
                }

                if (attack.Skills.Any(effect => effect.Splash != null)) {
                    Field.AddSkill(record);
                }
            }
        }
    }

    // One hit of a bouncing shot: the target, the record of the target packet it answers, when the shot arrives, the
    // point it comes from, and whether the target was dead (a corpse) when it was chosen.
    private readonly record struct ChainHit(IActor Target, long Uid, TimeSpan Arrival, Vector3 From, bool Dead);

    // A bouncing attack (Range and Chain), as the official server sends it (Storm Whip 10900226): the target packet
    // with the first hit and its bounces, linked, an object coming back when the chain starts again, or one record
    // without a target when no one is in reach; the region packet without a target; then, as the shot arrives, one
    // damage packet for each object, from the region's caster, naming the first record of the object. The chain is the
    // client's (BounceChain). The effects are given once, for all the objects hit, after the last hit.
    private void FireChain(SkillRecord record, SkillMetadataAttack attack, DamageRecord damage) {
        float skillAngle = UseDirection ? Rotation.Z : 0;
        Prism[] prisms = Points.Select(point => attack.GetRegionPrism(point, skillAngle)).ToArray();
        IActor[] firsts = Field.GetTargets(Caster, prisms, attack.Range, attack.TargetCount, sort: attack.GetTargetSort(Position, skillAngle)).ToArray();
        BounceChain.PerCast<IActor>? chains = BounceChain.For<IActor>(attack.Arrow, target => target.ObjectId, last => Field.GetBounceTargets(record, last));
        MagicPath? path = Field.TableMetadata.MagicPathTable.Entries.TryGetValue(attack.MagicPathId, out IReadOnlyList<MagicPath>? paths)
            ? paths.FirstOrDefault() : null;

        var targetRecords = new List<TargetRecord>();
        var hits = new List<ChainHit>();
        var seen = new HashSet<int>();
        foreach (IActor first in firsts) {
            TimeSpan arrival = path != null ? NpcProjectileRules.Delay(path) : TimeSpan.Zero;
            Vector3 from = Position;
            long prevUid = 0;
            byte bounce = 0;
            foreach (IActor target in chains?.Of(first) ?? [first]) {
                if (path != null) {
                    arrival += NpcSplashRules.Flight(from, target.Position, path);
                }
                long uid = ++record.TargetUid;
                targetRecords.Add(new TargetRecord {
                    PrevUid = prevUid,
                    Uid = uid,
                    TargetId = target.ObjectId,
                    Index = bounce++,
                });
                if (seen.Add(target.ObjectId)) {
                    hits.Add(new ChainHit(target, uid, arrival, from, target.IsDead));
                }
                from = target.Position;
                prevUid = uid;
            }
        }
        if (targetRecords.Count == 0) {
            targetRecords.Add(new TargetRecord { Uid = ++record.TargetUid });
        }

        AddTags(record.MotionPoint, record.AttackPoint, FireTags(bounce: true, targetRecords.Count));
        Field.Broadcast(SkillDamagePacket.Target(record, targetRecords));
        BroadcastDamage(damage);

        // Each hit's record is made now: the cast's record moves on to the skill's next attack.
        var pending = new Queue<(ChainHit Hit, DamageRecord Damage)>(hits
            .OrderBy(hit => hit.Arrival)
            .Select(hit => (hit, Damage(record, attack, hit.Uid))));
        var struck = new List<IActor>();
        Run(TimeSpan.Zero);
        return;

        void Run(TimeSpan now) {
            while (pending.TryPeek(out (ChainHit Hit, DamageRecord Damage) next)) {
                if (next.Hit.Arrival > now) {
                    Field.Scheduler.Schedule(() => Run(next.Hit.Arrival), next.Hit.Arrival - now);
                    return;
                }
                pending.Dequeue();
                Strike(next.Hit, next.Damage);
            }

            IActor[] targets = struck.ToArray();
            Caster.ApplyEffects(attack.SkillsOnDamage, Caster, damage, targets: targets);
            Caster.ApplyEffects(attack.Skills, Caster, Caster, skillId: Value.Id, targets: targets);
        }

        void Strike(ChainHit hit, DamageRecord record) {
            IActor target = hit.Target;
            // One that died or left since the shot was drawn takes no hit.
            if (target.IsDead && !hit.Dead || target.Field != Field) {
                return;
            }
            record.Position = target.Position;
            record.Direction = default;
            // The push comes from where the shot came from: the region, or the object it bounced off.
            record.RegionFire = position => (hit.From, SplashTiming.FireDirection(hit.From, position));
            target.ApplyDamage(Caster, record, attack);
            struck.Add(target);
            // The effects look up what each target took in the fire's own record.
            if (record.Targets.TryGetValue(target.ObjectId, out DamageRecordTarget? taken)) {
                damage.Targets.TryAdd(target.ObjectId, taken);
                Field.Broadcast(SkillDamagePacket.Damage(record));
            }
        }
    }

    // A piercing attack (Pierce and Boomerang) flies along its magic paths from the region, the way the region faces,
    // and hits what its box passes, as a caster's own piercing shot does (NpcProjectileRules, SkillState): an object
    // once, or again after each piercingAttackInterval of the path. The target packet names the paths and no target,
    // as the official server sends it (60128001: three records, target 0); the region packet names none either.
    private void FirePiercing(SkillRecord record, SkillMetadataAttack attack, DamageRecord damage, IReadOnlyList<MagicPath> paths) {
        var targetRecords = new List<TargetRecord>();
        for (int i = 0; i < paths.Count; i++) {
            targetRecords.Add(new TargetRecord { Uid = ++record.TargetUid, Unknown = (byte) i });
        }
        AddTags(record.MotionPoint, record.AttackPoint, FireTags(bounce: true, targetRecords.Count));
        Field.Broadcast(SkillDamagePacket.Target(record, targetRecords));
        BroadcastDamage(damage);

        Vector3 direction = UseDirection ? Vector3.UnitY.Rotate(new Vector3(0, 0, Rotation.Z)) : Vector3.UnitY;
        for (int i = 0; i < paths.Count; i++) {
            Fly(record, attack, paths[i], targetRecords[i].Uid, direction);
        }
    }

    private void Fly(SkillRecord record, SkillMetadataAttack attack, MagicPath path, long uid, Vector3 direction) {
        var shot = new SkillRecord(Value, 0, Caster) {
            TargetUid = uid,
            Position = Position,
            Rotation = Rotation,
        };
        if (!shot.TrySetMotionPoint(record.MotionPoint) || !shot.TrySetAttackPoint(record.AttackPoint)) {
            return;
        }

        SkillMetadataArrow arrow = attack.Arrow;
        Vector3 forward = NpcProjectileRules.Forward(direction, path);
        Vector3 start = NpcProjectileRules.Start(Position, forward, path);
        var flight = new NpcProjectileRules.Flight(start, NpcProjectileRules.End(start, forward, path), path, homes: false);
        var hits = new NpcProjectileRules.Hits(arrow, path);
        HashSet<int>? vibrated = null;
        // The shot spawns at the delay and first moves one step later.
        Field.Scheduler.Schedule(Tick, NpcProjectileRules.Delay(path) + NpcProjectileRules.Step);
        return;

        void Tick() {
            if (flight.Next(null) is not { } step) {
                return;
            }
            (Vector3 from, Vector3 next, bool arrived) = step;

            IReadOnlySet<int> excluded = hits.Excluded(flight.ElapsedMs);
            Prism box = NpcProjectileRules.SweepBox(from, next, forward, arrow);
            // A player's region the client tags itself (VibrateHandler).
            if (Caster is not FieldPlayer) {
                Field.VibrateSweep(shot, box, ref vibrated);
            }
            Vector3 travel = next - from;
            Vector3 facing = travel.LengthSquared() > 1e-6f ? Vector3.Normalize(travel) : forward;
            List<IActor> found = Field.GetStepTargets(Caster, NpcProjectileRules.QueryBox(box), attack.Range,
                target => !excluded.Contains(target.ObjectId) && NpcProjectileRules.StepTouches(box, target),
                NpcProjectileRules.StepSort(attack, from, facing));
            HashSet<int> taken = hits.Take(found.Select(target => target.ObjectId).ToList(), arrived).ToHashSet();
            if (taken.Count > 0) {
                IActor[] targets = found.Where(target => taken.Contains(target.ObjectId)).ToArray();
                DamageRecord damage = Damage(shot, attack, uid);
                damage.Position = next;
                damage.Direction = default;
                foreach (IActor target in targets) {
                    target.ApplyDamage(Caster, damage, attack);
                }
                if (!damage.Targets.IsEmpty) {
                    Field.Broadcast(SkillDamagePacket.Damage(damage));
                }
                Caster.ApplyEffects(attack.SkillsOnDamage, Caster, damage, targets: targets);
                Caster.ApplyEffects(attack.Skills, Caster, Caster, skillId: Value.Id, targets: targets);
            }

            if (!flight.Ended && !hits.Done) {
                Field.Scheduler.Schedule(Tick, NpcProjectileRules.Step);
            }
        }
    }
}
