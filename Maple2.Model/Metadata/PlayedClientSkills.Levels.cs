using System.Globalization;
using System.Xml;
using Maple2.Model.Enum;
using Maple2.Model.Game;

namespace Maple2.Model.Metadata;

// The skills and levels of the played client's skill data that the server's data pack lacks, built from the client's
// own <skill> as its loaders read it: the client casts them (and fires them from other skills) like any other, so the
// server needs their levels to take the cast. Each field is what the client's loader reads, with the client's default
// where the attribute is not given; what the client does not read (the pack's beginCondition jobs, stats and targets,
// change skill, auto targeting, recovery, upgrade, a level's conditionSkill) is left empty.
public static partial class PlayedClientSkills {
    // The skill's kinds, ui and stateAttr (SkillData::Load, commonfiles/skilloverlapcompare.cpp:814-874). The client's
    // data has no type, sub type, state or emotion; the server's checks of them see an active skill of none. The type
    // only sorts a job's skill tree into active and passive skills (SkillInfo), and none of these skills is in a tree.
    public static SkillMetadataProperty BuildProperty(XmlElement skill, short maxLevel) {
        XmlElement? basic = Child(skill, "basic");
        XmlElement? kinds = Child(basic, "kinds");
        XmlElement? ui = Child(basic, "ui");
        return new SkillMetadataProperty(
            Type: SkillType.Active,
            SubType: SkillSubType.Type0,
            RangeType: (RangeType) Number(kinds, "rangeType"),
            AttackType: (AttackType) Number(ui, "attackType"),
            Element: (Element) Number(kinds, "element"),
            State: ActorState.None,
            ContinueSkill: Number(kinds, "continue") != 0,
            SpRecoverySkill: false,
            ImmediateActive: Number(kinds, "immediateActive") != 0,
            UnrideOnHit: false,
            UnrideOnUse: Number(kinds, "unrideOnUse") != 0,
            ReleaseObjectWeapon: Number(kinds, "releaseObjectWeapon", 1) != 0,
            SkillGroup: Number(kinds, "groupIDs"),
            MaxLevel: maxLevel,
            Emotion: "",
            MainType: Number(basic, "mainType"),
            DisableWater: Number(kinds, "disableWater") != 0,
            MagicControl: ReadMagicControl(basic));
    }

    // The skill's stateAttr (SkillData::Load, skilloverlapcompare.cpp:852-871); the recharge share as Read takes it.
    // battle is the one that is on where the client's data does not give it (the SkillData constructor sets
    // m_bBattle; StateSkill takes the battle stance on it, stateskill.cpp:431).
    public static SkillMetadataState BuildState(int id, XmlElement skill) {
        XmlElement? state = Child(Child(skill, "basic"), "stateAttr");
        int rechargeOrigin = RechargeOrigin(id, skill, state);
        return new SkillMetadataState(
            InBattle: Number(state, "battle", 1) != 0,
            SuperArmor: (SuperArmor) Number(state, "superArmor"),
            UseInGameTime: Number(state, "useInGameTime") != 0,
            CooldownGroupId: Number(state, "cooldownGroupID"),
            IgnoreReduceCooldown: Number(state, "ignoreReduceCooldown") != 0,
            RechargeMaxCount: Number(state, "rechargeMaxCount"),
            RechargeShared: rechargeOrigin != 0,
            ClearCooldownOnPvpZone: Number(state, "clearCooldownFromPVPZone") != 0,
            SuperArmorApplyField: Number(state, "superArmorApplyFieldType"),
            SplashMaxCount: Number(state, "splashMaxCount"),
            ChargingSkill: Number(Child(Child(skill, "basic"), "combo"), "chargingSkill") != 0,
            RechargeOriginId: rechargeOrigin);
    }

