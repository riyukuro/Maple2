using System.Collections.Concurrent;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.Skill;
using Maple2.Tools.VectorMath;
using Maple2.Server.Game.Packets;
using Maple2.Tools.Collision;
using Serilog;
using Maple2.Database.Storage;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Model;

/// <summary>
/// Actor is an entity that can engage in combat.
/// </summary>
/// <typeparam name="T">The type contained by this object</typeparam>
public abstract class Actor<T> : IActor<T>, IDisposable {

    protected readonly ILogger Logger = Log.ForContext<T>();
    public NpcMetadataStorage NpcMetadata { get; init; }

    public FieldManager Field { get; }
    public T Value { get; }

    public virtual StatsManager Stats { get; }

    protected readonly ConcurrentDictionary<int, DamageRecordTarget> DamageDealers = new();
    // Held while a hit (session thread) credits its dealer and takes its health, and while the field thread's regen
    // (FieldNpc.RegenAfterBattle) checks and sets the health, so neither undoes the other. Made on first use
    // (one object for every thread), also on an actor built without its constructor.
    internal object HealthLock => LazyInitializer.EnsureInitialized(ref healthLock);
    private object? healthLock;
    // The damage taken so far from every caster (trigger condition npc_damage).
    public long DamageTaken => DamageByDealer.Sum(dealer => dealer.Damage);
    // The damage each caster dealt so far, by its object id (AI target rankAssociate), summed under the lock every
    // credit holds: hits, dots and GM kills come from other threads than the readers.
    public IReadOnlyList<(int ObjectId, long Damage)> DamageByDealer {
        get {
            lock (HealthLock) {
                return DamageDealers.Select(dealer => (dealer.Key, dealer.Value.Damage.Sum(entry => entry.Amount))).ToList();
            }
        }
    }

    public int ObjectId { get; }
    public virtual Vector3 Position { get => Transform.Position; set => Transform.Position = value; }
    public virtual Vector3 Rotation {
        get => Transform.RotationAnglesDegrees;
        set => Transform.RotationAnglesDegrees = value;
    }
    public Transform Transform { get; init; }
    public AnimationManager Animation { get; init; }
    public SkillState SkillState { get; init; }

    public virtual bool IsDead { get; protected set; }
    public abstract IPrism Shape { get; }
    public SkillQueue ActiveSkills { get; init; }

    public virtual BuffManager Buffs { get; }

    /// <summary>
    /// Counter for skill casting ID creation
    /// </summary>
    private int localIdCounter = 1;
    protected int NextLocalId() => Interlocked.Increment(ref localIdCounter);

    /// <summary>
    /// Tick duration of actor in the same position.
    /// </summary>
    public (Vector3 Position, long LastTick, long Duration) PositionTick { get; set; }

    protected Actor(FieldManager field, int objectId, T value, NpcMetadataStorage npcMetadata) {
        Field = field;
        ObjectId = objectId;
        Value = value;
        Buffs = new BuffManager(this);
        Transform = new Transform();
        NpcMetadata = npcMetadata;
        Animation = new AnimationManager(this);
        SkillState = new SkillState(this);
        Stats = new StatsManager(this);
        PositionTick = new ValueTuple<Vector3, long, long>(Vector3.Zero, 0, 0);
        ActiveSkills = new SkillQueue();
    }

    public void Dispose() {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing) { }

    public virtual void ApplyEffect(IActor caster, IActor owner, SkillEffectMetadata effect, long startTick, EventConditionType type = EventConditionType.Activate, int skillId = 0, int buffId = 0, bool notifyField = true) {
        if (effect.Condition == null) {
            return;
        }

        // A skill's hit on someone else (AddBuff's onHit); an effect a cast gives its own caster is not held off.
        bool onHit = type == EventConditionType.Activate && effect.Condition.Target == SkillTargetType.Target && owner.ObjectId != caster.ObjectId;
        if (effect.Condition.RandomCast) {
            int index = Random.Shared.Next(effect.Skills.Length);
            SkillEffectMetadata.Skill picked = effect.Skills[index];
            owner.Buffs.AddBuff(caster, owner, picked.Id, SkillCastRules.LinkedLevel(caster, picked), startTick, stacks: effect.Condition.OverlapCount, notifyField: notifyField, type: type, onHit: onHit);
        } else {
            foreach (SkillEffectMetadata.Skill skill in effect.Skills) {
                owner.Buffs.AddBuff(caster, owner, skill.Id, SkillCastRules.LinkedLevel(caster, skill), startTick, stacks: effect.Condition.OverlapCount, notifyField: notifyField, type: type, onHit: onHit);
            }
        }
    }

