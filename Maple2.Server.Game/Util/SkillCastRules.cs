using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Validators;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Tools;

namespace Maple2.Server.Game.Util;

// Checks on a player's skill cast that the client makes itself and the server repeats before a cost is paid.
public static class SkillCastRules {
    // Chosen here: a use that comes up to this long before the cooldown's end is still taken, so a client whose
    // clock runs a little ahead is not refused. KMS2 takes a second use 4.0 s after the first on a 5 s cooldown.
    public const long CooldownSlackMs = 1500;

    // linkSkillID (skillactionadditional.h:19, parsed at skillleveldata.cpp:346) names the skill whose learned
    // level an effect's skill takes: buff 10400291 heals half of Healing Prayer 10400071 per level, and splash
    // 10400187's rates follow 10400281's tooltip per level. Chosen here: with no link, or a caster that has not
    // learned the linked skill (an npc, another job), the effect keeps the level the data names.
    public static short LinkedLevel(short dataLevel, int linkId, Func<int, short?> learnedLevel) {
        if (linkId == 0) {
            return dataLevel;
        }
        short? level = learnedLevel(linkId);
        return level is > 0 ? level.Value : dataLevel;
    }

    // The level an effect's skill takes for this caster. Most effect skills have no link: they return before any
    // lookup.
    public static short LinkedLevel(IActor caster, SkillEffectMetadata.Skill skill) {
        if (skill.LinkId == 0) {
            return skill.Level;
        }
        // The level the caster has it at, with the levels its items give (SkillManager.RaisedLevel).
        short? learned = caster is FieldPlayer player && player.Session.Config.Skill.SkillInfo.GetMainSkill(skill.LinkId) != null
            ? player.Session.Config.Skill.RaisedLevel(skill.LinkId) : null;
        return learned is > 0 ? learned.Value : skill.Level;
    }

    public static bool RefusedDead(bool isDead, bool allowDead) => isDead && !allowDead;

    // A state skill (a move state held on its key) takes its cost again every second while it is held. The
    // client keeps no count of its own: StateMoveSkill checks once a second from the state's start that the stamina left
    // covers the level's ep and leaves the state when it does not (statemanager.cpp:784-794, Unk_IntervalTimer armed on
    // entry), and it never takes the ep itself. The motion's sequence speed has no part in it.
    public const int StateSkillTickMs = 1000;

    public static long NextStateTick(long tick) => tick + StateSkillTickMs;

    // The state the client gives a skill from its main type (SkillData FUN_1407e9bd0, skilloverlapcompare.cpp:964).
    public static ActorState StateOf(int mainType) => mainType switch {
        7 => ActorState.Glide,
        10 => ActorState.Summon,
        11 => ActorState.SwimDash,
        12 => ActorState.Hold,
        13 => ActorState.Climb,
        _ => ActorState.None,
    };

    // StateSkill::UseStateSkill (stateskill.cpp:1999) sends a state skill (0x21) only for a skill whose state is
    // not none, with that state; a summon (state 0x26) mounts or summons on the client and sends nothing, and a
    // glide goes out only with the glider item it found. The state comes from the main type; data ingested without
    // the played client has no main type, so the data pack's own state stands in (the two agree on every skill
    // the client has).
    // The global client asks for no glider item (StateSkill::UseStateSkill, 140c7f820): there a glide of the player's own
    // comes without one, and only the skill of a glider item (type Consumable) needs its item.
    public static bool StateRefuses(ActorState sent, int mainType, ActorState dataState, long itemUid, SkillType type = SkillType.Consumable) =>
        StateRefuses(ClientVersion.IsGms2, sent, mainType, dataState, itemUid, type);

    internal static bool StateRefuses(bool global, ActorState sent, int mainType, ActorState dataState, long itemUid, SkillType type) {
        ActorState expected = ExpectedState(mainType, dataState);
        if (expected is ActorState.None or ActorState.Summon || sent != expected) return true;
        return expected == ActorState.Glide && itemUid == 0 && (!global || type == SkillType.Consumable);
    }

    public static ActorState ExpectedState(int mainType, ActorState dataState) => mainType != 0 ? StateOf(mainType) : dataState;

    // The client's field tests of a glide and a climb on their first motion (CSkillSystem::FUN_14176a8c0,
    // skillslot.cpp:3155-3198): a glide only on a field with checkFly (answer 0xf), a climb only on one with
    // checkClimb (0x10). The fields' defaults are the client's (checkFly 0, checkClimb 1; fielddata.cpp:554). A GM
    // (account level 50 or more) glides anywhere, as HomePermissionRules.SkillRowApplies lets the glide through; of the
    // global client only by the GM glide skill (gmGlide: IsGmGlide).
    // The test that a glide with onGroundDisable starts off the ground (0xe) needs the client's physics and is left
    // out. null: none refuses.
    public static int? StateFieldRefusal(ActorState state, bool laterMotion, bool fieldCanFly, bool fieldCanClimb, byte adminLevel, bool gmGlide) {
        if (laterMotion) {
            return null;
        }
        if (state == ActorState.Glide && !fieldCanFly && (adminLevel < 50 || !gmGlide)) {
            return 0xf;
        }
        if (state == ActorState.Climb && !fieldCanClimb) {
            return 0x10;
        }
        return null;
    }

    // The global client's constant GmGlideSkillID, which its data leaves at the client's own default.
    public const int GmGlideSkill = 19900011;

    // Whether a GM's cast of the glide skips the field's fly test. The Korean client asks for the glide of the GM's
    // glider item, which the server does not know, so every glide of a GM does there.
    public static bool IsGmGlide(int skillId, bool global) => !global || skillId == GmGlideSkill;

    public static bool OnCooldown(long tick, long endTick) => tick < endTick - CooldownSlackMs;

    // How long before a cooldown's end, less the slack, a use arrives (0 when it does not). An item skill's cooldown
    // starts at the use's arrival here, but at the use itself in the client (MyPC::FUN_141525ff0, called as the cast is sent), so a use that
    // the link held up starts a later end here, and the next use, on time by the client's own cooldown, arrives early by
    // the time the first was held. That time is drawn from the session's
    // ItemCooldownLag, its own budget, so early job casts do not spend it (SkillCastCheck.Allowed).
    public static long CooldownShortfallMs(long tick, long endTick) => Math.Max(0, endTick - CooldownSlackMs - tick);

    // clearCooldownFromPVPZone, loaded with a skill's stateAttr (skilloverlapcompare.cpp:867) and an effect's
    // BasicProperty (additionalactionadditional.cpp:1073) and read nowhere else in the client: entering a PvP
    // zone (a map of type Pvp, as for clearEffectFromPVPZone) ends the cooldown of each flagged skill or effect.
    // The ids whose cooldown ends on entering a map of this type.
    public static List<int> PvpZoneClears(MapType mapType, IEnumerable<int> ids, Func<int, bool> flagged) {
        return mapType == MapType.Pvp ? ids.Where(flagged).ToList() : [];
    }

    // The cooldown that refuses a use of the skill at this tick: its own, or that of a skill of the same cooldown
    // group (group 0 is no group). The one that ends last when several do.
    public static SkillCooldown? BlockingCooldown(IEnumerable<SkillCooldown> cooldowns, int skillId, int groupId, long tick) {
        SkillCooldown? blocking = null;
        foreach (SkillCooldown cooldown in cooldowns) {
            if (cooldown.SkillId != skillId && (groupId == 0 || cooldown.GroupId != groupId)) {
                continue;
            }
            if (OnCooldown(tick, cooldown.EndTick) && (blocking == null || cooldown.EndTick > blocking.EndTick)) {
                blocking = cooldown;
            }
        }
        return blocking;
    }