    // One <level> of the skill. The condition is the skill's <condition> (SkillCondition::Load,
    // skilloverlapcompare.cpp:521): the shadow world, flyable map and battle ride flags, the map codes, the hand
    // weapons and the recharge gap, with the level's cooldown (SkillLevelData::Load, skillleveldata.cpp:923, in
    // milliseconds), the requireEffect codes and hasNotAdditionalEffectGroup ids, and the condition's sp (the spirit the
    // cast needs held, answer 0xb). The level's sp, ep, meso and hpRate are its cost; detectProperty is only a shape
    // to the client (Unk_RangeShape), so only its distance is kept and the caster is not taken in.
    public static SkillMetadataLevel BuildLevel(XmlElement skill, XmlElement level) {
        XmlElement? condition = Child(Child(skill, "basic"), "condition");
        var stat = new Dictionary<BasicAttribute, long>();
        if (Number(level, "sp") is var sp and not 0) {
            stat[BasicAttribute.Spirit] = sp;
        }
        if (Number(level, "ep") is var ep and not 0) {
            stat[BasicAttribute.Stamina] = ep;
        }
        return new SkillMetadataLevel(
            Condition: new BeginCondition(
                Level: 1,
                Mesos: 0,
                Gender: Gender.All,
                JobCode: [],
                Probability: 1f,
                CooldownTime: Number(level, "cooldown") / 1000f,
                DurationWithoutDamage: 0,
                DurationWithoutMoving: 0,
                OnlyShadowWorld: Number(condition, "onlyShadowWorld") != 0,
                OnlyFlyableMap: Number(condition, "onlyFlyableMap") != 0,
                AllowDead: false,
                AllowOnBattleMount: Number(condition, "allowBattleRidingState") != 0,
                OnlyOnBattleMount: Number(condition, "onlyBattleRidingState") != 0,
                AllowOnSurvival: false,
                DungeonGroupType: [],
                Stat: Number(condition, "sp") is var needed and not 0 ? new Dictionary<BasicAttribute, long> { [BasicAttribute.Spirit] = needed } : new Dictionary<BasicAttribute, long>(),
                Maps: Children(condition, "requireMapCodes").Select(code => Number(code, "code")).ToArray(),
                MapTypes: [],
                Continents: [],
                ActiveSkill: [],
                Weapon: Children(condition, "weapon").Select(weapon => new BeginConditionWeapon(
                    new ItemType(1, (byte) Number(weapon, "lh")), new ItemType(1, (byte) Number(weapon, "rh")))).ToArray(),
                Target: null,
                Owner: null,
                Caster: null,
                RechargeGap: Real(condition, "defaultRechargingCooldownTime"),
                RequireEffects: RequireEffectCodes(condition),
                NotEffectGroups: NotEffectGroupIds(condition),
                CooldownShownInUi: Number(condition, "useCoolDownShowUI") != 0),
            Change: null,
            AutoTargeting: null,
            Consume: new SkillMetadataConsume(
                Meso: Number(level, "meso"),
                UseItem: false,
                HpRate: Real(level, "hpRate"),
                Stat: stat),
            Detect: new SkillMetadataDetect(
                IncludeCaster: false,
                Distance: Real(Child(level, "detectProperty"), "distance")),
            Recovery: new SkillMetadataRecovery(0, 0f),
            Skills: [],
            Motions: Children(level, "motion").Select(BuildMotion).ToArray(),
            Sensor: BuildSensor(Child(Child(skill, "basic"), "sensor")));
    }

    // basic/sensor (Unk_SkillSensor::LoadElement, skillleveldata.cpp:168-181), as the data pack's
    // (SkillMapper.ConvertSensor): none without a shape.
    private static SkillMetadataSensor? BuildSensor(XmlElement? sensor) {
        if (sensor == null || ShapeType(sensor.GetAttribute("rangeType")) == SkillRegion.None) {
            return null;
        }
        int buff = Number(sensor, "targetHasBuffID");
        return new SkillMetadataSensor(
            Range: BuildRange(sensor, null) with {
                Select = buff == 0 ? null : new SkillMetadataRangeSelect(2, buff, Number(sensor, "targetHasBuffOwner") != 0, false, false, default, 0),
                IgnoreNpcClasses = null,
                HasNotBuffId = Number(sensor, "targetHasNotBuffID"),
            },
            StartDelay: Number(sensor, "sensorStartDelay"),
            SplashStartDelay: Number(sensor, "sensorSplashStartDelay"),
            ForceInvokeByInterval: Number(sensor, "sensorForceInvokeByInterval") != 0);
    }