    public virtual void ApplyDamage(IActor caster, DamageRecord damage, SkillMetadataAttack attack) {
        DamageRecordTarget targetRecord = DamageRecordTarget.For(this, caster, damage, attack);
        damage.Targets.TryAdd(ObjectId, targetRecord);

        if (attack.Damage.Count <= 0) {
            return;
        }
        // A monster's hit on its target, landed or not, keeps its fight on (BattleState combat abandon).
        if (caster is FieldNpc attacker) {
            attacker.BattleState.Exchanged(this);
        }

        long damageAmount = 0;
        // An attackPossible limit of a buff held refuses the hit: sent as an invincible hit (AttackPossibleRules).
        bool refused = Buffs.AttackRefused(caster, damage.SkillId);
        // With a shield held, the refused hit is a normal hit of 0 that takes 1 off the shield: in retail play of Ishura
        // each of the 132 skill hits on two of its shields was sent so (no crit, no miss), and the lapenshard procs that
        // break the shield came from them. As an invincible hit it fired no hit event, so the shield never got a tick.
        bool chipsShield = refused && !Buffs.Invincible && Buffs.HoldsShield;
        // GM toggle (DeathPower): the hit takes all the health that is left. Monsters only: friendly NPCs and pets take
        // normal damage. Such a hit is not reflected.
        bool deathPower = caster is FieldPlayer { DeathPower: true } && this is FieldNpc { Value.Metadata.Basic.Friendly: 0 } and not FieldPet;
        for (int i = 0; i < attack.Damage.Count; i++) {
            long before = damageAmount;
            if (deathPower) {
                long health = Math.Max(1, Stats.Values[BasicAttribute.Health].Current);
                targetRecord.AddDamage(DamageType.Normal, health);
                damageAmount -= health;
            } else if (chipsShield) {
                targetRecord.AddDamage(DamageType.Normal, 0);
                if (DamageCalculator.HasDamage(attack.Damage)) {
                    DamageCalculator.ThroughShields(this, 1);
                }
            } else if (Buffs.Invincible || refused) {
                // KMS2 sends each hit on a holder of an invincible buff as type 4 or 8 (by the buff) with amount 0.
                targetRecord.AddDamage(Buffs.Invincible ? Buffs.InvincibleHitType : DamageType.Invincible, 0);
            } else if (!DamageCalculator.HasDamage(attack.Damage)) {
                // An attack with no value, rate, constDamageByTargetHP or damageByTargetMaxHP (SkillDamage::HasDamage)
                // takes nothing: a hit of 0, still a hit for the hit events (KR: 645 pack attacks, 10800202 lv1-12),
                // unless the block or evasion roll takes it (a Block or a Miss; the field's own actor has no evasion
                // roll, but the target's block and evasion compulsions still take its hits).
                DamageType hitType = DamageType.Normal;
                try {
                    hitType = DamageCalculator.HitRoll(caster, this, damage.Properties) ?? DamageType.Normal;
                } catch (Exception e) {
                    Logger.Error(e, "Error rolling the hit for {Caster} on {Target} with attack {Attack}", caster, this, attack);
                }
                targetRecord.AddDamage(hitType, 0);
            } else if (attack.Damage.ConstDamageByTargetHp > 0) {
                // The hit takes the health down to the value, counting the hits before it; it never kills, and a
                // target already there takes a hit of 0 (still a hit for the hit events).
                long down = DamageCalculator.DownTo(Stats.Values[BasicAttribute.Health].Current + damageAmount, attack.Damage.ConstDamageByTargetHp);
                targetRecord.AddDamage(DamageType.Normal, down);
                damageAmount -= down;
            } else if (attack.Damage.DamageByTargetMaxHp > 0) {
                long share = DamageCalculator.TargetMaxHpDamage(caster, this, attack.Damage.DamageByTargetMaxHp);
                targetRecord.AddDamage(DamageType.Normal, share);
                damageAmount -= share;
            } else if (DamageCalculator.PremiumDungeonRideDamage(caster, this, damage.Properties.SkillId, attack.Damage) is { } rideHit) {
                targetRecord.AddDamage(DamageType.Normal, rideHit);
                damageAmount -= rideHit;
            } else if (attack.Damage.IsConstDamage) {
                targetRecord.AddDamage(DamageType.Normal, attack.Damage.Value);
                damageAmount -= attack.Damage.Value;
            } else {
                try {
                    (DamageType damageTypeResult, double damageResult) = DamageCalculator.CalculateDamage(caster, this, damage.Properties);
                    targetRecord.AddDamage(damageTypeResult, (long) damageResult);
                    damageAmount -= (long) damageResult;
                } catch (Exception e) {
                    Logger.Error(e, "Error calculating damage for {Caster} on {Target} with attack {Attack}", caster, this, attack);
                    damageAmount = 0; // No damage dealt
                }
            }
            // Each hit rolls the holder's reflect, with the health the hit took for its reflected share.
            if (!deathPower) {
                Reflect(caster, before - damageAmount, damage.Properties.AttackType);
            }
        }

        // constDamageByTargetSP: the spirit of a player hit (npcs have none) goes down to the value as well, when a hit
        // landed: not when every hit missed, was blocked, or was taken by invincibility or refused (attackPossible).
        if (attack.Damage.ConstDamageByTargetSp > 0 && this is FieldPlayer spiritHolder
            && targetRecord.Damage.Any(hit => hit.Type is DamageType.Normal or DamageType.Critical)) {
            Stat spirit = Stats.Values[BasicAttribute.Spirit];
            long down = DamageCalculator.DownTo(spirit.Current, attack.Damage.ConstDamageByTargetSp);
            if (down > 0) {
                spirit.Add(-down);
                spiritHolder.Session.Send(StatsPacket.Update(this, BasicAttribute.Spirit));
            }
        }

        if (damageAmount != 0) {
            long positiveDamage = damageAmount * -1;
            lock (HealthLock) {
                if (!DamageDealers.TryGetValue(caster.ObjectId, out DamageRecordTarget? record)) {
                    record = new DamageRecordTarget(this);
                    DamageDealers.TryAdd(caster.ObjectId, record);
                }
                record.AddDamage(DamageType.Normal, positiveDamage);
                long healthChange = NpcTargetRules.HealthChange(Stats.Values[BasicAttribute.Health].Current, damageAmount, this is FieldNpc { NoDie: true } || attack.Damage.ConstDamageByTargetHp > 0 || (Buffs.DeathResistance && caster is not FieldPlayer { DeathPower: true }));
                if (this is FieldNpc { MinimumHealth: > 0 } floored) {
                    healthChange = NpcTargetRules.FloorChange(Stats.Values[BasicAttribute.Health].Current, healthChange, floored.MinimumHealth);
                }
                if (this is FieldNpc { AlwaysFullHp: true }) {
                    healthChange = Math.Max(healthChange, 0);
                }
                Stats.Values[BasicAttribute.Health].Add(healthChange);
                Field.Broadcast(StatsPacket.Update(this, BasicAttribute.Health));
            }
            OnDamageReceived(caster, positiveDamage);
        }

        // damageEventDisable: the hit fires no hit events, so a proc's own hit (10700302 from 10700301's
        // OnOwnerAttackHit) never fires that proc again.
        foreach ((DamageType damageType, long amount) in attack.Damage.DamageEventDisable ? Array.Empty<(DamageType, long)>() : targetRecord.Damage) {
            switch (damageType) {
                // The client only loads eventCondition (AdditionalLevelData::LoadCondition); the server fires every event.
                // OnAttacked is any landed hit, normal or critical, and its event target is the attacker: KR's procs on
                // being hit (Ranger 10500281's mark tests the attacker's 10500283, Soul Binder 11100311 makes the attacker
                // its dot's caster) need the attacker, and none is limited to crits. Block and evade name the attacker too.
                case DamageType.Critical:
                    caster.Buffs.TriggerEvent(caster, caster, this, EventConditionType.OnOwnerAttackHit, skillId: damage.SkillId);
                    caster.Buffs.TriggerEvent(caster, caster, this, EventConditionType.OnOwnerAttackCrit, skillId: damage.SkillId);
                    Buffs.TriggerEvent(this, this, caster, EventConditionType.OnAttacked, skillId: damage.SkillId);
                    break;
                case DamageType.Normal:
                    caster.Buffs.TriggerEvent(caster, caster, this, EventConditionType.OnOwnerAttackHit, skillId: damage.SkillId);
                    Buffs.TriggerEvent(this, this, caster, EventConditionType.OnAttacked, skillId: damage.SkillId);
                    break;
                case DamageType.Block:
                    Buffs.TriggerEvent(this, this, caster, EventConditionType.OnBlock, skillId: damage.SkillId);
                    break;
                case DamageType.Miss:
                    caster.Buffs.TriggerEvent(caster, caster, this, EventConditionType.OnAttackMiss, skillId: damage.SkillId);
                    Buffs.TriggerEvent(this, this, caster, EventConditionType.OnEvade, skillId: damage.SkillId);
                    break;
            }
        }

        // A player hit (not evaded) by a skill: the DamageBySkill missions of a dungeon room.
        if (this is FieldPlayer player && Field is DungeonFieldManager dungeonField && targetRecord.Damage.Any(hit => hit.Type != DamageType.Miss)) {
            dungeonField.CountMissions(player, mission => mission.AddSkillHit(damage.SkillId, damage.Level));
        }
        // The closing photo's hit records of a dungeon room: a player's hits on an npc, and the hits a player takes.
        if (Field is DungeonFieldManager) {
            if (caster is FieldPlayer { Session.Dungeon.UserRecord: { } dealer } && this is FieldNpc) {
                dealer.AddHits(targetRecord.Damage);
            } else if (this is FieldPlayer { Session.Dungeon.UserRecord: { } taker } && caster != this) {
                taker.AddHitsTaken(targetRecord.Damage);
            }
        }
    }