    // The share cut from a cooldown of this cooldown group by the buffs held: the sum of their reductions for the
    // group, one per buff (CSkillSystem::FUN_1417664e0 sums the held buffs' group reductions; group 0 is no group).
    public static float GroupReduceRate(IEnumerable<CooldownGroupRate[]?> held, int groupId) {
        float rate = 0;
        if (groupId == 0) {
            return rate;
        }
        foreach (CooldownGroupRate[]? rates in held) {
            if (rates == null) {
                continue;
            }
            foreach (CooldownGroupRate entry in rates) {
                if (entry.GroupId == groupId) {
                    rate += entry.Rate;
                }
            }
        }
        return rate;
    }

    // The cooldown the client starts for a skill, in ms (CSkillSystem::FUN_1417664e0): the skill's cooldown less
    // its share for the cooldown group's reduction and, unless the skill ignores cooldown reduction, less the
    // flat seconds and the share for the rates of the held buffs' cooldown invoke effects on the skill (the
    // client's skill options 1002 and 1001; the server's data names both invoke type 1, values and rates) and
    // the caster's cooldown reduction rate; never under 0.
    public static long CooldownMs(float cooldownSeconds, bool ignoreReduce, float groupRate, double reduceRate,
            int invokeSeconds = 0, float invokeRate = 0) {
        double rate = groupRate + (ignoreReduce ? 0 : reduceRate + invokeRate);
        double flat = ignoreReduce ? 0 : invokeSeconds;
        return (long) Math.Max(0, (cooldownSeconds - flat - cooldownSeconds * rate) * 1000);
    }

    // An effect's <RemoveRechargingCount> start on the record (SkillPacket.RechargeUses): settled to this tick, then
    // count uses back, never under none out. At none out the client clears the skill's cooldown, so the caller drops
    // the record.
    public static (long EndTick, int Uses) GiveBackRecharge(long endTick, int uses, long lengthMs, long tick, int count) {
        (endTick, uses) = SettleRecharge(endTick, uses, lengthMs, tick);
        return (endTick, Math.Max(uses - Math.Max(count, 0), 0));
    }

    // The skill whose cooldown record a cast of this one is kept on (SkillData::GetRechargeId): the skills that share
    // recharge uses count them, and run one timer, on one of them (10700271 for 10700271 to 10700274).
    public static int RechargeId(SkillMetadata skill) =>
        skill.State is { RechargeMaxCount: > 0, RechargeOriginId: not 0 } && !skill.Data.Consume.UseItem ? skill.State.RechargeOriginId : skill.Id;

    // The recharge uses a cooldown record stands at by this tick, as the client counts them (CSkillSystem::Update
    // with FUN_1417687e0): each ended cooldown gives one use back, and starts again from its end while uses are
    // still out. Returns the end tick and uses left out.
    public static (long EndTick, int Uses) SettleRecharge(long endTick, int uses, long lengthMs, long tick) {
        while (uses > 0 && tick >= endTick) {
            uses--;
            if (uses > 0) {
                if (lengthMs <= 0) {
                    return (endTick, 0);
                }
                endTick += lengthMs;
            }
        }
        return (endTick, uses);
    }

    // A recharge chain's length when the cooldown the client would start now (CooldownMs) is shorter than the one
    // kept: the client starts each recharge cooldown again at the reductions held at that moment (FUN_1417664e0
    // from FUN_1417687e0), and the server, which settles the chain only when it looks at it, does not know when a
    // reduction came. Chosen here: the shorter length counts from then on and for the step that runs (its end moves
    // closer by the difference), so a reduction gained mid-chain never gets a cast refused; a longer one (a
    // reduction lost) leaves the kept length. Returns the end tick and length to keep.
    public static (long EndTick, long LengthMs) ShortenRecharge(long endTick, long keptMs, long nowMs) {
        if (nowMs >= keptMs || nowMs < 0) {
            return (endTick, keptMs);
        }
        return (endTick - (keptMs - nowMs), nowMs);
    }

    // A cast takes its item once, however often its cost is asked for. The pet taming main types (17 a snare,
    // 18 a candy, 19 a master snare; the client's item skill list, SkillData::FUN_1407e9d70) carry no useItem in
    // the server's skill data, yet each throw or snare is one item of a stack: chosen here, their cast takes it too.
    // A level whose targetItem names its item with a count (SkillMetadataConsume.TakesItem: elixir 20000004's
    // 90000010 and the other potions) takes it too, though it carries no useItem.
    public static bool ConsumesItem(bool useItem, int mainType, bool itemConsumed, bool takesItem = false) =>
        (useItem || takesItem || PetTamingItem(mainType)) && !itemConsumed;

    public static bool PetTamingItem(int mainType) => mainType is 17 or 18 or 19;

    // The target's resistance against an attack counted by this attack stat.
    public static BasicAttribute ResistanceOf(BasicAttribute attack) {
        return attack == BasicAttribute.MagicalAtk ? BasicAttribute.MagicalRes : BasicAttribute.PhysicalRes;
    }

    // A job skill's cooldown, counted from one accepted cast to the next. In KMS2 the casts of a skill with a
    // cooldown of 1 s or more never come sooner than the cooldown by the cast's own tick; shorter cooldowns are
    // cut by the attack speed, down to 0.8 of their length.
    // Chosen here: a cooldown of 1 s or more refuses a cast that comes more than this long before its end.
    public const long JobCooldownSlackMs = 500;
    // Chosen here: a cooldown under 1 s refuses a cast that comes sooner than this share of it.
    public const float ShortCooldownShare = 0.75f;

    // The last accepted cast of a skill: the cooldown it started and when, by the server's clock and by the
    // tick the client sent with the cast. CountedTick: the tick a cast that is on time by its ticks alone is counted
    // from (SkillCastRules.CountedTick), the cast's own when null.
    public readonly record struct LastCast(int SkillId, int GroupId, long CooldownMs, long ServerTick, int CastTick, long AttackSpeed = 100, float SequenceSpeed = 1f, int MoveType = 0,
        bool CooldownShown = true, int? CountedTick = null) {
        public long RequiredMs(long attackSpeed) => RequiredGap(CooldownMs, Math.Max(AttackSpeed, attackSpeed), SequenceSpeed, MoveType, CooldownShown);
    }

    // The shortest time after a cast at which the next one is taken. The client starts the cooldown of a skill whose
    // cooldown is not shown in the UI (beginCondition useCoolDownShowUI 0) at cooldown / the cast motion's speed
    // (MyPC::FUN_141525ff0 with StateSkill::GetMotionSpeedScale: the motion's own speed x the attack speed, the
    // motion's own speed alone for move type 3) and applies no cooldown reduction to it; a shown cooldown runs in
    // full. Chosen here: a cooldown under 1 s counts as not shown whatever its flag (in the KR data the skills with
    // one have the flag 0 but for four with 0.4 s, which are only taken sooner by this), and the cast is taken from
    // ShortCooldownShare of that time on, at the motion speed of MotionSpeed. A longer one that is not shown (KR
    // 11100102 to 11100105: 10 s, 6.7 s in the client at attack speed 150) has the slack of a shown one after that time.
    public static long RequiredGap(long cooldownMs, long attackSpeed = 100, float sequenceSpeed = 1f, int moveType = 0, bool shown = true) {
        if (cooldownMs <= 0) {
            return 0;
        }
        if (cooldownMs < 1000) {
            return (long) (cooldownMs * ShortCooldownShare / MotionSpeed(sequenceSpeed, attackSpeed, moveType));
        }
        return (shown ? cooldownMs : (long) (cooldownMs / MotionSpeed(sequenceSpeed, attackSpeed, moveType))) - JobCooldownSlackMs;
    }

    // A cast that comes too early by the arrivals, with a tick further back than a held-up time sync explains.
    public const long ClientRefused = long.MaxValue;

