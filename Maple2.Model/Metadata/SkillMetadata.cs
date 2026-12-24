using System.Numerics;
using Maple2.Model.Enum;

namespace Maple2.Model.Metadata;

// Note: This class only exists to store metadata in db.
public record StoredSkillMetadata(
    int Id,
    string? Name,
    SkillMetadataProperty Property,
    SkillMetadataState State,
    IReadOnlyDictionary<short, SkillMetadataLevel> Levels) : ISearchResult;

public record SkillMetadata(
    int Id,
    short Level,
    string? Name,
    SkillMetadataProperty Property,
    SkillMetadataState State,
    SkillMetadataLevel Data);

public record SkillMetadataProperty(
    SkillType Type,
    SkillSubType SubType,
    RangeType RangeType,
    AttackType AttackType,
    Element Element,
    ActorState State,
    bool ContinueSkill,
    bool SpRecoverySkill,
    bool ImmediateActive,
    //bool WeaponDependency, // 1,10300179,10300184
    bool UnrideOnHit,
    bool UnrideOnUse,
    bool ReleaseObjectWeapon,
    //bool HoldAttack, // 10700171,10700252
    int SkillGroup,
    short MaxLevel,
    string Emotion,
    // The played client's main type of the skill (PlayedClientSkills); 0 when it has none or no played client was given.
    int MainType = 0,
    // No client path gives the skill to a player (PlayerSkillSources): not a main type that needs no learning, not in a
    // job tree, skill set, item or skill constant, and no such skill turns into it. Only the server casts it (NPC and
    // boss skills, condition and effect skills). False in metadata ingested before it was added.
    bool NoPlayerSource = false,
    // The mount skill sets that alone give the skill (PlayerSkillSources.RideOnlySkills): the client casts it only
    // while on a mount with one of them. Null for any other skill, and in metadata ingested before it was added.
    int[]? RideSkillSets = null,
    // kinds disableWater (SkillData::Load, skilloverlapcompare.cpp:848): the client does not cast the skill on water
    // (MyPC::FUN_141525580, mypc.cpp:2492). The server only logs a cast that comes there (SkillGateWatch).
    bool DisableWater = false,
    // <magicControl> (SkillMetadataMagicControl): null when the skill has none or its enable is 0, and in metadata
    // ingested before it was added.
    SkillMetadataMagicControl? MagicControl = null,
    // kinds jump: the skill the client casts in place of this one in a jump (CSkillSystem::GetCastSkillId). 0 for none,
    // and in metadata ingested before it was added.
    int JumpSkillId = 0);

// A skill's <magicControl>, as the client takes it (Unk_SkillBlock150::Load, commonfiles/skillleveldata.cpp:653): a cast
// with enable not 0 holds the caster (StateSkill, stateskill.cpp:496) while its magic follows a guide the server makes
// (GuideObject type 2, scenestategame.cpp:12285), which the owner steers at moveSpeed (the data's value; the client
// divides it by 100) up to maxDistance from where it was made (StateSkillMagicControl, stateskillmagiccontrol.cpp:85).
// maxDistance 0 is a guide that never moves (CSkillMagicControlGuide::vfunc_125, cubecraft_1.cpp:1370). duration is in
// seconds. The played client reads it from <basic> (skilloverlapcompare.cpp:876, PlayedClientSkills); the data pack has it
// on each level.
public record SkillMetadataMagicControl(int Enable, float MoveSpeed, float Duration, float MaxDistance);

