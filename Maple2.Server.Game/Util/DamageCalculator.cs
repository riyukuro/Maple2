using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Formulas;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Packets;

namespace Maple2.Server.Game.Util;

public static class DamageCalculator {
    // Npcs (not pets) use their own factor; players and pets keep the unconfirmed one.
    // Chosen here: below long.MaxValue, so the cast of a hit to long stays in range.
    public const double MaxHit = 9e18;

    internal static double AttackDamageFactor(bool npcCaster) => npcCaster ? Constant.NpcAttackDamageFactor : Constant.AttackDamageFactor;

    // The share of the target's defense a hit counts: the caster's piercing rate (stat 0x1f in thousandths, so 0.15 is
    // 15 %), lowered by the target's piercing resistance and capped at 30 %. The client's offense score divides by the
    // same 1 - min(rate, 0.3). No piercing counts the whole defense. A piercing resistance of -1 or below (the KMS2 PvP
    // buff 90000806 goes down to -1) leaves nothing to divide by: any piercing then counts the cap, none the whole defense.
    internal static double DefensePierce(double piercing, double piercingResistance) {
        if (piercing <= 0) {
            return 1;
        }
        return 1 - (1 + piercingResistance <= 0 ? 0.3 : Math.Min(0.3, piercing / (1 + piercingResistance)));
    }

    // The part of its full hit an npc (not a pet) deals, for a roll in [0, 1): even between 0.96 and 1.
    internal static double NpcAttackRoll(double roll) => 1 - Constant.NpcAttackDamageSpread * roll;

    // A shield takes a hit up to its value: what is left of the shield, what is left of the hit, and whether the
    // shield broke (nothing of it is left: the comments of the boss AI files say the effect goes when its health is 0).
    // A hit of no damage (none, negative or not a number) leaves the shield as it is.
    public static (long ShieldLeft, double DamageLeft, bool Broken) AbsorbShield(long shield, double damage) {
        if (!(damage > 0)) {
            return (shield, 0, false);
        }
        if (shield - (long) damage > 0) {
            return (shield - (long) damage, 0, false);
        }
        return (0, Math.Max(0, damage - shield), true);
    }

    // The shields a target holds take the damage, in the order held: what is left of it goes on to the health (0 when
    // the shields took it all). Each one that takes a part shows its new value, a broken one 0 before it goes.
    public static double ThroughShields(IActor target, double damage) {
        foreach (Buff buff in BuffManager.Shields(target.Buffs.EnumerateBuffs())) {
            if (!(damage > 0)) {
                return 0;
            }
            (buff.ShieldHealth, damage, bool broken) = AbsorbShield(buff.ShieldHealth, damage);
            // The client reads the shield value only with the shield flag set.
            target.Field.Broadcast(BuffPacket.Update(buff, BuffFlag.UpdateBuff | BuffFlag.UpdateShield));
            if (broken) {
                target.Buffs.EndShield(buff, broken: true);
            } else {
                target.Buffs.ShieldHit();
            }
        }
        return damage;
    }

    // The target's reduction of a hit's range type (item option and buff lines "Melee Reduction" 37 and "Ranged
    // Damage Reduction" 38), none for a hit of neither.
    internal static SpecialAttribute? RangeReductionOf(RangeType rangeType) => rangeType switch {
        RangeType.Melee => SpecialAttribute.ReduceMeleeDamage,
        RangeType.Range => SpecialAttribute.ReduceRangedDamage,
        _ => null,
    };

    // The target's reduction of a hit's element (the "... Damage Reduction" lines 28 to 33), none for a physical or
    // element-less hit.
    internal static SpecialAttribute? ElementReductionOf(Element element) => element switch {
        Element.Fire => SpecialAttribute.ReduceFireDamage,
        Element.Ice => SpecialAttribute.ReduceIceDamage,
        Element.Electric => SpecialAttribute.ReduceElectricDamage,
        Element.Holy => SpecialAttribute.ReduceHolyDamage,
        Element.Dark => SpecialAttribute.ReduceDarkDamage,
        Element.Poison => SpecialAttribute.ReducePoisonDamage,
        _ => null,
    };