    // The time a cast comes too early by. The time between the two arrivals at the server counts: a client cannot
    // lengthen it with its ticks. 0 when that time is long enough, whatever the ticks say: the client sets its
    // tick anew at every time sync (CMainSystem::SetServerTickBase, to the server's number as it arrives), so a
    // sync held up by the link or by a stalled client moves the ticks after it back by that long.
    // When the arrivals are closer (packets held up and delivered together), the time missing between them is
    // returned, to be drawn from the session's LagBudget. The client's own ticks may then lie closer than the time
    // needed, or run backwards, by up to ClockRate.CastBackMs: a stall that holds the casts holds the time sync
    // answer too, and the ticks after it lie lower by the time it was held. Further back than that is
    // ClientRefused and draws nothing. (ClockRate counts a tick that jumps back far as clock trouble.)
    // ticksCount: the cast's tick can be the time it was sent at (ClockRate.Holds with HeldUpMs): the client's clock
    // does not run fast and the packet is no more than HeldUpMs late. A cast that is on time by its ticks was then sent
    // on time, and the one before it (or a time sync answer) was held up: it draws nothing. countedTick: the tick the
    // cast before is counted from here (CountedTick), its own tick when null. The ticks come from the client, so its own
    // tick would not bound this: a cast that is on time by its arrival is taken with any tick, and one sent with an old
    // tick would let the next one pass at once, over and over. With the counted ticks no more casts pass over any time
    // than the time and HeldUpMs allow.
    public static long ArrivalShortfall(int castTick, int lastCastTick, long serverTick, long lastServerTick, long requiredMs, bool ticksCount = false, int? countedTick = null) {
        long shortfall = requiredMs - (serverTick - lastServerTick);
        if (shortfall <= 0) {
            return 0;
        }
        long client = unchecked(castTick - lastCastTick);
        if (ticksCount && unchecked(castTick - (countedTick ?? lastCastTick)) >= requiredMs) {
            return 0;
        }
        return client < requiredMs - ClockRate.CastBackMs ? ClientRefused : shortfall;
    }

    // Chosen here: how long a line may hold up a cast whose ticks show it was sent on time. A longer stall falls to
    // the LagBudget. A client that sends old ticks gains no more than that: the casts of the last HeldUpMs at once.
    public const long HeldUpMs = 5000;

    // The tick an accepted cast is counted from for the next one (ArrivalShortfall countedTick): its own, but no further
    // behind the tick expected at its arrival than HeldUpMs (lateMs: ClockRate.Late), and no sooner than the time needed
    // after the counted tick of each cast before it that it had to wait for (before). Never past the expected tick: a
    // cast that was taken early (the LagBudget, a check that only logs) owes the next one no more than its arrival.
    public static int CountedTick(int castTick, long lateMs, IEnumerable<(int CountedTick, long RequiredMs)> before) {
        long late = Math.Max(0, lateMs);
        long ahead = Math.Max(0, late - HeldUpMs);
        foreach ((int counted, long requiredMs) in before) {
            ahead = Math.Max(ahead, Math.Min(late, unchecked(counted - castTick) + Math.Max(0, requiredMs)));
        }
        return unchecked((int) (castTick + ahead));
    }

    // The last casts a cast of the skill waits for: its own and those of its cooldown group (group 0 is no group).
    public static IEnumerable<LastCast> WaitedFor(IEnumerable<LastCast> casts, int skillId, int groupId) =>
        casts.Where(last => last.SkillId == skillId || groupId != 0 && last.GroupId == groupId);

    // The time a cast of the skill comes too early by (ArrivalShortfall) after its own last cast or after the last
    // cast of a skill of the same cooldown group (group 0 is no group): the longest when several count.
    // The higher of the attack speed at the last cast and now counts.
    public static long CooldownShortfall(IEnumerable<LastCast> casts, int skillId, int groupId, int castTick, long serverTick, long attackSpeed = 100, bool ticksCount = false) {
        long shortfall = 0;
        foreach (LastCast last in WaitedFor(casts, skillId, groupId)) {
            shortfall = Math.Max(shortfall, ArrivalShortfall(castTick, last.CastTick, serverTick, last.ServerTick, last.RequiredMs(attackSpeed), ticksCount, last.CountedTick));
        }
        return shortfall;
    }

    // Whether the cast comes too early for a session with nothing left in its LagBudget.
    public static bool CooldownRefuses(IEnumerable<LastCast> casts, int skillId, int groupId, int castTick, long serverTick, long attackSpeed = 100) {
        return CooldownShortfall(casts, skillId, groupId, castTick, serverTick, attackSpeed) > 0;
    }

    // The time a cast's motion takes before the next cast. The client takes the next skill from the motion's
    // "inputcombo" key on (from "selfinputcombo" for the same skill again, when the motion has one); a motion
    // without it is counted to its "combo" key, else to its "end" key. The key times are in seconds at speed 1.
    // The client plays the motion at a speed its Lua (calc_pc_asiR) makes of the motion's own speed and the attack
    // speed stat (PCBase stat 0xd): speed = motion speed x clip(attack speed / 100, 0.1, 1.5), as the KR pack's
    // calc_pc_asiR has it. A motion of move type 3 is played at its own speed whatever the attack speed
    // (StateSkill::GetMotionSpeedScale).
    // A motion with a loop (a held skill) leaves the loop when the hold ends, so a key after "loopend" can come up
    // to one loop sooner: such a key is counted without the loop's length.
    // Chosen here: a cast is taken up to this long before that time.
    public const long MotionSlackMs = 100;

    // The rotation a cast carries: the one given with it, else (an npc's cast gives none) the caster's own. The client
    // takes the cast's facing from its z (CSceneStateGame::OnSkillUse).
    public static Vector3 CastRotation(in Vector3 given, in Vector3 caster) => given == default ? caster : given;

    // How an npc's cast of a motion starts. A level whose motions name no sequence (SkillLevelData::HasSequenceName,
    // false for a level with no motion too) is cast without the skill state: the client sends the use and fires the
    // first attack in the same call (MyPC::vfunc_102 -> StateSkill::FireFirstAttack), with no animation and no key to
    // wait for. Such a cast fires its attack 0 at once and ends. A level with a sequence plays the motion's and fires
    // at its keys; a motion whose sequence the model lacks (or names none in a level that has one) cannot play.
    // A model with no animation row at all (no keys known for any of its sequences: the ingest found no kfm of its name)
    // stands in the skill state for NoRigMotionMs per motion, then fires the motion's attacks, as a point the sequence
    // has no key for fires at the end key, rather than never landing; such a model is logged once.
    public enum CastStart { Play, FireNow, Cancel, NoRig }

    // Chosen here: how long a motion of a model with no animation row lasts. Without it such a cast would end in the
    // update it started, and an AI skill node with no cooltime and no standby (23000046's skill idx 7 in
    // AI_CerberosThreeHeadBrown.xml, its data cooldown 0) would cast again on every field tick, its hits with no
    // warning before them.
    public const long NoRigMotionMs = 1000;

    public static bool CastsWithoutSequence(IEnumerable<SkillMetadataMotion> motions) =>
        motions.All(motion => string.IsNullOrEmpty(motion.MotionProperty.SequenceName));

    public static CastStart StartOf(IEnumerable<SkillMetadataMotion> motions, Func<bool> playSequence, bool hasRig = true) =>
        CastsWithoutSequence(motions) ? CastStart.FireNow
        : !hasRig ? CastStart.NoRig
        : playSequence() ? CastStart.Play : CastStart.Cancel;

    // The attacks a motion of a model without keys fires (CastStart.NoRig): each of them, in order.
    public static IEnumerable<byte> KeylessAttacks(SkillMetadataMotion motion) {
        for (int i = 0; i < motion.Attacks.Length && i < byte.MaxValue; i++) {
            yield return (byte) i;
        }
    }