public record SkillMetadataState(
    bool InBattle,
    SuperArmor SuperArmor,
    bool UseInGameTime,
    int CooldownGroupId,
    bool IgnoreReduceCooldown,
    // The played client's count when a played client was given (PlayedClientSkills), else the data pack's.
    int RechargeMaxCount,
    // The skill counts its recharge uses on another skill (PlayedClientSkills): RechargeOriginId, which is 0 in metadata
    // ingested before it was added.
    bool RechargeShared = false,
    // stateAttr clearCooldownFromPVPZone: entering a PvP zone ends the skill's cooldown.
    bool ClearCooldownOnPvpZone = false,
    // stateAttr superArmorApplyFieldType: where the cast's SuperArmor counts (0 anywhere, 1 off PvP maps, 2 on them).
    int SuperArmorApplyField = 0,
    // stateAttr splashMaxCount: the regions of this skill one caster holds at most (FieldManager.AddSkill); 0 for no
    // limit. The client loads it (skilloverlapcompare.cpp:872) and shows no use of it.
    int SplashMaxCount = 0,
    // basic/combo chargingSkill (SkillLevelData, skillleveldata.cpp:493; loaded at skilloverlapcompare.cpp:874): a
    // held repeat of the skill does not wait for its cooldown (StateSkill, stateskill.cpp:917). The server pack's
    // skill data has no combo element; read from the played client (PlayedClientSkills).
    bool ChargingSkill = false,
    // The skill whose record the recharge uses are counted on (SkillData::GetRechargeId): stateAttr
    // rechargeOriginSkillID, or originID of a skill with rechargeShareOrigin; 0 for the skill's own record.
    int RechargeOriginId = 0);

public record SkillMetadataLevel(
    BeginCondition Condition,
    SkillMetadataChange? Change,
    SkillMetadataAutoTargeting? AutoTargeting,
    SkillMetadataConsume Consume,
    SkillMetadataDetect Detect,
    SkillMetadataRecovery Recovery,
    SkillEffectMetadata[] Skills,
    SkillMetadataMotion[] Motions,
    SkillMetadataUpgrade? Upgrade = null,
    // splashManualActiveProperty onlyManualActiveSplash: a region this level places never fires on its own; the
    // caster's attacks that name the skill in splashActiveSkillID make it fire (SkillMetadataAttack.SplashActiveSkillIds).
    bool OnlyManualActiveSplash = false,
    // The skill's sensor (SkillMetadataSensor), none when it gives no shape.
    SkillMetadataSensor? Sensor = null);

// The sensor of a region skill that fires only once something enters it (onlySensingActive): basic/sensor, in the
// data pack each level's sensorProperty (Unk_SkillSensor::LoadElement, skillleveldata.cpp:168-181: the range shape,
// sensorStartDelay, sensorSplashStartDelay, sensorForceInvokeByInterval and the targetHasBuff fields). The client only
// loads it, so the server's region (FieldSkill) uses it: the region looks in this range, not its attacks', for a target
// that holds the buff Range.Select names (from the caster with targetHasBuffOwner) and not Range.HasNotBuffId; it first
// looks StartDelay ms after it is placed, fires SplashStartDelay ms after a look finds someone, and with
// ForceInvokeByInterval fires at its first interval even when no one came.
public record SkillMetadataSensor(
    SkillMetadataRange Range,
    int StartDelay,
    int SplashStartDelay,
    bool ForceInvokeByInterval);

// What a skill needs to be at this level in the skill tree (the level's upgrade element): the character
// level, other skills of the tree at a level, and quests. Null in metadata ingested before it was added.
public record SkillMetadataUpgrade(
    short Level,
    int[] SkillIds,
    int[] SkillLevels,
    int[] QuestIds);

public record SkillMetadataChange(
    SkillMetadataChange.Skill Origin,
    SkillMetadataChange.Effect[] Effects,
    SkillMetadataChange.Skill[] Skills) {

    public record Skill(int Id, int Level);

    public record Effect(int Id, int Level, int OverlapCount);
}

public record SkillMetadataAutoTargeting(
    float MaxDegree,
    float MaxDistance,
    float MaxHeight,
    bool UseMove);

// TakesItem: the level's targetItem names the item it is cast from with a count above 0 (the potions, elixirs and
// other consumables carry no consume useItem, only that row), so each cast takes one of the stack as useItem's does.
public record SkillMetadataConsume(
    long Meso,
    bool UseItem,
    float HpRate,
    Dictionary<BasicAttribute, long> Stat,
    bool TakesItem = false);

public record SkillMetadataDetect(
    bool IncludeCaster, // range & arrow can use 2, but detect & sensor only use 0 & 1
    float Distance);

public record SkillMetadataRecovery(
    long SpValue,
    float SpRate);

public record SkillMetadataMotion(
    SkillMetadataMotionProperty MotionProperty,
    SkillMetadataAttack[] Attacks,
    IReadOnlyDictionary<string, byte> AttackPoints);