    // The caster's physical or magical damage rate (a buff's OffensiveProperty papDamageR or mapDamageR plus the invoke
    // bonuses on them) raises its hits by that rate: the effect tooltips read 0.021 as "damage dealt +2.1 %".
    // A rate of -1 or below (70000095's -1) leaves nothing, so the hit keeps only its least.
    internal static double DamageRateFactor(double rate) => Math.Max(0, 1 + rate);

    // The target's damage taken rate of the hit's attack type (a buff's DefensiveProperty papDamageR or mapDamageR,
    // summed over the buffs held) takes that share of the hit away: the effect tooltips read 0.99 as "damage taken
    // from enemies -99 %" and 1 as "blocks physical damage". A negative rate adds to the hit (-0.5 takes 1.5 times);
    // a rate of 1 or more leaves nothing, so the hit keeps only its least.
    internal static double DamageTakenFactor(double rate) => Math.Max(0, 1 - rate);

    // The part of a hit the target takes after its range and element reductions (rates, 0.022 for 2.2 %). Each
    // reduction takes its part of what is left, and one of 100 % or more takes the whole hit. A negative one adds to
    // the hit: the boss shields of Zakum and Turka (50006000 to 50006005, 50006007 to 50006012, 50006014 to 50006019)
    // cut every element by 0.99 but one, which they take -5, -4 or -3 of (6, 5 or 4 times the hit); the tooltip of
    // 50006000 reads "damage -99 % by the protection, but very weak to fire attacks". The client
    // never computes damage, so the server chooses the formula.
    internal static double ReductionFactor(double rangeReduction, double elementReduction) {
        return (1 - Math.Min(rangeReduction, 1)) * (1 - Math.Min(elementReduction, 1));
    }

    internal static double ReductionFactor(IActor target, RangeType rangeType, Element element) {
        double Rate(SpecialAttribute? attribute) => attribute is { } value ? target.Stats.Values[value].Multiplier() : 0;
        return ReductionFactor(Rate(RangeReductionOf(rangeType)), Rate(ElementReductionOf(element)));
    }

    // The part of the target's maximum health a hit by target max hp (a skill attack's or a dot's
    // damageByTargetMaxHP) takes, cut by the caster's Reduce Damage By Target Max HP line (reduce_damage_by_
    // targetmaxhp). Intimidation's debuffs (10200061, 10200064: 9 % to 42 %, with the same cut to attack) and
    // 10200184 (50 %) put it on the monsters a Berserker hits, so their health-share hits weaken with their attack;
    // nothing read it before. 100 % or more leaves nothing; a negative rate adds nothing. The client never computes
    // damage, so the server chooses the formula.
    // The product is taken in double (a long times a float rounded a 50,000,000 health's 30 % to 15,000,001) and rounded
    // to 6 decimals before its fraction is dropped, so a share such as 60 % of 50,000 is 30,000, not 29,999.
    internal static long TargetMaxHpDamage(IActor caster, IActor target, double rate) {
        if (rate <= 0) {
            return 0;
        }
        double cut = Math.Clamp(caster.Stats.Values[SpecialAttribute.ReduceDamageByTargetMaxHp].Multiplier(), 0, 1);
        return (long) Math.Round((double) target.Stats.Values[BasicAttribute.Health].Total * rate * (1 - cut), 6);
    }