    // A motion that names no sequence in a level whose other motions name one plays nothing: the client starts the skill
    // state with an empty name (StateSkill::FUN_1417f0940), so no key comes and no attack fires, and the state ends at
    // its 5 s limit (StateSkill::FUN_1417ee120). KR Mason 50102201 (the light circle npc 24120004) is the one such level:
    // motion 0 Attack_01_A, motion 1 with none. Such a motion is not sent; the cast ends with the motion before it.
    public static bool MotionPlaysNothing(IReadOnlyList<SkillMetadataMotion> motions, int motion) =>
        motion < motions.Count && string.IsNullOrEmpty(motions[motion].MotionProperty.SequenceName) && !CastsWithoutSequence(motions);

    // The last accepted cast that plays a motion: the times of its keys, its speed and when it came.
    public readonly record struct LastMotion(int SkillId, float NextKey, float SelfKey, float SequenceSpeed, long AttackSpeed, long ServerTick, int CastTick, int MoveType = 0, int? CountedTick = null);

    // The earliest time of a key in a motion's sequence, null when the sequence lacks it.
    public static float? KeyTime(IEnumerable<AnimationKey> keys, string name) {
        float? time = null;
        foreach (AnimationKey key in keys) {
            if (string.Equals(key.Name, name, StringComparison.OrdinalIgnoreCase) && (time == null || key.Time < time)) {
                time = key.Time;
            }
        }
        return time;
    }

    // The key times after which another skill and the same skill are taken; null for a sequence with none.
    public static (float Next, float Self)? MotionKeys(IReadOnlyCollection<AnimationKey> keys) {
        float? next = KeyTime(keys, "inputcombo") ?? KeyTime(keys, "combo") ?? KeyTime(keys, "end");
        if (next == null) {
            return null;
        }
        float? loopStart = KeyTime(keys, "loopstart");
        float? loopEnd = KeyTime(keys, "loopend");
        float self = KeyTime(keys, "selfinputcombo") ?? next.Value;
        if (loopStart == null || loopEnd == null || loopEnd <= loopStart) {
            return (next.Value, self);
        }
        float loop = loopEnd.Value - loopStart.Value;
        return (next > loopEnd ? next.Value - loop : next.Value, self > loopEnd ? self - loop : self);
    }

    // A cancelled cast takes no more attack packets once this time has passed since its cancel. KMS2 still answers
    // an attack that comes up to 0.87 s after the cancel of its cast with damage (the latest of 23 such casts, target
    // packets only); the 2 s is chosen here, well above it, since the time is taken between two arrivals.
    public const long CancelledAttackWindowMs = 2000;

    // Whether the caster's own client gets the SkillCancel of a cast. KMS2 answers none of the cancels a client
    // sends (Skill 4) to that client; the players around get it. The cancel of a state skill, which the server
    // ends itself, goes to everyone, its owner too.
    public static bool CancelGoesToCaster(bool endedByServer) => endedByServer;

    // flightMs: for a magic's own packets (target and region path), the cast's longest magic path flight
    // (SkillHitBudget.FlightMs) and SkillHitRules.MagicLagAllowanceMs. The cancel removes only the magics that may still be cancelled (CMagicModel::CanCancel,
    // magicdata.cpp:2574, via RemoveCasterModels at state end, stateskill.cpp:520): one already flying or with a delay
    // goes on, and the attacks not yet launched start at the cancel (SetTargetStartTicks, stateskill.cpp:525-534), so
    // their hits and ends come up to their flight after it. Attack point packets come only inside the state.
    public static bool CancelledRefuses(long cancelTick, long tick, long flightMs = 0) =>
        cancelTick != 0 && tick - cancelTick > CancelledAttackWindowMs + Math.Max(0, flightMs);

    // dependOnCasterState of a splash (the client loads it and shows no use): the region ends when its caster leaves the
    // skill state. In 4,532 regions of the three Rune Blader skills 10900151, 10900153 and 10900155 in GMS2 packets it
    // is the state the caster's client last synced, not the cancel packet: a cancel with the next cast right behind it
    // leaves the region its whole life, and a caster who walks on, jumps or is hit (no cancel is sent then) loses it at
    // its next fire. A cast taken counts as the skill state until the next sync. A caster who is dead or held by a stun
    // here holds none, whatever its client syncs.
    // Chosen here: a cast played to its end keeps its region. At 1.5 times the speed the 3.5 s of 10100081 are over after
    // 2.3 s, while its region fires for 2.9 s from the start of it; no packets show such a cast, and the motions of the
    // three skills above outlast their regions at every speed.
    public static bool HoldsRegions(ActorState synced, bool castSinceSync, bool playedOut, bool dead, bool stunned) =>
        !dead && !stunned && (castSinceSync || playedOut || synced == ActorState.PcSkill);

    // Whether a caster who left the skill state at a tick had played the motion to its end. The syncs come about every
    // 100 ms, so one that comes that much early still counts.
    public const long PlayedOutSlackMs = 100;
    public static bool PlayedOut(long tick, long motionEndTick) => motionEndTick != long.MaxValue && tick >= motionEndTick - PlayedOutSlackMs;

    // The highest attack speed a motion is played at (calc_pc_asiR): 150. The global client's formula also gets the
    // field's type and has no such limit on a field of type 14.
    public const long MaxMotionAttackSpeed = 150;

    public static long MotionAttackSpeed(bool global, long attackSpeed, MapType? field) =>
        global && field == MapType.Event2 ? attackSpeed : Math.Min(attackSpeed, MaxMotionAttackSpeed);

    // The speed of a motion (calc_pc_asiR): the attack speed (MotionAttackSpeed) scales it, 0.1 times at least.
    public const int UnscaledMoveType = 3;

    public static float MotionSpeed(float sequenceSpeed, long attackSpeed, int moveType = 0) {
        float speed = sequenceSpeed > 0 ? sequenceSpeed : 1f;
        return moveType == UnscaledMoveType ? speed : speed * Math.Max(attackSpeed / 100f, 0.1f);
    }

    public static long MotionRequiredGap(float keySeconds, float speed) {
        return (long) MathF.Round(keySeconds / speed * 1000) - MotionSlackMs;
    }

    // The time a cast comes before the last cast's motion lets the next one in (ArrivalShortfall). A skill that is
    // active at once (ImmediateActive) is taken at any time, as in KMS2. The higher of the attack speed at the last
    // cast and now counts.
    public static long MotionShortfall(LastMotion last, int skillId, bool immediateActive, long attackSpeed, int castTick, long serverTick, bool ticksCount = false) {
        if (immediateActive) {
            return 0;
        }
        return ArrivalShortfall(castTick, last.CastTick, serverTick, last.ServerTick, MotionRequiredMs(last, skillId, attackSpeed), ticksCount, last.CountedTick);
    }

    // The time the last cast's motion takes before a cast of the skill.
    public static long MotionRequiredMs(LastMotion last, int skillId, long attackSpeed) {
        float key = last.SkillId == skillId ? last.SelfKey : last.NextKey;
        return MotionRequiredGap(key, MotionSpeed(last.SequenceSpeed, Math.Max(last.AttackSpeed, attackSpeed), last.MoveType));
    }

    // Whether the cast comes too early for a session with nothing left in its LagBudget.
    public static bool MotionRefuses(LastMotion last, int skillId, bool immediateActive, long attackSpeed, int castTick, long serverTick) {
        return MotionShortfall(last, skillId, immediateActive, attackSpeed, castTick, serverTick) > 0;
    }

    // What the timing of a cast comes to. needMs: the longer of its motion and cooldown shortfalls. A cast on time
    // is taken. One that is early by the client's own ticks is refused. One that only arrives early is taken while
    // the session's LagBudget holds the time it is early by, unless the client's clock runs fast (ClockRate): its
    // ticks say nothing then, and the arrivals alone count.
    public static string? TimingRefusal(long needMs, bool clockFast, LagBudget lag, long now) {
        if (needMs <= 0) {
            return null;
        }
        if (needMs == ClientRefused) {
            return "too early, with a tick too far back";
        }
        if (clockFast) {
            return $"arrives {needMs} ms early and the client's clock runs fast";
        }
        return lag.TryDraw(needMs, now) ? null : $"arrives {needMs} ms early, {lag.Level(now)} ms of lag allowance left";
    }