    // A data pack level's sensor with what the client reads of its skill's basic/sensor (BuildSensor): the shape, the
    // delays, sensorForceInvokeByInterval and the buff fields (10600292: range 300 and no start delay for the pack's 225
    // and 2000 ms). includeCaster, applyTarget and castTarget stay the pack's, as an attack's range does (WithShape). The
    // pack's sensor where the client's skill has none.
    public static SkillMetadataSensor? WithSensor(SkillMetadataSensor? pack, XmlElement skill) {
        if (BuildSensor(Child(Child(skill, "basic"), "sensor")) is not { } client) {
            return pack;
        }
        return pack == null ? client : client with {
            Range = client.Range with {
                IncludeCaster = pack.Range.IncludeCaster,
                ApplyTarget = pack.Range.ApplyTarget,
                CastTarget = pack.Range.CastTarget,
            },
        };
    }

    // Of a data pack skill's level values (in order), the one a level the pack lacks takes the rest from: the highest
    // below it, else the lowest above it; none when the pack has no level.
    public static short? NearestLevel(IReadOnlyList<short> packValues, short value) {
        short? below = null;
        foreach (short pack in packValues) {
            if (pack < value) below = pack;
            else return below ?? pack;
        }
        return below;
    }

    // A played client's level (BuildLevel) added to a data pack skill: the client's own condition fields (cooldown,
    // shadow world, flyable map, battle ride, map codes, hand weapons, recharge gap, required effects and refused
    // effect groups, cooldown shown in the UI) and cost, and what the client's
    // level does not give from the pack's level: the rest of its begin condition (level, jobs, stats, targets) and
    // whether it is an item skill's level (consume useItem, which the cast checks its condition and cooldown for) and
    // whether its cast takes the item (targetItem).
    public static SkillMetadataLevel WithPackLevel(SkillMetadataLevel built, SkillMetadataLevel pack) {
        BeginCondition client = built.Condition;
        return built with {
            Condition = pack.Condition with {
                CooldownTime = client.CooldownTime,
                OnlyShadowWorld = client.OnlyShadowWorld,
                OnlyFlyableMap = client.OnlyFlyableMap,
                AllowOnBattleMount = client.AllowOnBattleMount,
                OnlyOnBattleMount = client.OnlyOnBattleMount,
                Maps = client.Maps,
                Weapon = client.Weapon,
                RechargeGap = client.RechargeGap,
                RequireEffects = client.RequireEffects,
                NotEffectGroups = client.NotEffectGroups,
                CooldownShownInUi = client.CooldownShownInUi,
            },
            Consume = built.Consume with { UseItem = pack.Consume.UseItem, TakesItem = pack.Consume.TakesItem },
        };
    }

    // The codes of the condition's requireEffect rows (SkillCondition::Load), none when it has none.
    public static int[]? RequireEffectCodes(XmlElement? condition) {
        int[] codes = Children(condition, "requireEffect").Select(row => Number(row, "code")).Where(code => code != 0).ToArray();
        return codes.Length > 0 ? codes : null;
    }

    // The ids of the condition's hasNotAdditionalEffectGroup rows (SkillCondition::Load), none when it has none.
    public static int[]? NotEffectGroupIds(XmlElement? condition) {
        int[] ids = Children(condition, "hasNotAdditionalEffectGroup").Select(row => Number(row, "id")).Where(id => id != 0).ToArray();
        return ids.Length > 0 ? ids : null;
    }

    // SkillMotionData::Load (skillleveldata.cpp:1159-1202; sequence speed 1 and faceTarget 1 when not given, the
    // ctor). The attack points as the data pack's (CollectAttackPoints): a point named twice is 0xFF.
    private static SkillMetadataMotion BuildMotion(XmlElement motion) {
        XmlElement[] attacks = Children(motion, "attack").ToArray();
        IReadOnlyDictionary<string, byte> points = AttackPoints(attacks.Select(attack => attack.GetAttribute("point")));
        return new SkillMetadataMotion(
            MotionProperty: new SkillMetadataMotionProperty(
                SequenceName: motion.GetAttribute("sequenceName"),
                SequenceSpeed: Real(motion, "sequenceSpeed", 1f),
                MoveDistance: Real(motion, "movedistance"),
                MoveAngle: Real(motion, "moveangle"),
                LoopCount: Number(motion, "loopCount"),
                PushSpeed: Math.Abs(Real(motion, "pushCylinderVelH")),
                PushReach: Real(motion, "pushCylinderOuter"),
                FaceTarget: Number(motion, "faceTarget", 1) != 0,
                MoveType: Number(motion, "movetype"),
                SplashLifeTick: Number(motion, "splashLifeTick"),
                SplashInvokeCoolTick: Number(motion, "splashInvokeCoolTick"),
                KeyMove: Real(motion, "keyMove")),
            Attacks: attacks.Select(BuildAttack).ToArray(),
            AttackPoints: points);
    }