    // The premium dungeon's battle rides (maps 2000385 and 2000393): Thunder, Alon and Oscar. Their stats are neutral
    // (weapon attack 0, bonus attack 0, physical and magical attack 1) and their skills are rate 0 with a value only,
    // so the plain formula hits a statue of 50000 health for the value itself (2 to 10) and no statue dies before its
    // AI removes it. The statues' AI (AI_Suicide_01 to 04) removes them 10 s (29000144, round 1), 8 s (29000147,
    // round 2), 6 s (29000148, round 3) and 4.5 s (29000149, rounds 4 and 5) after they spawn.
    // Chosen here, an inferred scale that no retail hit number confirms: a player on one of these rides hits one of
    // these statues for 2.5 times the skill's KMS2 client value (skilldata/999.xml, three times the server data's) as a
    // percentage of its maximum health, so every ride can still kill a 4.5 s statue after walking to it (Thunder's
    // 30 + 24 % at the client values needed more hits than its cast time allows in 4.5 s). Every other target, map, ride
    // and value skill keeps its damage.
    private const double PremiumDungeonScale = 2.5;
    private static readonly HashSet<int> PremiumDungeonMaps = [2000385, 2000393];
    private static readonly HashSet<int> PremiumDungeonStatues = [29000144, 29000147, 29000148, 29000149];
    private static readonly Dictionary<int, (int RideId, int Value)> PremiumDungeonSkills = new() {
        [99910091] = (99910090, 24), [99910092] = (99910090, 30), // Thunder (server 8, 10)
        [99910101] = (99910100, 6), [99910102] = (99910100, 24), // Alon (server 2 on both hits, 8)
        [99910111] = (99910110, 6), [99910112] = (99910110, 15), // Oscar (server 2, 5)
    };

    // The hit of a premium dungeon ride skill, or null when the rule does not apply: a player caster on one of the
    // dungeon's maps riding the skill's own ride (a battle ride of weapon attack 0 and bonus attack 0, the player its
    // owner), one of its six skills of rate 0 and a value that is not a constant, against one of the dungeon's statues.
    internal static long? PremiumDungeonRideDamage(IActor caster, IActor target, int skillId, SkillMetadataDamage damage) {
        if (caster is not FieldPlayer player || target is not FieldNpc npc || target is FieldPet
            || !PremiumDungeonStatues.Contains(npc.Value.Id)
            || npc.Value.Metadata.Basic.Friendly != 0 || npc.Value.Metadata.Basic.Class is 4 or 6
            || !PremiumDungeonMaps.Contains(player.Field.MapId)
            || damage.Rate != 0 || damage.IsConstDamage || damage.Value <= 0
            || !PremiumDungeonSkills.TryGetValue(skillId, out (int RideId, int Value) skill)) {
            return null;
        }
        if (player.Session.Ride?.Ride is not { Action: RideOnActionBattle } ride
            || ride.OwnerId != player.ObjectId || ride.Metadata.Id != skill.RideId
            || ride.Metadata.Stats.GetValueOrDefault(BasicAttribute.MinWeaponAtk) != 0
            || ride.Metadata.Stats.GetValueOrDefault(BasicAttribute.MaxWeaponAtk) != 0
            || ride.Metadata.Stats.GetValueOrDefault(BasicAttribute.BonusAtk) != 0) {
            return null;
        }
        return TargetMaxHpDamage(caster, target, skill.Value * PremiumDungeonScale / 100);
    }

    // Whether a hit of the attack does damage (SkillDamage::HasDamage, 0x1407e0f40): a value, a constDamageByTargetHP,
    // a rate or a damageByTargetMaxHP above 0. The client shows no damage number for a hit without it.
    internal static bool HasDamage(SkillMetadataDamage damage) {
        return damage.Value > 0 || damage.ConstDamageByTargetHp > 0 || damage.Rate > 0 || damage.DamageByTargetMaxHp > 0;
    }