    // The skills whose cooldown is checked as a job skill's: those of a job's tree and the job skill ids.
    public static bool IsJobSkill(int skillId, bool inAnyTree) => inAnyTree || skillId is >= 10000000 and <= 11999999;

    // A tick sync of a running cast pays the cast's spirit and stamina again only for a skill that continues
    // while held, as KMS2 does; no other skill and no other cost is paid twice.
    public static bool SyncPays(bool continueSkill) => continueSkill;

    // Whether a held repeat's tick sync waits for the skill's cooldown or a recharge use (ConfigManager.SyncTimingRefusal):
    // the client holds the loop for any skill but one that continues while held or a charging skill
    // (stateskill.cpp:917: !bReady && cooldown > 0 && !chargingSkill).
    public static bool SyncWaitsForCooldown(bool continueSkill, bool chargingSkill) => !continueSkill && !chargingSkill;

    // Whether the client can send a tick sync for the cast's motion (StateSkill, stateskill.cpp:867-927: at a loop
    // end only): its sequence loops (heldIntervalMs above 0, ConfigManager.HeldInterval), the skill continues while
    // held, or the motion's loop is not known (loopUnknown, ConfigManager.LoopUnknown: a motion with a loop count
    // sends one at each loop end with no continue). Refused only for a sequence known to have no loop.
    public static bool SyncLoops(long heldIntervalMs, bool continueSkill, bool loopUnknown = false) =>
        heldIntervalMs > 0 || continueSkill || loopUnknown;

    // The spirit a cast costs, as the client works it out before it sends the cast (CSkillSystem, 0x14176b960):
    // the skill's cost less the flat value of the cost invokes, less the cost times (the invokes' rate minus the
    // summed consume spirit rate of the buffs held), in float, cut to a whole number, never below 0.
    public static int SpiritCost(long cost, int invokeValue, float invokeRate, float buffRate) {
        float rate = -1.0f * buffRate + invokeRate;
        long result = (long) ((float) (cost - invokeValue) - (float) cost * rate);
        return (int) Math.Clamp(result, 0, int.MaxValue);
    }

    // A skill with hand weapons in its condition (skill basic condition weapon lh rh) is cast only while one of
    // those rows fits the weapons held: each hand of the row is 0 (any) or the subtype held in that hand, and
    // the client sends no cast otherwise (CSkillSystem cast check 0x14176a8c0, answer 0x1c). A left hand that
    // holds the right hand's item (a two-handed weapon) counts as empty.
    // A row that needs the right hand does not fit while a buff disables the right hand's slot (5), nor one that needs
    // the left hand while the left hand's (4) is (IsItemSlotDisabled, skillslot.cpp:3285-3293).
    public static bool WeaponRefuses(IReadOnlyCollection<(int LeftHand, int RightHand)> weapons, int heldLeft, int heldRight, int disabledSlot = 0) {
        return weapons.Count > 0 && !weapons.Any(weapon =>
            (weapon.RightHand == 0 || weapon.RightHand == heldRight) && (weapon.LeftHand == 0 || weapon.LeftHand == heldLeft)
            && !(weapon.RightHand != 0 && disabledSlot == (int) EquipSlot.RH) && !(weapon.LeftHand != 0 && disabledSlot == (int) EquipSlot.LH));
    }

    // The same check on the weapon action the client holds (PC::UpdateWeaponAction, pc.cpp:2839): each hand is
    // the subtype of the item worn there, 0 when the character cannot use that item (PC::CanUseItem) or the left
    // hand holds the right hand's item; the left hand is dropped when the weapon action table does not allow it
    // with the right hand; and the action is the table's row of exactly those hands. With no such row the client
    // holds no action, and a skill with weapon rows is not cast at all (cast check 0x14176a8c0, answer 0x1c).
    public static bool WeaponRefuses(IReadOnlyCollection<(int LeftHand, int RightHand)> weapons, WeaponActionTable.Action? held, int disabledSlot = 0) {
        if (weapons.Count == 0) {
            return false;
        }
        return held == null || WeaponRefuses(weapons, held.LeftHand, held.RightHand, disabledSlot);
    }

    // The subtypes PC::UpdateWeaponAction gives the two hands before the table is asked: an item the character
    // cannot use counts as none, and a left hand that holds the right hand's item (a two-handed weapon) as empty.
    public static (int Right, int Left) HandTypes(int rightType, long rightUid, bool rightUsable, int leftType, long leftUid, bool leftUsable) {
        int right = rightUsable ? rightType : 0;
        int left = !leftUsable || (leftUid != 0 && leftUid == rightUid) ? 0 : leftType;
        return (right, left);
    }

    // A skill with a spirit threshold in its condition (skill basic condition sp) is cast only with at least that
    // much spirit, the threshold being cut by the spirit cost reductions as the cost is (SpiritCost); the
    // client sends no cast otherwise (the same check, answer 0xb).
    public static bool SpiritThresholdRefuses(long reducedThreshold, long currentSpirit) => reducedThreshold > 0 && reducedThreshold > currentSpirit;

    // A held, enabled buff that lists the skill among the ones it disables stops the cast: the client does not
    // send it (CSkillSystem cast check, answer 0x1f).
    public static bool DisabledByBuff(IEnumerable<int[]?> heldLists, int skillId) {
        foreach (int[]? list in heldLists) {
            if (list != null && Array.IndexOf(list, skillId) >= 0) {
                return true;
            }
        }
        return false;
    }

    // A proc whose begin condition has useTargetCountFactor (KR: the conditionSkill rows of 10200205, 10200206,
    // 10700001, 10700002, 10700181 and 10700182) rolls its probability times the server constant
    // invokeEffectTargetCountFactor<n>, n the number of targets the attack hit (KR: 1, 0.5, 0.33 ... 0.1 for 1 to
    // 10), so a hit on more targets does not proc more often in all. The client reads the flag but leaves the roll
    // to the server. Chosen here: more than 10 targets take the factor of 10, no target the factor of 1, and a
    // factor the server table does not give (0) counts as 1.
    public static float TargetCountFactor(ConstantsTable constants, int targetCount) {
        float factor = targetCount switch {
            <= 1 => constants.invokeEffectTargetCountFactor1,
            2 => constants.invokeEffectTargetCountFactor2,
            3 => constants.invokeEffectTargetCountFactor3,
            4 => constants.invokeEffectTargetCountFactor4,
            5 => constants.invokeEffectTargetCountFactor5,
            6 => constants.invokeEffectTargetCountFactor6,
            7 => constants.invokeEffectTargetCountFactor7,
            8 => constants.invokeEffectTargetCountFactor8,
            9 => constants.invokeEffectTargetCountFactor9,
            _ => constants.invokeEffectTargetCountFactor10,
        };
        return factor > 0 ? factor : 1f;
    }

    // A begin condition's probability roll: it holds when the roll (0 to 1) is at most the probability times the
    // factor (TargetCountFactor, else 1).
    public static bool ProcHolds(float probability, float factor, double roll) {
        return roll <= probability * factor;
    }

    // An on-damage effect counts as targets hit only the targets the attack dealt damage to: one that evaded, was
    // immune or took 0 is not hit (chosen here, as such a target gets no on-damage effect either). An attack with no
    // damage (SkillDamage::HasDamage false) lands as a Normal hit of 0 (Actor.ApplyDamage): that hit counts, else
    // the target debuff of such an attack never lands (KR 10600281 Sticky Monster, 10900261, 11100101, 11100241).
    public static bool DealtDamage(DamageRecord record, IActor target) {
        if (!record.Targets.TryGetValue(target.ObjectId, out DamageRecordTarget? targetRecord)) {
            return false;
        }
        if (!DamageCalculator.HasDamage(record.AttackMetadata.Damage)) {
            return targetRecord.Damage.Any(x => x.Type is DamageType.Normal or DamageType.Critical);
        }
        return targetRecord.Damage.Any(x => x.Amount > 0);
    }