    /// <summary>
    /// Credits damage that did not come from a skill hit (e.g. a GM kill) to the caster, so death handling
    /// (drops, exp, quest conditions) sees the caster as a damage dealer.
    /// </summary>
    public void RecordDamage(IActor caster, long amount) {
        CreditDealer(caster.ObjectId, amount);
        OnDamageReceived(caster, amount);
    }

    protected void CreditDealer(int dealerId, long amount) {
        lock (HealthLock) {
            DamageDealers.GetOrAdd(dealerId, _ => new DamageRecordTarget(this)).AddDamage(DamageType.Normal, amount);
        }
    }

    protected virtual void OnDamageReceived(IActor caster, long amount) { }

    /// <summary>
    /// Credits a dot tick's damage to its caster (Buff.DealDotDamage), as a skill hit's damage is.
    /// </summary>
    public void RecordDotDamage(IActor caster, long amount) {
        CreditDealer(caster.ObjectId, amount);
        OnDotDamageReceived(caster, amount);
    }

    protected virtual void OnDotDamageReceived(IActor caster, long amount) { }

    // hit: the health the hit took; attackType: the hit's attack type, which picks the reflect rate (ReflectRecord.Share).
    public virtual void Reflect(IActor target, long hit = 0, AttackType attackType = AttackType.None) {
        if (Buffs.Reflect == null || Buffs.Reflect.Counter >= Buffs.Reflect.Metadata.Count) {
            return;
        }
        ReflectRecord record = Buffs.Reflect;

        if (record.Metadata.Rate is not 1 && record.Metadata.Rate < Random.Shared.NextDouble()) {
            return;
        }

        record.Counter++;
        if (record.Counter >= record.Metadata.Count) {
            Buffs.Remove(record.SourceBuffId, ObjectId);
        }
        target.Buffs.AddBuff(this, target, record.Metadata.EffectId, record.Metadata.EffectLevel, Field.FieldTick);

        // A reflect with a rate: the attacker's reflect effect from this holder (the shared one when the effect is not
        // caster-individual) carries this holder's reflected share to its next dot tick (chosen here, Buff.AddReflected).
        if (ReflectRecord.HasShare(record.Metadata)) {
            Buff? reflected = target.Buffs.EnumerateBuffs(record.Metadata.EffectId).FirstOrDefault(buff => buff.Caster.ObjectId == ObjectId)
                ?? target.Buffs.EnumerateBuffs(record.Metadata.EffectId).FirstOrDefault();
            reflected?.AddReflected(this, ReflectRecord.Share(record.Metadata, attackType, hit));
        }
    }