    // A hit of constDamageByTargetHP (or the spirit a hit of constDamageByTargetSP takes): what takes the current value
    // down to the attack's value, nothing when it is already there or below, and nothing for a value of 0 or less (not
    // given). KR: 1 on the Zakum rage attack 50100116 (health and spirit) and the Pink Bean curses 99999737 and
    // 99999814 (health). The client only tells such an attack as a damaging one (SkillDamage::HasDamage) and never
    // computes the amount. Chosen here: down to the value, from the motion name Attack_Rage_HPSP and the curse's
    // tooltip (health drops to 1).
    internal static long DownTo(long current, long value) {
        return value > 0 ? Math.Max(0, current - value) : 0;
    }

    // The caster's bonus against an npc of the target's rank: Common Monster Damage (s_item_opt_sa_improve_damage_
    // normalNpc), Elite Monster Damage (_namedNpc) or Bonus Boss Damage (_bossNpc). The ranks are those of the server
    // table monsterExpTable's columns (MonsterExpMetadata.ForClass): class 3 elite and 7 dungeon elite, 4 boss and 6
    // dungeon boss, any other class common. None against a friendly npc or (no npc) a player. Before, the boss bonus
    // also went to elites, nothing read the elite one, and the common one went to every hit. The client never
    // computes damage. Leader Monster Damage (_leaderNpc) is on no item or buff in the KR data and no class is a
    // leader, so it stays unread.
    internal static SpecialAttribute? RankBonusOf(int friendly, int npcClass) {
        if (friendly != 0) {
            return null;
        }
        return npcClass switch {
            3 or 7 => SpecialAttribute.EliteNpcDamage,
            4 or 6 => SpecialAttribute.BossNpcDamage,
            _ => SpecialAttribute.NormalNpcDamage,
        };
    }

    // In a Dark Stream room the caster's Dark Stream damage line adds to its damage bonus, and the target's Dark Stream
    // reduction line takes its share off the hit (DungeonAbilityRules). Elsewhere neither counts.
    internal static double DarkStreamBonus(IActor caster) {
        return DungeonAbilityRules.DarkStream(StatsManager.DungeonGroupOf(caster.Field))
            ? caster.Stats.Values[SpecialAttribute.DarkStreamDamage].Multiplier()
            : 0;
    }

    internal static double DarkStreamReceivedFactor(IActor target) {
        return DungeonAbilityRules.DarkStream(StatsManager.DungeonGroupOf(target.Field))
            ? DungeonAbilityRules.ReceivedFactor(target.Stats.Values[SpecialAttribute.ReduceDarkStreamReceiveDamage].Total)
            : 1;
    }

    // The npc rank special effects the target holds (type 2): less damage from an npc of the ranks (its Basic class,
    // 110001013 elites 3 and 7). 1 from a pet or a player.
    internal static float NpcRankDamageFactor(IActor caster, IActor target) {
        // A friendly npc has no rank, the same as RankBonusOf.
        if (caster is not FieldNpc npc || caster is FieldPet || npc.Value.Metadata.Basic.Friendly != 0) {
            return 1;
        }
        return SpecialEffectRules.NpcRankDamageFactor(target.Buffs.SpecialEffects(), npc.Value.Metadata.Basic.Class, target.Buffs.SpecialEffectRandom);
    }

    // The caster's rank bonus rate against the target (RankBonusOf), 0 against a player.
    internal static double RankBonus(IActor caster, IActor target) {
        if (target is not FieldNpc npc || RankBonusOf(npc.Value.Metadata.Basic.Friendly, npc.Value.Metadata.Basic.Class) is not { } attribute) {
            return 0;
        }
        return caster.Stats.Values[attribute].Multiplier();
    }