    public static int DamagedCount(DamageRecord record, IActor[] targets) {
        return targets.Count(target => DealtDamage(record, target));
    }

    // A running ShutdownSkillItem event stops the skill of an item it lists (answer 0x2f7). The client checks the
    // record's item in its inventory before the cast (MyPC::FUN_141525580, client/ms2/mypc.cpp:2507), so the first
    // motion only; itemId is the inventory item's id, null when the cast has no item there (the pet's bag is not
    // looked at). events is asked only for such a cast.
    public static bool ItemShutdownRefuses(bool laterMotion, int? itemId, Func<IEnumerable<GameEvent>> events) {
        return !laterMotion && itemId is { } id && EventSaleRules.SkillItemShutdown(events(), id);
    }

    // A skill that names fields is cast only in one of them: the client does not send it elsewhere (cast check
    // answer 0x17). A code of 0 names no field.
    // The client does not cast a skill that takes its caster off the ride (kinds unrideOnUse) while it rides: it
    // asks to get off and casts once it is off (MyPC::FUN_141525580). A skill of one of the client's unride main
    // types counts as one whatever its unrideOnUse says (SkillData::IsUnrideOnUse). Chosen here: only on the
    // caster's own item ride; a passenger and a ride a buff gave are not refused.
    public static bool RideRefuses(bool unrideOnUse, int mainType, bool onOwnItemRide) {
        return (unrideOnUse || PlayedClientSkills.UnrideMainType(mainType)) && onOwnItemRide;
    }

    // The client does not cast a recharge skill while its cooldown runs and either no use is left or the skill's
    // defaultRechargingCooldownTime has not passed since its last use (MyPC::vfunc_102 with
    // CSkillSystem::CanUseRechargeSkill). The time a cast comes too early by, by the server's count of the uses:
    // usesOut and endTick are the settled record (SettleRecharge), 0 uses out is no cooldown.
    // Chosen here: a cast is taken up to JobCooldownSlackMs before a use comes back.
    public static long RechargeEmptyShortfall(int usesOut, int maxCount, long endTick, long tick) {
        if (maxCount <= 0 || usesOut < maxCount) {
            return 0;
        }
        return Math.Max(0, endTick - JobCooldownSlackMs - tick);
    }

    // The time a recharge skill's cast comes before its gap after the last use is over (ArrivalShortfall).
    // Chosen here: the cast is taken from ShortCooldownShare of the gap on, as for a short cooldown.
    public static long RechargeGapShortfall(float gapSeconds, int castTick, int lastCastTick, long serverTick, long lastServerTick, bool ticksCount = false, int? countedTick = null) {
        long requiredMs = RechargeGapMs(gapSeconds);
        return requiredMs <= 0 ? 0 : ArrivalShortfall(castTick, lastCastTick, serverTick, lastServerTick, requiredMs, ticksCount, countedTick);
    }

    // The time after a recharge skill's use at which its next one is taken.
    public static long RechargeGapMs(float gapSeconds) => gapSeconds <= 0 ? 0 : (long) (gapSeconds * 1000 * ShortCooldownShare);

    // The main types the field's skillUseDisable lists, as the client keeps them: bit n for main type n
    // (CFieldData load, fielddata.cpp:708). A value outside 0..31 sets no bit here (the client's shift is undefined there).
    public static int FieldTypeMask(int[]? mainTypes) {
        int mask = 0;
        foreach (int type in mainTypes ?? []) {
            if (type is >= 0 and < 32) {
                mask |= 1 << type;
            }
        }
        return mask;
    }

    // The client refuses a cast whose main type has its bit in the enabled buffs' skillUseDisable masks or the
    // field's (PCBase::GetSkillUseDisableMask, CSkillSystem cast check answer 0x1e).
    // Only a cast's first motion is checked: the client checks the type when a cast starts and sends the next motion
    // of the same cast (motion point 1 and on) without it (CStateSkill, stateskill.cpp:2977), so a mask that lands
    // between motions does not stop the cast the client goes on playing. laterMotion: see LaterMotion.
    public static bool TypeDisabled(int buffMask, int fieldMask, int mainType, bool laterMotion = false) {
        if (laterMotion) {
            return false;
        }
        int mask = buffMask | fieldMask;
        return mask != 0 && mainType is >= 0 and < 32 && (mask & (1 << mainType)) != 0;
    }

    // A Use is the next motion of a cast only when the server took an earlier motion of it: the client sends the
    // next motion with the cast's own id, skill and the motion point one on (StateSkill::FUN_1417ee120,
    // stateskill.cpp:2971). A Use with a motion point past 0 and no such cast held is a cast start and is checked as one.
    public static bool LaterMotion(int motionPoint, int skillId, int? heldSkillId, int heldMotionPoint) {
        return motionPoint != 0 && heldSkillId == skillId && heldMotionPoint < motionPoint;
    }

    // A skill with an EP cost is not cast on a field whose <ui> has useEPSkill="0" (map metadata Limit.Dash): the
    // client answers 3 before it tests the EP held (CSkillSystem::FUN_14176a530, skillslot.cpp:3111-3115).
    public static bool EpFieldRefuses(bool fieldUsesEp, long epCost) {
        return !fieldUsesEp && epCost != 0;
    }

    public static bool MapRefuses(int[] maps, int mapId) {
        return maps.Any(code => code != 0) && Array.IndexOf(maps, mapId) < 0;
    }

    // The item a cast uses up must be there before any other cost is paid: named, in the pet's bag or the caster's
    // own, and an item whose own skill is the one cast. The client casts an item's skill only from that item: every
    // item skill request takes the item's skill id (inventory.cpp:1321-1391 Unk_Inventory::FUN_140a62d30,
    // FUN_140a63000, FUN_140a63360; CPetInventory::UseItemSkill, petmanager.cpp:659), and the bind confirm box sends
    // the same record's skill again (MyPC, mypc.cpp:1183; UIMessageBox::HandleUseBindItemSkillButton). Before, any
    // owned item paid for any item skill. The level is not compared: those requests ask for level 1 whatever the
    // item's level.
    public static bool ItemMissing(bool consumesItem, long itemUid, ItemMetadata? item, int skillId) {
        return consumesItem && (itemUid == 0 || item?.Skill == null || item.Skill.Id != skillId);
    }

    // The health a cast costs: the skill's rate (negative in the data) of the current health.
    public static int HpCost(long currentHp, float hpRate) => (int) (currentHp * Math.Abs(hpRate));

    // Chosen here: a cast whose health cost would leave no health is refused.
    public static bool HpCostRefused(long currentHp, int cost) => cost > 0 && cost >= currentHp;

    // Skill 20000011 is the one cast the client sends without its cast checks: PCBase::FUN_1416788d0 builds its
    // record straight from a jump, a fall or an auto climb off a ride (pcbase.cpp:4094, statejump.cpp:250,
    // statefall.cpp:188, mypc.cpp:3526), so ConditionRefusal leaves it out.
    public const int UncheckedCastSkill = 20000011;