    public virtual void TargetAttack(SkillRecord record) {
        if (record.Targets.Count == 0) {
            return;
        }

        // For NPC casts, ImpactPosition is never set (only comes from client packets), so fall back to caster position
        Vector3 impactPosition = record.ImpactPosition.LengthSquared() > 0.001f ? record.ImpactPosition : Position;
        var damage = new DamageRecord(record.Metadata, record.Attack) {
            CasterId = record.Caster.ObjectId,
            TargetUid = record.TargetUid,
            OwnerId = record.Caster.ObjectId,
            SkillId = record.SkillId,
            Level = record.Level,
            AttackPoint = record.AttackPoint,
            MotionPoint = record.MotionPoint,
            Position = impactPosition,
            Direction = record.Direction,
        };

        SkillEffectMetadata[] splashEffects = record.Attack.Skills.Where(e => e.Splash != null).ToArray();

        foreach (IActor target in record.Targets.Values) {
            target.ApplyDamage(this, damage, record.Attack);
        }

        Field.Broadcast(SkillDamagePacket.Damage(damage));

        ApplyEffects(record.Attack.Skills, record.Caster, this, skillId: record.SkillId, targets: record.Targets.Values.ToArray());
        ApplyEffects(record.Attack.SkillsOnDamage, record.Caster, damage, record.Targets.Values.ToArray());

        // The hit fires the caster's regions of the skills the attack names that fire only when made to
        // (splashActiveSkillID: the priest heal 10400071 fires the regions of 10400292 its caster placed).
        if (record.Attack.SplashActiveSkillIds is { Length: > 0 } splashActive) {
            Field.InvokeSplashes(record.Caster, splashActive);
        }

        // Create splash skills at target positions.
        // Always skip the caster: when IncludeCaster is set, the attack also has a CubeMagicPathId
        // which handles splash placement independently — this loop must not create a duplicate.
        // A shot that landed its own regions (SplashPlaced) leaves only the splashes that need a target here.
        splashEffects = NpcSplashRules.AtTargets(splashEffects, NpcSplashRules.NoTarget, record.SplashPlaced).ToArray();
        // A player's attack with a cube magic path gets its regions from the client's region path packet, which the
        // client sends where the shot ended, on a hit too (SkillHandler.HandleCubeMagicPath, Field.AddSkill(record)).
        // Placing them at the targets as well gave Ice Spear (10300051) two regions and two damage lines per hit.
        if (record.Caster is FieldPlayer && record.Attack.CubeMagicPathId != 0) {
            splashEffects = [];
        }
        foreach (IActor target in record.Targets.Values) {
            if (target.ObjectId == record.Caster.ObjectId) {
                if (splashEffects.Length > 0 && record.Attack.CubeMagicPathId == 0) {
                    Logger.Warning("[TargetAttack] SkillId={SkillId} AttackPoint={AttackPoint} IncludeCaster={IncludeCaster} — caster skipped in splash loop but CubeMagicPathId=0. Splash may be lost.",
                        record.SkillId, record.AttackPoint, record.Attack.Range.IncludeCaster);
                }
                continue;
            }

            if (splashEffects.Length == 0) {
                continue;
            }
            // An npc's attack with a cube magic path covers the path's cells around the target (NpcRegionPoints).
            Vector3[] points = Field.NpcRegionPoints(record.Attack, target.Position, record.Caster.Rotation);
            if (points.Length == 0) {
                continue;
            }
            foreach (SkillEffectMetadata effect in splashEffects) {
                Field.AddSkill(record.Caster, effect, points, record.Caster.Rotation);
            }
        }
    }