public record SkillMetadataMotionProperty(
    string SequenceName,
    float SequenceSpeed,
    float MoveDistance,
    bool FaceTarget,
    int MoveType = 0,
    // splashLifeTick: how long, in ms, a region of the skill that fires only when made to (OnlyManualActiveSplash)
    // stays in the field.
    int SplashLifeTick = 0,
    // splashInvokeCoolTick: the least time, in ms, between two fires of such a region.
    int SplashInvokeCoolTick = 0,
    // keyMove: how far, in units, the motion's attacks reach past a box or frustum's distance when the cast moves
    // by key (SkillUtils.KeyMoveReach). Only the played client gives it.
    float KeyMove = 0,
    // moveangle: the turn, in degrees about the up axis, from the caster's facing to the way its movedistance moves it
    // (180 moves it straight back).
    float MoveAngle = 0,
    // loopCount: how many more times the motion plays its sequence from loopstart to loopend, its attacks there again
    // each time, before it goes on to its end (StateSkill m_nRepeat, stateskill.cpp:2232 and :878). A sequence without
    // both keys plays once.
    int LoopCount = 0,
    // pushCylinderVelH and pushCylinderOuter: how fast, in units a second, the motion pushes the players within so far of
    // it away or pulls them in, for as long as it runs. The client moves its own player by them; no hit says so.
    float PushSpeed = 0,
    float PushReach = 0);

public record SkillMetadataAttack(
    string Point,
    int PointGroup,
    int TargetCount,
    long MagicPathId,
    long CubeMagicPathId,
    int HitImmuneBreak, // 0, 1, 2, 5, 99
    int BrokenOffence, // 0 - 99
    CompulsionType[] CompulsionTypes,
    SkillMetadataPet? Pet,
    SkillMetadataRange Range,
    SkillMetadataArrow Arrow,
    SkillMetadataDamage Damage,
    SkillEffectMetadata[] Skills,
    SkillEffectMetadata[] SkillsOnDamage,
    // grabTargetType: 1 grabs the target (super armor 1, 2 and 4 give way to it).
    int GrabTargetType = 0,
    // direction: the order the search puts its targets in before the target count is taken (CBaseCollision::Detect):
    // 0 shuffled, 1 and 2 by the side offset from the search's facing (1 left first, 2 right first), 3 nearest first
    // and 4 farthest first (forward distance for a box or frustum, distance for a cylinder or hole cylinder), 5 and 6
    // by how straight ahead the target stands (5 most first). Null when not given, which the client reads as 3 (kept
    // null so that 0 is stored: the metadata JSON leaves out values equal to their type's default).
    int? Direction = null,
    // attackMethodType: 1 for an attack whose hit comes from its arrow (magic path); its range search then stands on
    // the cast position with the plain facing, without the range's offset and z rotation (StateSkill FUN_1417e95a0
    // through SkillLevelData::FUN_1408043f0).
    int AttackMethodType = 0,
    // splashActiveSkillID: the skills whose regions, placed by the same caster and firing only when made to
    // (OnlyManualActiveSplash), fire when this attack hits (PlayedClientSkills.ReadSplashActive); null when none.
    int[]? SplashActiveSkillIds = null,
    // unrideOnHit (SkillAttackData +0x7c, skillattackdata.cpp:586; the client only reads it, the server decides): the
    // mounts a hit of this attack knocks its target off, read as bits of the ride type (1 a mount item, 2 a battle
    // mount, 4 an object mount; RideShare.DismountsOnHit). KR: 1 on most attacks, 5 on 204 player attacks, 2 on 2.
    int UnrideOnHit = 0,
    // releaseObjectWeaponOnHit (SkillAttackData +0x80, skillattackdata.cpp:587; 1 when not given, :502; the client
    // only loads it, the server decides): a hit of an attack with 0 leaves its target the object weapon it holds, any
    // other value makes it let go (FieldPlayer.ApplyDamage). Stored as its opposite so that the default is false. KR:
    // 0 on 4633 attack rows, most of them npc attacks.
    bool KeepObjectWeaponOnHit = false,
    // attacktype (SkillAttackData, skillattackdata.cpp:581; 0 when not given): the attack's own type, the one its hit
    // deals (DamageRecord). The skill's ui attackType is only its tooltip's text (astooltip.cpp:4008), and differs from
    // its attacks' in many npc skills: GMS2 has 437 damaging npc attacks of another type than their skill's, KMS2 542,
    // and KMS2 ~263 more in skills with no ui attackType. Null in metadata ingested before it was read: the skill's
    // type then.
    AttackType? AttackType = null);