    // The begin condition tests the client makes on a cast's first motion and the server had not
    // (CSkillSystem::FUN_14176a8c0, skillslot.cpp:3215-3259), with the client's answer: not on the shadow continent
    // (0x15, the field's continent has shadowContinent="1"), not on a field with checkFly (0x16), on a battle mount
    // without allowBattleRidingState (0x19), off one with onlyBattleRidingState (0x1a), and below 1 health (5).
    // An honest client never sends such a cast, so these refuse only a forged one. null: none refuses.
    public static int? ConditionRefusal(int skillId, bool laterMotion, bool onlyShadowWorld, bool onShadowContinent, bool onlyFlyableMap, bool fieldCanFly,
            bool allowOnBattleMount, bool onlyOnBattleMount, bool battleRiding, long currentHp) {
        if (laterMotion || skillId == UncheckedCastSkill) {
            return null;
        }
        if (onlyShadowWorld && !onShadowContinent) {
            return 0x15;
        }
        if (onlyFlyableMap && !fieldCanFly) {
            return 0x16;
        }
        if (battleRiding && !allowOnBattleMount) {
            return 0x19;
        }
        if (!battleRiding && onlyOnBattleMount) {
            return 0x1a;
        }
        if (currentHp < 1) {
            return 5;
        }
        return null;
    }

    // The content id that, while shut, makes the client count no shard skill (MyPC::GetLapenshardSkillLevel, mypc.cpp:4335).
    public const short LapenshardSkillContent = 0x5b;

    // A skill a worn shard gives is not cast on a PvP field (CSkillSystem::FUN_14176a8c0, skillslot.cpp:3265-3269,
    // answer 0x1b; CFieldData::FUN_1403744a0 is mapType 9). The client looks up the skill id among the item skills of
    // the worn shards whose EquipPart is 1 alone (MyPC::UpdateLapenshardGrades, mypc.cpp:4292; an item skill with no
    // skillLevel is level 1, so every one counts). In the KR and GMS2 data only the 60 EquipPart 1 shards (the red
    // ones, itemdata 410) have an item skill, so every worn shard's skill is read and EquipPart is not ingested. The
    // client counts none while content 0x5b is shut (it then has no shard skill to cast at all). An honest client
    // never sends such a cast, so this refuses only a forged one.
    public static bool LapenshardFieldRefuses(int skillId, bool laterMotion, bool pvpField, bool contentShut,
            IEnumerable<ItemMetadataSkill?> wornShardSkills) {
        if (laterMotion || skillId == UncheckedCastSkill || !pvpField || contentShut) {
            return false;
        }
        return wornShardSkills.Any(skill => skill != null && skill.Id == skillId);
    }

    // The feature whose test (id 0xd3) the client makes before it counts a worn shard's skill (JobSystemCli, jobsystemcli.cpp:70, :99).
    public const string LapenshardFeature = "Lapenshard01";

    // The main types whose skills need no learning: SkillData::FUN_1407e9f30 (skilloverlapcompare.cpp:1111) is false
    // for them, and JobSystemCli::vfunc_2 passes such a skill at once (the ingest's PlayerSkillSources.NoLearnMainTypes).
    public static readonly HashSet<int> NoLearnMainTypes = [1, 3, 4, 5, 7, 10, 11, 13, 14, 15, 17, 18, 19];

    // A shard's skill (the item skill of a shard with an itemLapenshardUpgrade row; in the KR data 120010001-120010023,
    // all of main type 2) of a main type that needs learning is one the client casts only while it holds it:
    // CSkillSystem::FUN_141764e30 (skillslot.cpp:2084) asks JobSystemCli::vfunc_2 (jobsystemcli.cpp:80), which finds it
    // in no skill set, no tree and no sub skill, so only a worn shard of it passes, with feature 0xd3 on and content 0x5b
    // open; vfunc_1 (:56) then gives the cast the highest worn grade of it (MyPC::UpdateLapenshardGrades, mypc.cpp:4292).
    // Every worn shard's skill is read here, a superset of the client's EquipPart 1 shards (as LapenshardFieldRefuses),
    // and an item skill of level 0 counts as 1. The client's inventory path (Unk_Inventory::FUN_140a62d30,
    // inventory.cpp:1310) casts the skill of a bag consumable, skill or ride item at level 1 through CreateSkillRecord
    // (skillslot.cpp:2142), which asks no vfunc_2: a cast at level 1 or below naming a bag item that gives the skill and
    // is no shard (bagItemGivesIt) is not refused. Refused: the first motion of such a skill in no tree with the feature
    // off or the content shut, with no worn shard of it, or above the highest worn grade.
    public static bool ShardSourceRefuses(int skillId, short castLevel, bool laterMotion, bool inAnyTree, bool shardSkill,
            bool bagItemGivesIt, bool featureOn, bool contentShut, IEnumerable<ItemMetadataSkill?> wornShardSkills) {
        if (laterMotion || inAnyTree || !shardSkill || bagItemGivesIt || skillId == UncheckedCastSkill) {
            return false;
        }
        if (!featureOn || contentShut) {
            return true;
        }
        int grade = wornShardSkills.Where(skill => skill != null && skill.Id == skillId)
            .Select(skill => Math.Max((int) skill!.Level, 1)).DefaultIfEmpty(0).Max();
        return grade == 0 || castLevel > grade;
    }

    // FUN_14176a8c0's answer 0x20 (skillslot.cpp:3321-3326): a skill of the player's job at job level 2 (awakening;
    // JobSystem::FindSkill finds main and sub skills, a sub skill carrying its parent's level) is not cast on a field
    // whose instance type is GuildPvp (the RequestFieldEnter type the client keeps, DAT_143ab287c == 7). The server's
    // job table lists the awakening skills (main and sub) of the job as the client's job level 2 set for a second job
    // change, a subset of it for a first, so it never refuses what the client allows.
    public static bool GuildPvpAwakeningRefuses(int skillId, bool laterMotion, bool guildPvpField, Func<IEnumerable<JobTable.Skill>?> awakening) {
        if (laterMotion || !guildPvpField) {
            return false;
        }
        return awakening()?.Any(skill => skill.Main == skillId || skill.Sub.Contains(skillId)) ?? false;
    }

    // FUN_14176a8c0's answer 0x21 (skillslot.cpp:3327-3336): a skill of main type 4 (an object weapon's skill) is cast
    // only while a weapon is held whose item skill is this skill (CItemData::FUN_14053dc90). Only the id is compared:
    // the client does not compare the level, and it refuses no other skill while one is held.
    public const int ObjectWeaponMainType = 4;

    public static bool HeldWeaponRefuses(int skillId, bool laterMotion, int mainType, int? heldWeaponSkillId) {
        return !laterMotion && mainType == ObjectWeaponMainType && heldWeaponSkillId != skillId;
    }

    // The client's buffs follow the server's by packet, so for a moment after a change the two disagree: a buff the
    // server just lost (removed, expired or turned off) the client may still hold, and one the server just gained the
    // client may not hold yet. Chosen here: a buff state that changed this long ago or less counts both ways.
    public const long BuffStateSlackMs = 1500;

    // A change at changeTick (null: none recorded) is recent enough that the client may not have seen it.
    public static bool ChangedWithinSlack(long? changeTick, long tick) => changeTick is { } changed && tick - changed <= BuffStateSlackMs;

    // The begin condition's effect tests on a cast's first motion (CSkillSystem::FUN_14176a8c0, skillslot.cpp:3150-3215):
    // each requireEffect code must be an enabled buff held (CBuffMgr HasEnabledWithId, answer 0x14), and no enabled
    // buff held may be of a hasNotAdditionalEffectGroup group (HasEnabledInGroup, answer 0x18). heldOrJustLost: an
    // enabled buff of the id is held, or one was lost within BuffStateSlackMs; groupHeldSettled: an enabled buff of
    // the group is held and none of the group was gained within it. null: none refuses.
    public static int? EffectRefusal(int skillId, bool laterMotion, int[]? requireEffects, Func<int, bool> heldOrJustLost,
            int[]? notEffectGroups, Func<int, bool> groupHeldSettled) {
        if (laterMotion || skillId == UncheckedCastSkill) {
            return null;
        }
        if (requireEffects != null && requireEffects.Any(id => !heldOrJustLost(id))) {
            return 0x14;
        }
        if (notEffectGroups != null && notEffectGroups.Any(groupHeldSettled)) {
            return 0x18;
        }
        return null;
    }