    // The block and evasion rolls of a hit: Block or Miss, or null for a hit that lands. An attack without damage rolls them
    // too: the client takes a Miss on one (PCBase::FUN_141671c20 shows its miss effect for a skill of main type 0x12).
    internal static DamageType? HitRoll(IActor caster, IActor target, DamagePropertyRecord property) {
        // Check block
        if (Damage.TriggerCompulsionEvent(target.Buffs.TotalCompulsionRate(BuffCompulsionEventType.BlockChance, property.SkillId))) {
            return DamageType.Block;
        }

        // Perfect guard (abp, in thousandths: the stat window shows it as stat / 10 %, uipcinfodialog.cpp, and the
        // client's damage record carries the target's value, DamageCalculatorInfo targetAbp): the target blocks the
        // whole hit at that chance. Knight shields carry 69 to 162 of it (KR itemoptionconstant).
        // Chosen here: rolled after the block compulsion and before the evasion rolls, against every caster but the
        // field's own actor, and against a super armor break too, as the block compulsion is (open).
        if (caster is not FieldActor && PerfectGuard(target.Stats.Values[BasicAttribute.PerfectGuard].Total, Random.Shared.NextDouble())) {
            return DamageType.Block;
        }

        // Check evase
        if (Damage.TriggerCompulsionEvent(target.Buffs.TotalCompulsionRate(BuffCompulsionEventType.EvasionChanceOverride, property.SkillId))) {
            return DamageType.Miss;
        }

        // True Evasion (special ability 204, aevp, in thousandths): the target evades at that chance whatever the
        // caster's accuracy (KR 10700182 and its 10 kin, Thief buffs of 3 %). The client sums it for its stat window
        // only; the server rolls the hit. Chosen here: rolled after the compulsions and against every caster the
        // accuracy roll is made for, and not against a super armor break.
        if (caster is not FieldActor && !property.SuperArmorBreak && TrueEvade(target.Stats.Values[SpecialAttribute.TrueEvasion].Total, Random.Shared.NextDouble())) {
            return DamageType.Miss;
        }

        // Get hit rate. The field's own actor (the caster of triggers, regions and cubes) has no stats: an accuracy of 0
        // would miss every hit (Damage.HitRate below 0), so its hits, dots and hits without damage are not rolled for
        // evasion. The target's block and evasion compulsions above still hold against them.
        if (caster is not FieldActor && Damage.Evade(target.Buffs.GetResistance(BasicAttribute.Accuracy), target.Stats.Values[BasicAttribute.Evasion].Total, target.Stats.Values[BasicAttribute.Dexterity].Total,
                caster.Stats.Values[BasicAttribute.Accuracy].Total, caster.Buffs.GetResistance(BasicAttribute.Evasion), caster.Stats.Values[BasicAttribute.Luck].Total, property.SuperArmorBreak)) {
            return DamageType.Miss;
        }
        return null;
    }

    // Whether a roll in [0, 1) falls within a True Evasion of |thousandths| (none at 0 or below).
    internal static bool TrueEvade(long thousandths, double roll) => thousandths > 0 && roll < thousandths / 1000.0;

    // Whether a roll in [0, 1) falls within a perfect guard of thousandths (none at 0 or below, every hit at 1000 or more).
    internal static bool PerfectGuard(long thousandths, double roll) => thousandths > 0 && roll < thousandths / 1000.0;