    public virtual void SkillAttackPoint(SkillRecord record, byte attackPoint) {

    }

    // PetOwner (4): the player who summoned the pet that cast it, as the pet effects' event skills want (KR: 10 of
    // the 18 pet effects, 61100010 gives its owner 61100011 on the pet's hits). The client only loads skillTarget and
    // skillOwner (additionalactionadditional.cpp:596-599) and resolves neither, so the rule is the server's. A wild
    // pet or any other caster has no pet owner: the effect is not given (null).
    public virtual IActor? GetTarget(SkillTargetType targetType, IActor caster, IActor target, IActor owner) {
        return targetType switch {
            SkillTargetType.Owner => owner,
            SkillTargetType.Target => target,
            SkillTargetType.Caster => caster,
            SkillTargetType.PetOwner => PetOwner(caster),
            SkillTargetType.None => this, // Should be on self/inherit
            SkillTargetType.Attacker => target,
            _ => throw new NotImplementedException(),
        };
    }

    public IActor? GetOwner(SkillTargetType targetType, IActor caster, IActor target, IActor owner) {
        return targetType switch {
            SkillTargetType.Owner => owner,
            SkillTargetType.Target => owner,
            SkillTargetType.Caster => caster,
            SkillTargetType.PetOwner => PetOwner(caster),
            SkillTargetType.None => this, // Should be on self/inherit
            SkillTargetType.Attacker => target,
            _ => throw new NotImplementedException(),
        };
    }