    // The attack points of a motion's attacks in their order, as the data pack's (CollectAttackPoints): a point named
    // twice is 0xFF.
    public static IReadOnlyDictionary<string, byte> AttackPoints(IEnumerable<string> attackPoints) {
        var points = new Dictionary<string, byte>();
        int i = 0;
        foreach (string point in attackPoints) {
            if (i >= byte.MaxValue) break;
            points[point] = points.ContainsKey(point) ? byte.MaxValue : (byte) i;
            i++;
        }
        return points;
    }

    // The <attack> rows of the level's motion at that place (SkillMotionData::Load), where the level has as many
    // motions as the data pack's level; else none, the motions do not pair by place.
    public static XmlElement[]? MotionAttacks(XmlElement level, int motion, int motions) {
        XmlElement[] all = Children(level, "motion").ToArray();
        return all.Length == motions && motion < all.Length ? Children(all[motion], "attack").ToArray() : null;
    }

    // The client's own motions of the level (SkillMotionData::Load), where it has another motion count than the data
    // pack's level and at least one motion: the client plays its own list (StateSkill moves to the next motion at a
    // motion's end), so the data pack's motions do not pair by place and the cast takes the client's.
    public static SkillMetadataMotion[]? ClientMotions(XmlElement level, int motions) {
        XmlElement[] all = Children(level, "motion").ToArray();
        return all.Length != motions && all.Length > 0 ? all.Select(BuildMotion).ToArray() : null;
    }

    // For each of the client's attacks of a motion, in its order, the place of the data pack's attack of that motion
    // it pairs with, or -1. They pair by point, in order: each client attack takes the first data pack attack with
    // its point after the last one taken. The client fires its own list (StateSkill takes the attack by its place in
    // the motion), so a data pack attack no client attack takes has no place in the cast.
    public static int[] AlignAttacks(IReadOnlyList<string> pack, IReadOnlyList<string> client) {
        var result = new int[client.Count];
        int next = 0;
        for (int j = 0; j < client.Count; j++) {
            result[j] = -1;
            for (int i = next; i < pack.Count; i++) {
                if (pack[i] == client[j]) {
                    result[j] = i;
                    next = i + 1;
                    break;
                }
            }
        }
        return result;
    }

    // The data pack's rows of a client attack or level (its conditionSkill rows: splashes and effects, on hit or on
    // damage) that name a skill or effect the client's row has, in order: the ids of its <actionSkill> rows (the
    // splashes it fires, SkillActionSkill::Load) and of its <actionAdditional> rows (the effects it gives,
    // SkillActionAdditional). A row none of whose ids the client has is left out, as the client neither fires nor
    // gives it, and goes to dropped; a row the client has at another level stays (the levels are WithClientSplashes'
    // and the effect merge's).
    public static SkillEffectMetadata[] WithoutRowsClientLacks(XmlElement client, IEnumerable<SkillEffectMetadata> pack, List<SkillEffectMetadata> dropped) {
        HashSet<int> ids = Children(client, "actionSkill").SelectMany(row => Tokens(row, "skillID"))
            .Concat(Children(client, "actionAdditional").SelectMany(row => Tokens(row, "additionalID"))).ToHashSet();
        var kept = new List<SkillEffectMetadata>();
        foreach (SkillEffectMetadata row in pack) {
            if (row.Skills.Length == 0 || row.Skills.Any(skill => ids.Contains(skill.Id))) {
                kept.Add(row);
            } else {
                dropped.Add(row);
            }
        }
        return kept.ToArray();
    }