    public static (DamageType, long) CalculateDamage(IActor caster, IActor target, DamagePropertyRecord property) {
        if (HitRoll(caster, target, property) is { } missed) {
            return (missed, 0);
        }

        var damageType = DamageType.Normal;
        (double minBonusAtkDamage, double maxBonusAtkDamage) = caster.Stats.GetBonusAttack(target.Buffs.GetResistance(BasicAttribute.BonusAtk), target.Buffs.GetResistance(BasicAttribute.MaxWeaponAtk));
        double attackDamage = caster is FieldNpc and not FieldPet
            ? NpcAttackRoll(Random.Shared.NextDouble())
            : minBonusAtkDamage + (maxBonusAtkDamage - minBonusAtkDamage) * double.Lerp(Random.Shared.NextDouble(), Random.Shared.NextDouble(), Random.Shared.NextDouble());

        double damageBonus = 1 + caster.Stats.Values[SpecialAttribute.TotalDamage].Multiplier() + RankBonus(caster, target)
            + DarkStreamBonus(caster);

        // Get elemental bonus
        double elementBonus = 0;
        switch (property.Element) {
            case Element.Fire:
                elementBonus = caster.Stats.Values[SpecialAttribute.FireDamage].Multiplier();
                break;
            case Element.Ice:
                elementBonus = caster.Stats.Values[SpecialAttribute.IceDamage].Multiplier();
                break;
            case Element.Electric:
                elementBonus = caster.Stats.Values[SpecialAttribute.ElectricDamage].Multiplier();
                break;
            case Element.Holy:
                elementBonus = caster.Stats.Values[SpecialAttribute.HolyDamage].Multiplier();
                break;
            case Element.Dark:
                elementBonus = caster.Stats.Values[SpecialAttribute.DarkDamage].Multiplier();
                break;
            case Element.Poison:
                elementBonus = caster.Stats.Values[SpecialAttribute.PoisonDamage].Multiplier();
                break;
        }
        damageBonus += elementBonus;

        // Get range bonus
        switch (property.RangeType) {
            case RangeType.None:
                break;
            case RangeType.Melee:
                damageBonus += caster.Stats.Values[SpecialAttribute.MeleeDamage].Multiplier();
                break;
            case RangeType.Range:
                damageBonus += caster.Stats.Values[SpecialAttribute.RangedDamage].Multiplier();
                break;
        }

        // An attack speed resistance (resAspR, PvP zone buffs 90000798 at 0.05 to 0.25 and 90000807 at -0.05 to -0.5) takes
        // that share of the caster's attack speed, a rate of 100 at the base, off the hit. The client never loads resAspR,
        // so the size is chosen here; the whole attack speed came off before, so 0.05 at 100 cut the hit by 500 %.
        damageBonus += -target.Buffs.GetResistance(BasicAttribute.AttackSpeed) * caster.Stats.Values[BasicAttribute.AttackSpeed].Total / 100.0;

        // Check for crit and get crit damage
        if (property.CanCrit) {
            if (property.CompulsionTypes.Contains(CompulsionType.Critical)) {
                damageType = DamageType.Critical;
            } else {
                damageType = caster.Stats.GetCriticalRate(target.Stats.Values[BasicAttribute.CriticalEvasion].Total, property.SkillId);
            }
        }

        damageBonus *= damageType == DamageType.Critical ? caster.Stats.GetCriticalDamage(target.Buffs.GetResistance(BasicAttribute.CriticalDamage)) : 1;

        // Get invoked buff values
        // A dot's own invokes (type 5) are in its rate already (DotDamageRecord.DotRate).
        (int invokeValue, float invokeRate) = caster.Buffs.GetInvokeValues(InvokeEffectType.IncreaseSkillDamage, property.SkillId, property.SkillGroup);

        double damageMultiplier = damageBonus * (1 + invokeRate) * (property.Rate + invokeValue);

        double defensePierce = DefensePierce(caster.Stats.Values[BasicAttribute.Piercing].Multiplier(), target.Buffs.GetResistance(BasicAttribute.Piercing));
        damageMultiplier *= 1 / (Math.Max(target.Stats.Values[BasicAttribute.Defense].Total, 1) * defensePierce);

        // Check resistances
        double attackTypeAmount = 0;
        double resistance = 0;
        double damageRate = 0;
        // Physical or magical, for the target's damage taken rate.
        bool? physicalHit = null;
        switch (property.AttackType) {
            case AttackType.Physical:
                resistance = Damage.CalculateResistance(target.Stats.Values[BasicAttribute.PhysicalRes].Total, caster.Stats.Values[SpecialAttribute.PhysicalPiercing].Multiplier());
                attackTypeAmount = caster.Stats.Values[BasicAttribute.PhysicalAtk].Total;
                damageRate = caster.Stats.Values[SpecialAttribute.OffensivePhysicalDamage].Multiplier();
                physicalHit = true;
                break;
            case AttackType.Magic:
                resistance = Damage.CalculateResistance(target.Stats.Values[BasicAttribute.MagicalRes].Total, caster.Stats.Values[SpecialAttribute.MagicalPiercing].Multiplier());
                attackTypeAmount = caster.Stats.Values[BasicAttribute.MagicalAtk].Total;
                damageRate = caster.Stats.Values[SpecialAttribute.OffensiveMagicalDamage].Multiplier();
                physicalHit = false;
                break;
            // An attack of neither type (attacktype 0) or of both (3): the caster's higher attack, with that type's
            // resistance and damage rate. Neither the client nor the data says what an attack of neither type deals; the
            // 23 such attacks of GMS2 npcs with a damage rate (rates 1 to 2.7, KMS2 has 29) are cast by npcs whose two
            // attacks are within 0.1 % of each other, so they hit like the npc's other attacks. Before, it dealt 1.
            // An attack of both types counts half of the higher attack (unconfirmed: no retail hit of one is known).
            case AttackType.None:
            case AttackType.All:
                BasicAttribute attackTypeAttribute = caster.Stats.Values[BasicAttribute.PhysicalAtk].Total >= caster.Stats.Values[BasicAttribute.MagicalAtk].Total
                    ? BasicAttribute.PhysicalAtk
                    : BasicAttribute.MagicalAtk;
                SpecialAttribute piercingAttribute = attackTypeAttribute == BasicAttribute.PhysicalAtk
                    ? SpecialAttribute.PhysicalPiercing
                    : SpecialAttribute.MagicalPiercing;
                SpecialAttribute damageRateAttribute = attackTypeAttribute == BasicAttribute.PhysicalAtk
                    ? SpecialAttribute.OffensivePhysicalDamage
                    : SpecialAttribute.OffensiveMagicalDamage;
                attackTypeAmount = Math.Max(caster.Stats.Values[BasicAttribute.PhysicalAtk].Total, caster.Stats.Values[BasicAttribute.MagicalAtk].Total)
                    * (property.AttackType == AttackType.All ? 0.5f : 1);
                resistance = Damage.CalculateResistance(target.Stats.Values[SkillCastRules.ResistanceOf(attackTypeAttribute)].Total, caster.Stats.Values[piercingAttribute].Multiplier());
                damageRate = caster.Stats.Values[damageRateAttribute].Multiplier();
                physicalHit = attackTypeAttribute == BasicAttribute.PhysicalAtk;
                break;
        }

        damageMultiplier *= attackTypeAmount * resistance * DamageRateFactor(damageRate);
        // The damage value (not a const one) is a flat amount added to the scaled hit: GMS2 skills of rate 0 carry level
        // amounts of 239 to 1528 (item skill 92004008). It was multiplied by the caster's weapon attack roll before, so a
        // player's rate 0 hit of value 239 dealt about 239 x the weapon attack.
        attackDamage = attackDamage * damageMultiplier * AttackDamageFactor(caster is FieldNpc and not FieldPet) + property.Value;
        attackDamage *= ReductionFactor(target, property.RangeType, property.Element);
        if (physicalHit is bool physical) {
            attackDamage *= DamageTakenFactor(target.Buffs.DamageTakenRate(physical));
        }
        attackDamage *= NpcRankDamageFactor(caster, target);
        attackDamage *= DarkStreamReceivedFactor(target);

        // A hit is at least 1 (as below) before the shields too, and a number: a NaN (a resistance at -1 divided by 0)
        // broke every shield and came out as long.MinValue. The top bound keeps the cast to long in range.
        attackDamage = double.IsNaN(attackDamage) ? 1 : Math.Clamp(attackDamage, 1, MaxHit);

        attackDamage = ThroughShields(target, attackDamage);
        if (attackDamage <= 0) {
            return (DamageType.Block, 0);
        }

        return (damageType, (long) Math.Max(1, attackDamage));
    }
}