    private static IActor? PetOwner(IActor caster) =>
        caster is FieldPet { OwnerPlayer: { } player } pet && player.Field == pet.Field ? player : null;

    /// <summary>
    /// Filter effects before applying. This is needed instead of applying as iterating to ensure the current state of the actor is used.
    /// </summary>
    // ownedBy: whose copies a hasBuffOwner test takes (the caster when null); a buff's event skills pass the buff's caster.
    public virtual void ApplyEffects(SkillEffectMetadata[] effects, IActor caster, IActor owner, EventConditionType type = EventConditionType.Activate, int skillId = 0, int buffId = 0, IActor? ownedBy = null, params IActor[] targets) {
        var appliedEffects = new List<(IActor Owner, IActor Caster, SkillEffectMetadata Effect)>();
        long startTick = Field.FieldTick;

        foreach (SkillEffectMetadata effect in effects) {
            if (effect.Condition != null) {
                float factor = effect.Condition.Condition.UseTargetCountFactor
                    ? SkillCastRules.TargetCountFactor(Field.ServerTableMetadata.ConstantsTable, targets.Length)
                    : 1f;
                foreach (IActor target in targets) {
                    IActor? resultOwner = GetTarget(effect.Condition!.Target, caster, target, owner);
                    IActor? resultCaster = GetOwner(effect.Condition.Owner, caster, target, owner);
                    if (resultOwner == null || resultCaster == null) {
                        continue;
                    }
                    if (effect.Condition.Condition.Check(resultCaster, resultOwner, target, type, skillId, buffId, ownedBy, factor)) {
                        appliedEffects.Add((resultOwner, resultCaster, effect));
                    }
                }
            }
        }

        foreach ((IActor effectOwner, IActor effectCaster, SkillEffectMetadata effect) in appliedEffects) {
            ApplyEffect(effectCaster, effectOwner, effect, startTick, type, skillId, buffId);
        }
    }