    // The client attack's <actionSkill> rows (BuildSplash) the data pack's splash rows of the attack lack: the ones none
    // of whose skills they fire, and those of the same skills past as many as they have, in order, so after the ones
    // WithClientSplashes paired (120010020 fires 120010021 at once and again after 100 ms; the pack's attack has one
    // row of it).
    public static SkillEffectMetadata[] MissingSplashes(XmlElement attack, IEnumerable<SkillEffectMetadata> pack) {
        List<int[]> packRows = pack.Where(row => row.Splash != null).Select(row => row.Skills.Select(skill => skill.Id).ToArray()).ToList();
        var left = new List<int[]>(packRows);
        var missing = new List<SkillEffectMetadata>();
        foreach (SkillEffectMetadata splash in Children(attack, "actionSkill").Select(BuildSplash)) {
            int[] ids = splash.Skills.Select(skill => skill.Id).ToArray();
            int match = left.FindIndex(row => row.SequenceEqual(ids));
            if (match >= 0) {
                left.RemoveAt(match);
            } else if (ids.Length > 0 && (packRows.Any(row => row.SequenceEqual(ids)) || !packRows.Any(row => row.Intersect(ids).Any()))) {
                missing.Add(splash);
            }
        }
        return missing.ToArray();
    }

    // The data pack's splash rows of an attack, each with the values of the client attack's <actionSkill> row of the
    // same skills, in order (BuildSplash: fire count, levels and links, interval, delay and the splash flags), where
    // the client has one (a splash row has no begin condition, TriggerSkill.Convert). Changed counts the rows that
    // took other values.
    public static SkillEffectMetadata[] WithClientSplashes(XmlElement attack, IReadOnlyList<SkillEffectMetadata> pack, out int changed) {
        List<SkillEffectMetadata> client = Children(attack, "actionSkill").Select(BuildSplash).ToList();
        var result = new SkillEffectMetadata[pack.Count];
        changed = 0;
        for (int i = 0; i < pack.Count; i++) {
            SkillEffectMetadata row = pack[i];
            int match = row.Splash == null ? -1 : client.FindIndex(splash => splash.Skills.Select(skill => skill.Id).SequenceEqual(row.Skills.Select(skill => skill.Id)));
            if (match < 0) {
                result[i] = row;
                continue;
            }
            SkillEffectMetadata taken = client[match] with { Condition = row.Condition };
            client.RemoveAt(match);
            if (taken.FireCount != row.FireCount || taken.Splash != row.Splash || !taken.Skills.SequenceEqual(row.Skills)) {
                changed++;
            }
            result[i] = taken;
        }
        return result;
    }

    // SkillAttackData::Load (skillattackdata.cpp:573-622; direction 3 when not given, the ctor, which the server
    // keeps as null). Its <range> (Unk_RangeProperty::LoadElement), <arrow> (SkillArrow::Load), <damage>
    // (SkillDamage::Load) and <actionSkill> rows; the client has no pet taming and no skill on damage count.
    public static SkillMetadataAttack BuildAttack(XmlElement attack) {
        string point = attack.GetAttribute("point");
        int direction = Number(attack, "direction", 3);
        XmlElement? arrow = Child(attack, "arrow");
        var taken = new AttackArrow(Number(arrow, "overlap"), Number(arrow, "explosion"), Number(arrow, "rayPhysxTest"),
            Number(arrow, "nonTarget"), Number(arrow, "bounceType"), Number(arrow, "bounceCount"), Real(arrow, "bounceRadius"),
            Number(arrow, "bounceOverlap", 1), Point(arrow, "collision"), Point(arrow, "collisionAdd"), Number(arrow, "rayType"));
        int[] splashActive = Tokens(attack, "splashActiveSkillID").Where(id => id > 0).ToArray();
        return new SkillMetadataAttack(
            Point: point,
            PointGroup: Number(attack, "pointGroupID"),
            TargetCount: Number(attack, "targetCount"),
            MagicPathId: Number(attack, "magicPathID"),
            CubeMagicPathId: Number(attack, "cubeMagicPathID"),
            HitImmuneBreak: Number(attack, "hitImmuneBreak"),
            BrokenOffence: Number(attack, "brokenOffence"),
            CompulsionTypes: Tokens(attack, "compulsionType").Select(type => (CompulsionType) type).ToArray(),
            Pet: null,
            Range: BuildRange(Child(attack, "range"), Child(attack, "damage")),
            Arrow: TakeArrow(taken, point, point)!,
            Damage: BuildDamage(Child(attack, "damage")),
            Skills: Children(attack, "actionSkill").Select(BuildSplash).ToArray(),
            SkillsOnDamage: [],
            GrabTargetType: Number(attack, "grabTargetType"),
            Direction: direction == 3 ? null : direction,
            AttackMethodType: Number(attack, "attackMethodType"),
            SplashActiveSkillIds: splashActive.Length > 0 ? splashActive : null,
            UnrideOnHit: Number(attack, "unrideOnHit"),
            KeepObjectWeaponOnHit: Number(attack, "releaseObjectWeaponOnHit", 1) == 0,
            AttackType: (AttackType) Number(attack, "attacktype"));
    }