public record SkillMetadataPet(
    int TamingGroup,
    int TrapLevel,
    int TamingPoint,
    bool ForcedTaming);

public record SkillMetadataRange(
    SkillRegion Type,
    float Distance,
    float Height,
    float Width,
    float EndWidth,
    float RotateZDegree,
    Vector3 RangeAdd,
    Vector3 RangeOffset,
    IncludeCasterType IncludeCaster,
    ApplyTargetType ApplyTarget, // 0,1,2,3,5,6,7,8
    SkillTargetType CastTarget, // 0,1,2,3,4,5,7
    SkillMetadataRangeSelect? Select = null,
    // applyTargetIgnoreNpcRanks and targetHasNotBuffID: npcs of these classes and actors holding this buff are no
    // targets of the range (RangeTargetSelect.Excludes). The client's range loader reads neither (only its sensor
    // reads a targetHasNotBuffID), so only the server's searches use them.
    int[]? IgnoreNpcClasses = null,
    int HasNotBuffId = 0,
    // The attack's <damage> stateHitIgnore and stateHitOnly (SkillDamage::Load, skillattackdata.cpp:286-287): an actor
    // in the first state is no target, and with the second set only an actor in that state is one
    // (RangeTargetSelect.Excludes). Kept with the range since every target search goes through its exclusions. The
    // client reads both but no client code uses them, so only the server's searches apply them.
    ActorState StateHitIgnore = ActorState.None,
    ActorState StateHitOnly = ActorState.None);

// The range's target choice (rangeProperty targetSelectType ... targetStatCompareFunction). Mode 2 keeps only the
// targets that pass (none if none pass), mode 3 keeps them if any pass, other modes keep all with the passing ones
// first. A target passes when it holds the enabled buff BuffId (0: any; from the caster if BuffFromCaster) and,
// between two players, shares the caster's party (SameParty) and guild (SameGuild). StatSort orders the targets by
// Stat: 1 current ascending, 2 descending, 3 current/total ascending, 4 descending; 0 leaves the attack's direction
// order.
public record SkillMetadataRangeSelect(
    int Mode,
    int BuffId,
    bool BuffFromCaster,
    bool SameParty,
    bool SameGuild,
    BasicAttribute Stat,
    int StatSort);

public record SkillMetadataArrow(
    bool Overlap,
    bool Explosion,
    bool RayPhysXTest,
    SkillTargetType NonTarget,
    BounceType BounceType,
    int BounceCount,
    float BounceRadius,
    bool BounceOverlap,
    Vector3 Collision,
    Vector3 CollisionAdd,
    int RayType);

public record SkillMetadataDamage(
    int Count,
    float Rate,
    float HitSpeed,
    float HitDelay,
    bool IsConstDamage, // Use 'Value' to determine damage
    long Value,
    float DamageByTargetMaxHp,
    bool SuperArmorBreak,
    SkillMetadataPush? Push,
    // constDamageByTargetHP / constDamageByTargetSP: a hit takes the target's health down to this value (never below
    // it, never a kill) and its spirit, where it has spirit, down to the other; 0 when not given. See Actor.ApplyDamage.
    long ConstDamageByTargetHp = 0,
    long ConstDamageByTargetSp = 0,
    // damageEventDisable (SkillDamage::Load, skillattackdata.cpp:290): the hit fires none of the hit events (owner hit
    // or crit, attacked, block, miss, evade). The client loads it and never reads it, so it is the server's: a proc
    // whose own hit would fire its proc again carries it (10700301 fires 10700302 on OnOwnerAttackHit).
    bool DamageEventDisable = false);

public record SkillMetadataPush(
    int Type, // 0, 1, 2, 3, 4, 5, -1
    int EaseType, // 0, 1, 2
    int ApplyField, // 0, 1, 2
    float Distance,
    float UpDistance,
    int Down,
    bool Fall,
    float Duration,
    float Probability,
    int Priority, // 0-99
    int PriorityHitImmune); // 1-1600