    // An item skill's recovery on a full pool (CSkillSystem::FUN_14176a8c0, skillslot.cpp:3059-3082): for each effect
    // of the level's own list (actionAdditional; the pack's level conditionSkill, the same ids for every KR item skill),
    // in order, the first pool the effect recovers (health, else spirit, else stamina, by value or rate) is tested,
    // and a full one refuses the use: answer 8, 9 or 10. An effect that recovers nothing is skipped. null: none
    // refuses. Each pool is (current, total).
    public static int? RecoveryFullRefusal(IEnumerable<AdditionalEffectMetadataRecovery?> recoveries, (long Current, long Total) health,
            (long Current, long Total) spirit, (long Current, long Total) stamina) {
        foreach (AdditionalEffectMetadataRecovery? recovery in recoveries) {
            if (recovery == null) {
                continue;
            }
            if (recovery.HpValue != 0 || recovery.HpRate != 0) {
                if (health.Total <= health.Current) {
                    return 8;
                }
            } else if (recovery.SpValue != 0 || recovery.SpRate != 0) {
                if (spirit.Total <= spirit.Current) {
                    return 9;
                }
            } else if (recovery.EpValue != 0 || recovery.EpRate != 0) {
                if (stamina.Total <= stamina.Current) {
                    return 10;
                }
            }
        }
        return null;
    }

    // Every skill of every job's tree, main and sub.
    public static HashSet<int> TreeSkills(JobTable jobTable) {
        var skills = new HashSet<int>();
        foreach (JobTable.Entry entry in jobTable.Entries.Values) {
            foreach (JobTable.Skill[] jobSkills in entry.Skills.Values) {
                foreach (JobTable.Skill skill in jobSkills) {
                    skills.Add(skill.Main);
                    skills.UnionWith(skill.Sub);
                }
            }
        }
        return skills;
    }

    // One job's tree: each main skill to itself and each sub skill to its main skill. The awakening rank counts
    // only for an awakened job.
    public static Dictionary<int, int> MainSkills(JobTable.Entry entry, bool awakening) {
        var mainOf = new Dictionary<int, int>();
        foreach ((SkillRank rank, JobTable.Skill[] jobSkills) in entry.Skills) {
            if (rank == SkillRank.Awakening && !awakening) {
                continue;
            }
            foreach (JobTable.Skill skill in jobSkills) {
                foreach (int sub in skill.Sub) {
                    mainOf.TryAdd(sub, skill.Main);
                }
            }
        }
        foreach ((SkillRank rank, JobTable.Skill[] jobSkills) in entry.Skills) {
            if (rank == SkillRank.Awakening && !awakening) {
                continue;
            }
            foreach (JobTable.Skill skill in jobSkills) {
                mainOf[skill.Main] = skill.Main;
            }
        }
        return mainOf;
    }

    // A cast of a skill in no job tree is refused when no client path gives the skill to a player (the ingest's
    // NoPlayerSource, PlayerSkillSources): an NPC or boss skill, or one only the server casts from a condition or an effect.
    public static bool SourceRefuses(bool inAnyTree, bool noPlayerSource) => !inAnyTree && noPlayerSource;

    // A skill only a mount's skill set gives (RideSkillSets, PlayerSkillSources.RideOnlySkills) is one the client
    // holds from the get-on (MyPC::vfunc_120, mypc.cpp:3299) to the ride-off (vfunc_121, :3351): its first motion is
    // refused off a mount with one of those sets. A later motion is not: a ride-off during the cast keeps it going.
    public static bool RideSetRefuses(bool laterMotion, bool inAnyTree, int[]? rideSkillSets, int? rideSkillSet) =>
        !laterMotion && !inAnyTree && rideSkillSets is { Length: > 0 } && (rideSkillSet is not { } held || !rideSkillSets.Contains(held));

    // A cast of a skill that is in a job's skill tree is refused when the caster's own tree lacks it or holds
    // it at a lower level. A skill in no tree (mount, lift-up, a skill a buff gives or changes to) is not checked.
    // learnedLevel: the level in the caster's tree (a sub skill's is its main skill's) with the levels the worn items
    // give it (SkillManager.RaisedLevel), null when not in it.
    public static bool TreeRefuses(bool inAnyTree, short? learnedLevel, short castLevel) => TreeRefuses(inAnyTree, learnedLevel, castLevel, 0);

    // The hold attack (the constants' HoldAttackSkillID, level 1) is a skill the client casts by id from a hold, whatever
    // the thief's tree holds: StateHold::FUN_1417cce10 (stateholddata.cpp:417-446) sends it on the attack key, only for
    // job group 0x46 (Thief) and only with the record attached to the held npc (target id and node); the repeat while
    // it plays, StateSkill::FUN_1417f0230 (stateskill.cpp, job 0x46), copies the running record's attach. The attach
    // flag goes out whenever the attach id is not 0 (StateSkill::FUN_1417ebc00). The Thief tree lists the skill as a sub
    // skill (10700251's), so a thief whose tree lacks that main skill was refused. It passes the tree check only for a
    // thief, attached to an actor, while the server has the caster in a hold (state 32) or in the hold attack's own
    // state (state PcSkill, sub state Skill_HoldAttack): a cast repeated while the first plays arrives in that state.
    public static bool InHold(ActorState state, ActorSubState subState) =>
        state == ActorState.Hold || (state == ActorState.PcSkill && subState == ActorSubState.Skill_HoldAttack);

    public static bool IsHoldAttackCast(int skillId, short castLevel, int holdAttackSkillId, bool inHold, bool thief, bool attached, int attachId) =>
        inHold && thief && attached && attachId != 0 && holdAttackSkillId > 0 && skillId == holdAttackSkillId && castLevel == 1;

    // The basic attack of the weapon held is a skill the client casts by id at level 1 on the attack key, learnt or not
    // (PC::GetNormalAttackSkillId, pc.cpp:2877; StateWaitingSelect, statewaitingselect.cpp:117), and in a jump that skill's
    // jump skill (CSkillSystem::GetCastSkillId). The GMS2 trees of the Rune Blade and the Soul Binder list theirs (1000001 and
    // 1200001, in a jump 1000011 and 1200011), so one whose tree is empty could not attack. The KMS2 trees have none.
    public static bool IsNormalAttackCast(int skillId, short castLevel, int normalAttackSkillId, int normalAttackJumpSkillId) =>
        castLevel == 1 && skillId > 0 && (skillId == normalAttackSkillId || normalAttackSkillId > 0 && skillId == normalAttackJumpSkillId);

    // TreeRefuses with the hold attack's exception (IsHoldAttackCast).
    public static bool TreeRefuses(bool inAnyTree, short? learnedLevel, short castLevel, short setLevel, bool holdAttack) =>
        !holdAttack && TreeRefuses(inAnyTree, learnedLevel, castLevel, setLevel);

    // setLevel: the level the caster's current skill set gives the skill (SkillSetTable.Level), 0 for none. The client
    // takes a tree skill the current set has as learnt (JobSystemCli::vfunc_2, jobsystemcli.cpp:80-95) and casts it at
    // the set's level before the tree's (vfunc_1, :58-77): KR set 99910231, which effect 99910231 gives, holds six
    // Wizard tree skills at level 1, cast by a holder whose tree has them at 0. Only the skill id the set lists counts,
    // not its sub skills, as in the client. A cast within the tree's level still passes: the set may have been taken
    // off just before the cast arrived.
    public static bool TreeRefuses(bool inAnyTree, short? learnedLevel, short castLevel, short setLevel) {
        if (!inAnyTree) {
            return false;
        }
        if (setLevel > 0 && castLevel <= setLevel) {
            return false;
        }
        return learnedLevel == null || learnedLevel <= 0 || castLevel > learnedLevel;
    }
}