    // Unk_RangeProperty::LoadElement (unit_1408001f0_skillrangeandtarget.cpp:150): the shape, the target properties,
    // the buff, party and guild fields only when targetSelectType is set, the stat sort always, and the npc ranks to
    // leave out. The select as the data pack's (SkillMapper.ConvertSelect). The state filters from the attack's <damage>.
    private static SkillMetadataRange BuildRange(XmlElement? range, XmlElement? damage) {
        int mode = Number(range, "targetSelectType");
        bool filters = mode != 0;
        int statSort = Number(range, "targetStatCompareFunction");
        int[] ranks = Tokens(range, "applyTargetIgnoreNpcRanks").ToArray();
        return new SkillMetadataRange(
            Type: ShapeType(range?.GetAttribute("rangeType") ?? ""),
            Distance: Real(range, "distance"),
            Height: Real(range, "height"),
            Width: Real(range, "width"),
            EndWidth: Real(range, "endWidth"),
            RotateZDegree: Real(range, "rangeZRotateDegree"),
            RangeAdd: Point(range, "rangeAdd"),
            RangeOffset: Point(range, "rangeOffset"),
            IncludeCaster: (IncludeCasterType) Number(range, "includeCaster"),
            ApplyTarget: (ApplyTargetType) Number(range, "applyTarget"),
            CastTarget: (SkillTargetType) Number(range, "castTarget"),
            Select: !filters && statSort == 0 ? null : new SkillMetadataRangeSelect(
                Mode: mode,
                BuffId: filters ? Number(range, "targetHasBuffID") : 0,
                BuffFromCaster: filters && Number(range, "targetHasBuffOwner") != 0,
                SameParty: filters && Number(range, "targetSelectParty") != 0,
                SameGuild: filters && Number(range, "targetSelectGuild") != 0,
                Stat: (BasicAttribute) Number(range, "targetStatCompare"),
                StatSort: statSort),
            IgnoreNpcClasses: ranks.Length > 0 ? ranks : null,
            HasNotBuffId: filters ? Number(range, "targetHasNotBuffID") : 0,
            StateHitIgnore: (ActorState) Number(damage, "stateHitIgnore"),
            StateHitOnly: (ActorState) Number(damage, "stateHitOnly"));
    }