    /// <summary>
    /// Used for On damage
    /// </summary>
    /// <param name="effects"></param>
    /// <param name="caster"></param>
    /// <param name="record"></param>
    /// <param name="targets"></param>
    public virtual void ApplyEffects(SkillEffectMetadata[] effects, IActor caster, DamageRecord record, params IActor[] targets) {
        // Skill does no damage, apply effects regardless
        if (record.AttackMetadata.Damage.Count == 0) {
            ApplyEffects(effects, caster, caster, skillId: record.SkillId, targets: targets);
            return;
        }

        var appliedEffects = new List<(IActor Owner, IActor Caster, SkillEffectMetadata Effect)>();
        long startTick = Field.FieldTick;
        int damaged = SkillCastRules.DamagedCount(record, targets);
        foreach (SkillEffectMetadata effect in effects) {
            if (effect.Condition != null) {
                float factor = effect.Condition.Condition.UseTargetCountFactor
                    ? SkillCastRules.TargetCountFactor(Field.ServerTableMetadata.ConstantsTable, damaged)
                    : 1f;
                foreach (IActor target in targets) {
                    IActor? resultOwner = GetTarget(effect.Condition!.Target, caster, target, caster);
                    IActor? resultCaster = GetOwner(effect.Condition.Owner, caster, target, caster);
                    if (resultOwner == null || resultCaster == null) {
                        continue;
                    }
                    if (effect.Condition.Condition.Check(resultCaster, resultOwner, target, eventSkillId: record.SkillId, probabilityFactor: factor) &&
                        SkillCastRules.DealtDamage(record, target)) {
                        appliedEffects.Add((resultOwner, resultCaster, effect));
                    }
                }
            }
        }

        foreach ((IActor effectOwner, IActor effectCaster, SkillEffectMetadata effect) in appliedEffects) {
            ApplyEffect(effectCaster, effectOwner, effect, startTick, skillId: record.SkillId);
        }
    }

    public virtual void Update(long tickCount) {
        if (IsDead) {
            Buffs.HoldProcs();
            return;
        }

        if (Stats.Values[BasicAttribute.Health].Current <= 0) {
            IsDead = true;
            OnDeath();
            return;
        }

        if (PositionTick.Position != Position) {
            PositionTick = new ValueTuple<Vector3, long, long>(Position, tickCount, 0);
        } else {
            PositionTick = new ValueTuple<Vector3, long, long>(Position, PositionTick.LastTick, tickCount - PositionTick.LastTick);
        }

        Animation.Update(tickCount);
        Buffs.Update(tickCount);
    }

    public virtual void KeyframeEvent(string keyName) { }

    public virtual SkillRecord? CastSkill(int id, short level, long uid, int castTick, in Vector3 position = default, in Vector3 direction = default, in Vector3 rotation = default, float rotateZ = 0f, byte motionPoint = 0) {
        SkillRecord? record = NewCast(id, level, uid, castTick, position, direction, rotation, rotateZ, motionPoint);
        if (record != null) {
            Field.Broadcast(SkillPacket.Use(record));
        }
        return record;
    }

    protected SkillRecord? NewCast(int id, short level, long uid, int castTick, in Vector3 position, in Vector3 direction, in Vector3 rotation, float rotateZ, byte motionPoint) {
        if (!Field.SkillMetadata.TryGet(id, level, out SkillMetadata? metadata)) {
            Logger.Error("Invalid skill use: {SkillId},{Level}", id, level);
            return null;
        }

        var record = new SkillRecord(metadata, uid, this) {
            Position = position == default ? Position : position,
            CastDirection = direction,
            Rotation = SkillCastRules.CastRotation(rotation, Rotation),
            Rotate2Z = rotateZ,
            ServerTick = castTick,
        };

        if (!record.TrySetMotionPoint(motionPoint)) {
            Logger.Error("Invalid MotionPoint({MotionPoint}) for {Record}", motionPoint, record);
            return null;
        }

        return record;
    }

    protected virtual void OnDeath() {
        Buffs.TriggerEvent(this, this, this, EventConditionType.OnDeath);
    }

    /// <summary>
    /// Consumes needed stats to cast skill.
    /// </summary>
    public virtual bool SkillCastConsume(SkillRecord record) {
        return true;
    }
}