    // SkillDamage::Load (skillattackdata.cpp:251-290; count 1, hit speed 1 and push probability 1 when not given, the
    // ctor at :175). The push as ReadAttackPushes takes it.
    private static SkillMetadataDamage BuildDamage(XmlElement? damage) {
        int push = Number(damage, "push");
        return new SkillMetadataDamage(
            Count: Number(damage, "count", 1),
            Rate: Real(damage, "rate"),
            HitSpeed: Real(damage, "hitSpeedRate", 1f),
            HitDelay: Real(damage, "hitPauseTime"),
            IsConstDamage: Number(damage, "isConstDamageValue") != 0,
            Value: Long(damage, "value"),
            DamageByTargetMaxHp: Real(damage, "damageByTargetMaxHP"),
            SuperArmorBreak: Number(damage, "superArmorBreak") != 0,
            Push: IsPush(push) ? new SkillMetadataPush(
                Type: push,
                EaseType: PushEaseType(Number(damage, "pushEaseType")),
                ApplyField: Number(damage, "pushApplyField"),
                Distance: Real(damage, "pushdistance"),
                UpDistance: Real(damage, "pushUpDistance"),
                Down: Number(damage, "pushDown"),
                Fall: Number(damage, "pushFall") != 0,
                Duration: Real(damage, "pushduration"),
                Probability: Real(damage, "pushprob", 1f),
                Priority: Number(damage, "pushPriority"),
                PriorityHitImmune: Number(damage, "pushPriorityHitImmune")) : null,
            ConstDamageByTargetHp: Long(damage, "constDamageByTargetHP"),
            ConstDamageByTargetSp: Long(damage, "constDamageByTargetSP"),
            // Only 1 sets it: the one other value, 51 on 10600043 lv4 p2 in the client's file, is 0 in the server's.
            DamageEventDisable: Number(damage, "damageEventDisable") == 1);
    }

    // SkillActionSkill::Load (skillleveldata.cpp:293; overlap count 1, fire count 1 and chain distance 150 when not
    // given, the ctor at :251). The client's attack actionSkill is a splash: it reads only the splash fields (no
    // begin condition, target or owner) and the data pack's conditionSkill rows of the same skills are splash ones.
    // The ids and levels pair as the data pack's do (TriggerSkill.Convert).
    private static SkillEffectMetadata BuildSplash(XmlElement action) {
        int[] ids = Tokens(action, "skillID").ToArray();
        int[] levels = Tokens(action, "level").ToArray();
        int[] links = Tokens(action, "linkSkillID").ToArray();
        SkillEffectMetadata.Skill[] skills = links.Length > 0
            ? ids.Zip(levels).Zip(links, (skill, link) => new SkillEffectMetadata.Skill(skill.First, (short) skill.Second, link)).ToArray()
            : ids.Zip(levels, (id, level) => new SkillEffectMetadata.Skill(id, (short) level)).ToArray();
        return new SkillEffectMetadata(
            FireCount: Number(action, "fireCount", 1),
            Skills: skills,
            Condition: null,
            Splash: new SkillEffectMetadataSplash(
                Interval: Number(action, "interval"),
                Delay: Number(action, "delay"),
                RemoveDelay: Number(action, "removeDelay"),
                UseDirection: Number(action, "useDirection") != 0,
                ImmediateActive: Number(action, "immediateActive") != 0,
                NonTargetActive: Number(action, "nonTargetActive") != 0,
                OnlySensingActive: Number(action, "onlySensingActive") != 0,
                DependOnCasterState: Number(action, "dependOnCasterState") != 0,
                Independent: Number(action, "independent") != 0,
                Chain: Number(action, "chain") != 0 ? new SkillEffectMetadataChain(Real(action, "chainDistance", 150f)) : null));
    }

    private static XmlElement? Child(XmlElement? element, string name) =>
        element?.ChildNodes.OfType<XmlElement>().FirstOrDefault(child => child.Name == name);

    private static IEnumerable<XmlElement> Children(XmlElement? element, string name) =>
        element?.ChildNodes.OfType<XmlElement>().Where(child => child.Name == name) ?? [];

    // A comma list of numbers (XmlSplit, XmlTokenList): empty tokens skipped, each read by atoi.
    private static IEnumerable<int> Tokens(XmlElement? element, string attribute) =>
        (element?.GetAttribute(attribute) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(text => ScanInt(text, out int value) ? value : 0);

    // A 64-bit attribute (TiXml's QueryInt64 through sscanf "%lld"): the digits in front, the fallback otherwise.
    private static long Long(XmlElement? element, string attribute) {
        if (element == null || !element.HasAttribute(attribute)) {
            return 0;
        }
        string text = element.GetAttribute(attribute);
        int start = SkipSpace(text);
        int end = start < text.Length && text[start] is '+' or '-' ? start + 1 : start;
        int digits = end;
        while (end < text.Length && char.IsAsciiDigit(text[end])) {
            end++;
        }
        return end > digits && long.TryParse(text.AsSpan(start, end - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value)
            ? value : 0;
    }
}
