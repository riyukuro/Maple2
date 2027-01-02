using System.Collections.Concurrent;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using Maple2.Tools.Extensions;
using Serilog;

namespace Maple2.Server.Game.Manager;

public class BuffManager : IUpdatable {
    #region ObjectId
    private int idCounter;

    /// <summary>
    /// Generates an ObjectId unique to this specific actor instance.
    /// </summary>
    /// <returns>Returns a local ObjectId</returns>
    private int NextLocalId() => Interlocked.Increment(ref idCounter);
    #endregion
    public IActor Actor { get; private set; }
    private readonly ConcurrentDictionary<int, List<Buff>> buffs = [];
    // The end of the cooldown of each effect a proc gave the actor (AddBuff with an event type), by effect id. The World
    // keeps it with the skill cooldowns over a channel change, a dungeon entry and a relog (SetCacheCooldowns).
    public ConcurrentDictionary<int, long> CooldownTimes { get; } = new();
    // The end of the cooldown of each effect a caster's hits gave the actor (AddBuff's onHit), by effect id and caster.
    private readonly ConcurrentDictionary<(int Id, int CasterId), long> hitCooldownTimes = new();
    // The town effect cooldowns a PvP-zone entry ended, put back on the way out (kept as CooldownTimes is).
    public PvpCooldownHold<long> PvpHold { get; } = new((endTick, _) => endTick);
    public ReflectRecord? Reflect;
    // The field tick a buff of each id was last lost (removed, or its begin condition turned it off), and the one a
    // buff of each group was last gained (added enabled, or turned on): a cast's effect tests count a change this
    // recent both ways (SkillCastRules.BuffStateSlackMs), as the client's buffs follow by packet.
    private readonly ConcurrentDictionary<int, long> lostTicks = new();
    private readonly ConcurrentDictionary<int, long> groupGainTicks = new();
    private readonly ILogger logger = Log.ForContext<BuffManager>();

    private bool procsHeld;

    public BuffManager(IActor actor) {
        Actor = actor;
    }

    public void Initialize() {
        // Load buffs that are not broadcasted to the field
        if (Actor is FieldPlayer player) {
            player.Session.Config.Skill.UpdatePassiveBuffs(false);
            player.Stats.Refresh();
        }
    }

    public void ResetActor(IActor actor) {
        Actor = actor;
        foreach (Buff buff in EnumerateBuffs()) {
            buff.ResetActor(actor);
        }
    }

    public void Clear() {
        foreach (Buff buff in EnumerateBuffs()) {
            Remove(buff.Id, buff.Caster.ObjectId);
        }
    }

    public void LoadFieldBuffs() {
        // Game Events: the only event kind whose client record names an effect is the burning level-up
        // (BurningLevelupContext, gameevent.h:213); its effect is given below while the picked character has not
        // completed it (GameEventManager.RefreshBurningLevelupBuff).
        EnterField();
        if (Actor is FieldPlayer player) {
            RefreshPrestigeBuffs();
            player.Session.Config.RefreshLapenshardBuffs();
            player.Session.Config.RefreshCharacterAbilityBuffs();
            player.Session.Config.RefreshPremiumClubBuffs();
            player.Session.PcBang.RefreshBuffs();
            player.Session.GameEvent.RefreshBurningLevelupBuff();
            player.Session.Guild.LoadSkillBuffs();
            player.Session.Marriage.RefreshSkillBuffs();

            // The worn insignia's effect: picking the insignia gives it (InsigniaHandler), but a login
            // can arrive without it (seen after a server restart), and the client does not ask again at login.
            player.Session.TableMetadata.InsigniaTable.Entries.TryGetValue(player.Value.Character.Insignia, out InsigniaTable.Entry? insignia);
            (int insigniaBuffId, short insigniaBuffLevel) = InsigniaRules.EntryBuff(insignia,
                insignia != null && InsigniaRules.Shown(player.Session, insignia),
                insignia != null && HasBuff(insignia.BuffId, insignia.BuffLevel));
            if (insigniaBuffId > 0) {
                AddBuff(Actor, Actor, insigniaBuffId, insigniaBuffLevel, Actor.Field.FieldTick);
            }
        }
    }

    // Whether the buff was added or the held one changed (its time or its stacks): false for an effect not in the data,
    // one on cooldown, one the owner is immune to, one that could not be added, or a held one left as it was (a
    // persisting end, no stack to add). The item uses (AddAdditionalEffect, SurvivalScan) keep the item on false.
    /// <param name="restored">A saved buff put back (SetCacheBuffs): its time left is kept as it is, as the duration
    /// invokes and the debuff reductions were taken when it was first added.</param>
    /// <param name="onHit">A skill's hit gives the effect to its target: the effect comes again only after its cooldown
    /// (coolDownTime), counted for each caster. In the original's packets no hit renews 10200235 (0.5 s), 10100272 (3 s) or
    /// 50000087 (1.9 s) on its target sooner, while 10200032 (0.8 s), which a skill gives its own caster, comes with every
    /// use. Chosen here: per caster, as those packets show one caster for each target.</param>
    /// <param name="shieldHealth">What the shield of a saved buff had left; null gives it the whole.</param>
    public bool AddBuff(IActor caster, IActor owner, int id, short level, long startTick, int stacks = 0, int durationMs = -1, bool notifyField = true, EventConditionType type = EventConditionType.Activate, bool restored = false, bool onHit = false, long? shieldHealth = null) {
        if (!owner.Field.SkillMetadata.TryGetEffect(id, level, out AdditionalEffectMetadata? additionalEffect)) {
            if (owner.Field.SkillMetadata.NoteMissingEffect(id, level)) {
                logger.Error("Invalid buff: {SkillId},{Level}", id, level);
            }
            return false;
        }

        // An npc with the immune_debuff property tag takes no effect of the debuff type, from any caster. The client
        // only parses the tag (npcdata.cpp Unk_ParsePropertyTag), so the rule is the server's, read from its name.
        // Chosen here: any caster, the npc itself too; the tagged npcs' own AI effects are all of the buff type.
        if (Actor is FieldNpc { ImmuneDebuff: true } && additionalEffect.Property.Type == BuffType.Debuff) {
            return false;
        }

        if (type != EventConditionType.Activate && CooldownTimes.TryGetValue(id, out long cooldownTick) && startTick < cooldownTick) {
            return false;
        }
        if (onHit && hitCooldownTimes.TryGetValue((id, caster.ObjectId), out long hitCooldownTick) && startTick < hitCooldownTick) {
            return false;
        }

        if (durationMs < 0) {
            durationMs = additionalEffect.Property.DurationTick;
        }

        // The caster's invokes on this effect lengthen it: client type 3 by a rate, type 4 by milliseconds (both
        // IncreaseEffectDuration here). Chosen here: the caster's buffs count, as both the invoke and the effect it
        // names are of the caster's job skills (10400281 lengthens 10400182, both priest effects). Before, the holder's invokes on a skill of the effect's id counted,
        // which no duration invoke is, so none counted.
        if (!restored) {
            (int invokeValue, float invokeRate) = caster.Buffs.GetEffectInvokeValues(InvokeEffectType.IncreaseEffectDuration, id, additionalEffect.Property.InvokeGroupId);
            durationMs = Math.Max(0, invokeValue + (int) ((1 + invokeRate) * durationMs));
        }
        if (!restored && Actor is FieldPlayer target) {
            durationMs = Buff.ReducedDuration(additionalEffect.Property, durationMs,
                target.Stats.Values[SpecialAttribute.ReduceStun].Total, target.Stats.Values[SpecialAttribute.ReduceDebuff].Total);
        }

        stacks = Buff.AddStacks(stacks, additionalEffect.Property.MaxCount);

        // Check if immune to any present buffs
        if (!CheckImmunity(id, additionalEffect.Property.Category)) {
            return false;
        }

        // Boom Boom Ocean: a buff the game scores (the pickups), each time a game player gets it.
        if (Actor is FieldPlayer arcadePlayer) {
            arcadePlayer.Field.BoomBoomOceanScored(arcadePlayer, id);
        }

        if (type != EventConditionType.Activate) {
            CooldownTimes[id] = startTick + additionalEffect.Property.CooldownTime;
        }
        if (onHit && additionalEffect.Property.CooldownTime > 0) {
            // The ones that are over go first, so the casters that are gone do not pile up.
            foreach (((int, int) key, long end) in hitCooldownTimes) {
                if (end <= startTick) {
                    hitCooldownTimes.TryRemove(key, out _);
                }
            }
            hitCooldownTimes[(id, caster.ObjectId)] = startTick + additionalEffect.Property.CooldownTime;
        }
        Buff? existing = GetBuff(id, additionalEffect.Property.CasterIndividualBuff ? caster.ObjectId : 0);
        int replacedObjectId = 0;
        Buff? replaced = null;
        long endTick = startTick + durationMs;

        switch (additionalEffect.Property.ResetCondition) {
            case BuffResetCondition.ResetEndTick:
            case BuffResetCondition.Reset2: // This isn't correct, but it seems to behave VERY close to ResetEndTick
                // endTick = startTick + durationMs;
                break;
            case BuffResetCondition.PersistEndTick:
                if (existing != null) {
                    endTick = existing.EndTick;
                }
                break;
            case BuffResetCondition.Replace:
                if (existing != null) {
                    Remove(existing.Id, existing.Caster.ObjectId);
                    existing = null;
                }
                //endTick = startTick + durationMs;
                break;
        }
        if (existing != null) {
            if (existing.Level < level) {
                // A higher level replaces the held buff. The client handles a level change in a buff update (its state record
                // names the id and level, AdditionalCli::DecodeModifyPacket additionalcli_1.cpp:162-172) and keeps the
                // icon, so the held buff's object id goes to the new one and the field gets one update in place of the
                // remove and the add. Chosen here (FORK.md). A shield keeps the remove and the add: the client takes the shield
                // bar's maximum only from an add (AdditionalCli::FUN_14096be10 SetShieldMax, additionalcli_1.cpp:131-141), an
                // update sets the value alone (DecodeModifyPacket flag 2, :200-205), so the new level's bar would be drawn
                // against the old level's maximum. A level whose keep effect differs from the held one's also keeps them: the keep
                // effect starts only on an add while none is playing and ends only on a remove (additionalcli_1.cpp:269-310), an
                // update with a level change restarts it only for an enabled flip (:184-193), so the old level's would play on.
                // A level whose skill set differs keeps them too: the client adds and removes a set only with the effect
                // (AdditionalCliList::Add and Remove, additionalcli_2.cpp:208-264), an update leaves it (DecodeModifyPacket,
                // :278-307), so it would keep the old level's set and the server, holding the new one, would check casts by another.
                bool inPlace = notifyField && existing.Metadata.Shield == null && additionalEffect.Shield == null
                               && !ChangesKeepEffect(existing.Metadata, additionalEffect)
                               && existing.Metadata.Property.SkillSetId == additionalEffect.Property.SkillSetId;
                if (inPlace) {
                    replacedObjectId = existing.ObjectId;
                    replaced = existing;
                }
                Remove(existing.Id, existing.Caster.ObjectId, broadcast: !inPlace);
            } else {
                bool timeChanged = Buff.RestartsOnReapply(additionalEffect.Property, durationMs)
                    ? existing.Refresh(startTick, endTick)
                    : existing.UpdateEndTime(endTick);
                bool stacked = existing.Stack(stacks);
                if (timeChanged | stacked) {
                    if (notifyField) {
                        owner.Field.Broadcast(BuffPacket.Update(existing));
                        NoteStun(existing);
                    }
                    GiveBackRecharge(existing);
                    TriggerEvent(Actor, Actor, Actor, EventConditionType.OnEffectApplied, skillId: existing.Id);
                }
                return timeChanged | stacked;
            }
        }

        // Remove existing buff if it's in the same group
        if (additionalEffect.Property.Group > 0) {
            foreach (Buff existingBuff in EnumerateBuffs().Where(b => b.Metadata.Property.Group == additionalEffect.Property.Group)) {
                Remove(existingBuff.Id, existingBuff.Caster.ObjectId);
            }
        }

        var buff = new Buff(additionalEffect, replacedObjectId > 0 ? replacedObjectId : NextLocalId(), caster, owner, startTick, endTick, stacks) {
            ShieldHealth = additionalEffect.Shield == null ? 0 : shieldHealth ?? FullShield(additionalEffect.Shield),
        };

        if (!TryAdd(buff)) {
            logger.Error("Could not add buff {Id} to {Object}", buff.Id, Actor.ObjectId);
            if (replaced != null) {
                // The client still holds the icon of the buff taken off without a remove.
                owner.Field.Broadcast(BuffPacket.Remove(replaced));
            }
            return false;
        }
        // The client holds the level's skill set while it has the effect (AdditionalCliList::Add, additionalcli_2.cpp:208).
        if (Actor is FieldPlayer setHolder) {
            setHolder.Session.SkillSets.Add(additionalEffect.Property.SkillSetId);
        }

        // A player gaining a buff: the GainBuff missions of a dungeon room. A saved buff put back (SetCacheBuffs on
        // entering) was gained before and is no step.
        if (!restored && Actor is FieldPlayer missionPlayer && Actor.Field is DungeonFieldManager dungeonField) {
            dungeonField.CountMissions(missionPlayer, mission => mission.AddBuff(id));
        }

        // Set Reflect if applicable
        SetReflect(buff);
        SetShield(buff);
        SetUpdates(buff);
        // A level with a delayTick cancels and changes stacks once the delay is over (Buff.Update), not on the add.
        if (buff.Metadata.Property.DelayTick <= 0) {
            ModifyBuffStackCount(buff);
        }

        // The buff's constructor took its enabled flag from the condition; it keeps its procs for when it is enabled.
        if (!buff.Enabled) {
            InvalidateSums();
        } else {
            NoteGained(buff);
        }

        // refresh stats if needed
        if (HasStatus(buff.Metadata)) {
            Actor.Stats.Refresh();
        }

        logger.Verbose("{Id} AddBuff to {ObjectId}: {SkillId},{Level} for {Tick}ms", buff.ObjectId, owner.ObjectId, id, level, buff.EndTick - buff.StartTick);
        if (owner is FieldPlayer player) {
            if (additionalEffect.Property.Exp > 0) { // Assuming this doesnt proc s
                // An item's effect: earned outside a design lab, so it pays in one too.
                player.Session.Exp.AddStaticExp(additionalEffect.Property.Exp, paysInLab: true);
            }

            player.Session.ConditionUpdate(ConditionType.buff, codeLong: buff.Id);
            player.Session.Dungeon.UpdateDungeonEnterLimit();
        }
        if (notifyField) {
            owner.Field.Broadcast(replacedObjectId > 0 ? BuffPacket.Update(buff) : BuffPacket.Add(buff));
            NoteStun(buff);
        }
        SetMount(buff);
        return true;
    }

    private Buff? GetBuff(int buffId, int casterObjectId = 0) {
        List<Buff> held = EnumerateBuffs(buffId);
        return casterObjectId > 0 ? held.FirstOrDefault(buff => buff.Caster.ObjectId == casterObjectId) : held.FirstOrDefault();
    }

    // Buffs are read, added and removed by the field thread, the packet handlers and the timers alike, so a list is only
    // touched under its own lock and read as a copy. Before, a copy taken while another thread removed a buff could hold
    // an empty slot (Remove then met a null), miss a held buff or throw. A list stays in the dictionary once it is made.
    private bool TryAdd(Buff buff) {
        List<Buff> list = buffs.GetOrAdd(buff.Id, _ => []);
        lock (list) {
            if (list.Any(held => held.Caster.ObjectId == buff.Caster.ObjectId)) {
                return false;
            }
            list.Add(buff);
        }
        InvalidateSums();
        return true;
    }

    // False when the buff is no longer held: another thread took it off first, and answers for it.
    private bool TryRemove(Buff buff) {
        if (!buffs.TryGetValue(buff.Id, out List<Buff>? list)) {
            return false;
        }
        lock (list) {
            if (!list.Remove(buff)) {
                return false;
            }
        }
        InvalidateSums();
        return true;
    }

    public List<Buff> EnumerateBuffs() {
        List<Buff> held = [];
        foreach ((_, List<Buff> list) in buffs) {
            lock (list) {
                held.AddRange(list);
            }
        }
        return held;
    }

    public List<Buff> EnumerateBuffs(int buffId) {
        if (!buffs.TryGetValue(buffId, out List<Buff>? list)) {
            return [];
        }
        lock (list) {
            return [.. list];
        }
    }

    public bool HasBuff(int effectId, short effectLevel = 1, int stacks = 0) {
        List<Buff> buffs = EnumerateBuffs(effectId);
        if (buffs.Count == 0) {
            return false;
        }

        foreach (Buff buff in buffs) {
            if (stacks != 0 && buff.Stacks < stacks) {
                continue;
            }

            if (effectLevel != 0 && buff.Level < effectLevel) {
                continue;
            }

            return true;
        }
        return false;
    }

    public bool HasBuff(BuffEventType eventType) {
        return EnumerateBuffs().Any(buff => buff.Metadata.Property.EventType == eventType);
    }

    private void SetReflect(Buff buff) {
        if (buff.Metadata.Reflect.EffectId == 0 || !Actor.Field.SkillMetadata.TryGetEffect(buff.Metadata.Reflect.EffectId, buff.Metadata.Reflect.EffectLevel,
            out AdditionalEffectMetadata? _)) {
            return;
        }

        // Does this get overwritten if a new reflect is applied?
        var record = new ReflectRecord(buff.Id, buff.Metadata.Reflect);
        Reflect = record;
    }


    // The sums of the enabled buffs only: the client's resistance, invincible, stun and invoke sums skip a buff
    // without m_bEnabled (AdditionalCliList::FUN_140972a00, FUN_1409713b0, CollectInvokeEffectStats). A suspended
    // one gives its stun and invoke parts only (BuffSums).
    public static BuffSums SumsOf(IEnumerable<Buff> held) {
        return BuffSums.Of(held.Where(buff => buff.Enabled).Select(buff => (buff.Metadata, buff.Stacks, buff.Suspended)));
    }

    // A held buff's begin condition began or stopped holding, or its battle mount suspend moved (Buff.UpdateEnabled):
    // the sums and the stat totals follow it, as they do a stack change. Only a move of Enabled itself (enabledMoved)
    // is a gain or a loss for the cast checks' slack.
    public void EnabledChanged(Buff buff, bool enabledMoved = true) {
        InvalidateSums();
        if (enabledMoved && buff.Enabled) {
            NoteGained(buff);
            NoteStun(buff);
        } else if (enabledMoved) {
            NoteLost(buff);
        }
        if (HasStatus(buff.Metadata)) {
            Actor.Stats.Refresh();
        }
    }

    // A buff's stack count changed (Buff.Stack calls this): the owner's stat totals follow it, and the invoke and
    // resistance sums are taken again at the next read.
    public void StacksChanged(Buff buff) {
        InvalidateSums();
        if (HasStatus(buff.Metadata)) {
            Actor.Stats.Refresh();
        }
    }

    // The buff changes its holder's stats: by its own status, or by an invoke that raises the damage of another buff
    // (StatsManager.InvokeDamageBonus).
    internal static bool HasStatus(AdditionalEffectMetadata metadata) {
        return metadata.Status.Values.Count > 0 || metadata.Status.Rates.Count > 0
            || metadata.Status.SpecialValues.Count > 0 || metadata.Status.SpecialRates.Count > 0
            || metadata.InvokeEffect?.Types.Any(type => type is InvokeEffectType.IncreaseOffensivePhysicalDamage or InvokeEffectType.IncreaseOffensiveMagicalDamage) == true;
    }

    // The compulsion rate of a type (block, evasion or critical override) over the enabled buffs held, each buff id once,
    // those naming skills only for one of them. The client never reads these rates (they are loaded with the status,
    // additionalactionadditional.cpp:1223), so the server chooses: a disabled buff gives none, as in the client's other
    // sums. Before, a buff's rate counted from its add until a removal by id, enabled or not, and stayed after an expiry.
    public float TotalCompulsionRate(BuffCompulsionEventType type, int skillId = 0) => CompulsionRate(EnumerateBuffs(), type, skillId);

    public static float CompulsionRate(IEnumerable<Buff> held, BuffCompulsionEventType type, int skillId = 0) {
        return held.Where(buff => buff.Counted && buff.Metadata.Status.Compulsion?.Type == type)
            .DistinctBy(buff => buff.Id)
            .Select(buff => buff.Metadata.Status.Compulsion!)
            .Where(compulsion => skillId == 0 || compulsion.SkillIds.Length == 0 || compulsion.SkillIds.Contains(skillId))
            .Sum(compulsion => compulsion.Rate);
    }

    // A revive in place is refused while an enabled buff has disableRevivalHere: the client takes the flag from enabled
    // buffs only (AdditionalCliList::FUN_140972a00, additionalcli_2.cpp:1065).
    public static bool BlocksRevival(IEnumerable<Buff> held) {
        return RevivalRules.BuffBlocks(held.Where(buff => buff.Counted).Select(buff => buff.Metadata.Property.DisableRevivalHere));
    }

    // The shields that take a hit, in the order held: an enabled buff's only, as the client's shield total
    // (AdditionalCliList::GetTotalShieldValue) skips a buff without m_bEnabled. One that ended is about to go: no hit is
    // for it any more.
    public static IEnumerable<Buff> Shields(IEnumerable<Buff> held) {
        return held.Where(buff => buff.Enabled && buff.Metadata.Shield != null && !buff.ShieldEnded);
    }

    // The players' hits come on their packet handlers' threads, the dots and the end of a shield's time on the field's.
    private List<Buff> HeldShields() => Shields(EnumerateBuffs()).ToList();

    public bool HoldsShield => HeldShields().Count > 0;

    // Held while a shield is put on, takes a hit or ends, with the values below: two hits at once each take their part, and
    // a shield ends once, by a hit or by its time. Nothing that takes another lock of an actor runs under it.
    private readonly object shieldLock = new();

    // The values an npc's AI and the trigger scripts read about its shields (the KR boss AI files explain the first
    // three in their comments): the health of the shields held, whether the last one was broken or ran out, and the ms
    // it had left when it broke (the scripts of 02020101, 02020111, 02020120 and 02020130 want 8000 or 6000 of 15000).
    // The result stays until the next shield: Ishura reads it after the cast it is in (0.3 and 1 s after the break in
    // retail play), and the scripts read the time together with an effect put on later. A shield taken off in another
    // way (a cancel, death) has neither result, and with two shields held only the end of the last one has one. Chosen here.
    // They are left as they are when a fight is given up, as the values the AI sets itself are: the next pull runs the
    // node that raises the shield again (AiState.ResetBattleCooltimes), and that starts over.
    public const string RemainShieldHp = "remainShieldHP";
    public const string BrokenShieldSuccess = "brokenShieldSuccess";
    public const string BrokenShieldFail = "brokenShieldFail";
    public const string BrokenShieldRemainTick = "brokenShieldRemainTick";

    // A shield held lost health, was put on or was taken off: the npc's AI reads what is left. Under shieldLock.
    private void WriteShieldHealth() {
        if (Actor is FieldNpc npc) {
            npc.AiExtraData[RemainShieldHp] = (int) Math.Min(int.MaxValue, HeldShields().Sum(buff => buff.ShieldHealth));
        }
    }

    // The shields held take the damage, in the order held: what is left of it goes on to the health (0 when they took it
    // all). Each one that takes a part shows its new value, a broken one 0 before it goes.
    internal double ThroughShields(double damage) {
        if (!HoldsShield) {
            return damage;
        }
        var broken = new List<Buff>();
        lock (shieldLock) {
            foreach (Buff shield in HeldShields()) {
                if (!(damage > 0)) {
                    damage = 0;
                    break;
                }
                (shield.ShieldHealth, damage, bool breaks) = DamageCalculator.AbsorbShield(shield.ShieldHealth, damage);
                // The client reads the shield value only with the shield flag set.
                Actor.Field.Broadcast(BuffPacket.Update(shield, BuffFlag.UpdateBuff | BuffFlag.UpdateShield));
                if (breaks) {
                    WriteShieldEnd(shield, broken: true);
                    broken.Add(shield);
                }
            }
            WriteShieldHealth();
        }
        foreach (Buff shield in broken) {
            Remove(shield.Id, shield.Caster.ObjectId);
        }
        return damage;
    }

    // The time of a shield is over.
    internal void ExpireShield(Buff shield) {
        lock (shieldLock) {
            WriteShieldEnd(shield, broken: false);
        }
        Remove(shield.Id, shield.Caster.ObjectId);
    }

    // A shield is broken by damage, or its time is over, whichever comes first. The result is set before the health left goes
    // to 0, so an AI that reads between the two finds one or the other, and never both results. Under shieldLock.
    private void WriteShieldEnd(Buff shield, bool broken) {
        if (shield.ShieldEnded) {
            return;
        }
        shield.ShieldEnded = true;
        if (Actor is not FieldNpc npc || !shield.Enabled || HeldShields().Count > 0) {
            return;
        }
        npc.AiExtraData[BrokenShieldRemainTick] = broken ? (int) Math.Clamp(shield.EndTick - Actor.Field.FieldTick, 0, int.MaxValue) : 0;
        npc.AiExtraData[BrokenShieldSuccess] = broken ? 1 : 0;
        npc.AiExtraData[BrokenShieldFail] = broken ? 0 : 1;
    }

    // The sums are taken from the buffs held on the first read after a change (BuffSums). The version keeps a sum
    // taken while a buff changed from being stored.
    private BuffSums? sums;
    private int sumsVersion;

    // A buff with the invincible flag is held: skill hits on the actor are sent as Invincible with amount 0 and a
    // damage over time tick as 0.
    public bool Invincible => Sums().Invincible;
    // A buff that stuns a monster is held.
    public bool Stunned => Sums().Stun;
    // The highest abnormalImmuneBreak among the stun buffs held; -1 when none is held.
    public int StunBreak => Sums().StunBreak;
    // An enabled buff held has deathResistanceHP: hits and dot ticks take the holder no lower than 1 health.
    public bool DeathResistance => Sums().DeathResistance;
    // An enabled buff held has attackPossible limits that refuse the caster's skill hit or dot tick (AttackPossibleRules).
    // Only a holder of such a limit pays for the check: the caster's lookup is built after the empty test.
    public bool AttackRefused(IActor caster, int skillId, int dotEffectId = 0) {
        BuffSums sums = Sums();
        return sums.HasAttackLimits && sums.AttackRefused(skillId, dotEffectId, caster.Buffs.HoldsEnabled);
    }
    // An enabled buff of this id is held (the attackPossibleEffectID test: a buff whose begin condition is off does not count).
    public bool HoldsEnabled(int effectId) {
        foreach (Buff buff in EnumerateBuffs(effectId)) {
            if (buff.Enabled) {
                return true;
            }
        }
        return false;
    }
    // The requireEffect test of a cast (SkillCastRules.EffectRefusal, answer 0x14): an enabled buff of this id is held,
    // or one was lost within the slack.
    public bool HeldOrJustLost(int effectId, long tick) {
        return HoldsEnabled(effectId) || SkillCastRules.ChangedWithinSlack(lostTicks.TryGetValue(effectId, out long lost) ? lost : null, tick);
    }
    // The hasNotAdditionalEffectGroup test of a cast (answer 0x18): an enabled buff of this group (its <Basic group>,
    // the client's AdditionalLevelData group) is held, and none of the group was gained within the slack.
    public bool GroupHeldSettled(int group, long tick) {
        if (SkillCastRules.ChangedWithinSlack(groupGainTicks.TryGetValue(group, out long gained) ? gained : null, tick)) {
            return false;
        }
        return EnumerateBuffs().Any(buff => buff.Enabled && buff.Metadata.Property.Group == group);
    }
    // The enabled buffs that cut cooldowns and were lost within the slack, with no other of their id held since: the
    // client started a cast's cooldown with them when it sent the cast before it heard of the loss (or the cast itself
    // took the buff off).
    private readonly List<(Buff Buff, long Tick)> lostCooldownBuffs = [];

    // The client was just sent a stun that runs (its add, a restart, its enabled flip): it is asked to answer, so the
    // cast check knows when it has heard of it (StunWatch).
    internal void NoteStun(Buff buff) {
        if (buff.Enabled && buff.Metadata.Property.Stun != 0 && Actor is FieldPlayer player) {
            buff.StunSince = Actor.Field.FieldTick;
            player.Session.Send(RequestPacket.TickSync(player.Session.Config.StunWatch.Began(buff.StunSince)));
        }
    }

    private void NoteLost(Buff buff, bool enabled = true) {
        long tick = Actor.Field.FieldTick;
        lostTicks[buff.Id] = tick;
        if (enabled && buff.Metadata.Property.Stun != 0 && Actor is FieldPlayer stunned) {
            stunned.Session.Config.StunWatch.Ended(tick);
        }
        if (!enabled || Actor is not FieldPlayer || buff.Metadata.InvokeEffect == null && buff.Metadata.Property.CooldownGroupRates is not { Length: > 0 }) {
            return;
        }
        lock (lostCooldownBuffs) {
            lostCooldownBuffs.RemoveAll(lost => !SkillCastRules.ChangedWithinSlack(lost.Tick, tick - SkillCastRules.HeldUpMs));
            lostCooldownBuffs.Add((buff, tick));
        }
    }

    // What the buffs held, and those just lost, cut from a skill's cooldown: flat seconds and rate of the cooldown
    // invokes, and the cooldown group's rate (SkillCastRules.CooldownMs).
    public (int InvokeSeconds, float InvokeRate, float GroupRate) RecentCooldownCuts(int skillId, int skillGroup, int cooldownGroup, long tick) {
        (int seconds, float rate) = GetInvokeValues(InvokeEffectType.ReduceCooldown, skillId, skillGroup);
        float groupRate = CooldownGroupRate(cooldownGroup);
        List<Buff> lost;
        lock (lostCooldownBuffs) {
            if (lostCooldownBuffs.Count == 0) {
                return (seconds, rate, groupRate);
            }
            lost = lostCooldownBuffs.Where(entry => SkillCastRules.ChangedWithinSlack(entry.Tick, tick)).Select(entry => entry.Buff)
                .DistinctBy(buff => (buff.Id, buff.Caster.ObjectId)).ToList();
        }
        lost.RemoveAll(buff => HoldsEnabled(buff.Id));
        (int lostSeconds, float lostRate) = SumInvokes(lost.Select(buff => (buff.Metadata.InvokeEffect, buff.Stacks)), InvokeEffectType.ReduceCooldown, skillId, skillGroup);
        return (seconds + lostSeconds, rate + lostRate, groupRate + SkillCastRules.GroupReduceRate(lost.Select(buff => buff.Metadata.Property.CooldownGroupRates), cooldownGroup));
    }

    private void NoteGained(Buff buff) {
        if (buff.Metadata.Property.Group > 0) {
            groupGainTicks[buff.Metadata.Property.Group] = Actor.Field.FieldTick;
        }
    }
    // An enabled buff held has pvpOnOff, as the client's buff sum takes it (AdditionalCliList::FUN_140972a00,
    // additionalcli_2.cpp:1081): kept with the other sums, so the hit path reads it without walking the buffs.
    public bool PvpOnOff => Sums().PvpOnOff;
    // The type of that hit: InvincibleReflection when the buff's invincible value is 2.
    public DamageType InvincibleHitType => Sums().InvincibleReflect ? DamageType.InvincibleReflection : DamageType.Invincible;

    private void InvalidateSums() {
        Interlocked.Increment(ref sumsVersion);
        Volatile.Write(ref sums, null);
    }

    private BuffSums Sums() {
        BuffSums? current = Volatile.Read(ref sums);
        if (current != null) {
            return current;
        }
        int version = Volatile.Read(ref sumsVersion);
        current = SumsOf(EnumerateBuffs());
        if (version == Volatile.Read(ref sumsVersion)) {
            Volatile.Write(ref sums, current);
        }
        return current;
    }

    // The consume spirit rates of the enabled buffs held, each times its stack count: -1 makes casts free.
    public float ConsumeSpRate => EnumerateBuffs().Where(buff => buff.Counted).Sum(buff => buff.Metadata.Consume.SpRate * buff.Stacks);

    // An enabled buff held lists the skill among the ones its holder cannot cast.
    public bool SkillUseDisabled(int skillId) {
        return Util.SkillCastRules.DisabledByBuff(EnumerateBuffs().Where(buff => buff.Counted).Select(buff => buff.Metadata.Property.SkillUseDisableIds), skillId);
    }

    // The skillUseDisable main-type masks of the enabled buffs held, OR'd (AdditionalCliList::FUN_140972a00).
    public static int SkillUseDisableMask(IEnumerable<Buff> held) {
        int mask = 0;
        foreach (Buff buff in held) {
            if (buff.Counted) {
                mask |= buff.Metadata.Property.SkillUseDisableMask;
            }
        }
        return mask;
    }

    public int SkillUseDisableMask() => SkillUseDisableMask(EnumerateBuffs());

    // The forceApplyTarget bits of the enabled buffs held, OR'd (AdditionalCliList::FUN_140972a00): the target kinds the
    // holder's skills take on top of their own (1 hostile, 2 friendly). A charm (40500014, 5 s) gives 2.
    public static int ForceApplyTarget(IEnumerable<Buff> held) {
        int bits = 0;
        foreach (Buff buff in held) {
            if (buff.Counted) {
                bits |= buff.Metadata.Property.ForceApplyTarget;
            }
        }
        return bits;
    }

    public int ForceApplyTarget() => ForceApplyTarget(EnumerateBuffs());

    // The equip slot an enabled buff held disables (AdditionalCliList::FUN_140972a00, additionalcli_2.cpp:1105): the client
    // keeps one, the last buff with a slot it sums; 0 for none.
    public static int ItemSlotDisable(IEnumerable<Buff> held) {
        int slot = 0;
        foreach (Buff buff in held) {
            if (buff.Counted && buff.Metadata.Property.ItemSlotDisable != 0) {
                slot = buff.Metadata.Property.ItemSlotDisable;
            }
        }
        return slot;
    }

    public int ItemSlotDisable() => ItemSlotDisable(EnumerateBuffs());

    // Whether the held level plays a keep effect that the next level lacks or names otherwise: the client never ends or restarts it on an update.
    public static bool ChangesKeepEffect(AdditionalEffectMetadata held, AdditionalEffectMetadata next) {
        return !string.IsNullOrEmpty(held.Property.KeepEffect) && held.Property.KeepEffect != next.Property.KeepEffect;
    }

    // Whether an enabled buff held hides its holder (Motion hide; AdditionalCliList::IsHidden, set by FUN_140972a00
    // from the enabled, unsuspended effects): the holder is no target of a range without applyTarget bit 4.
    public static bool Hidden(IEnumerable<Buff> held) => held.Any(buff => buff.Counted && buff.Metadata.Property.Hide);

    // Asked for every actor of every target search, so it walks the held lists without copying them: the
    // dictionary's enumerator takes no lock and makes no copy, where its Values property locks and copies.
    public bool Hidden() {
        foreach (KeyValuePair<int, List<Buff>> pair in buffs) {
            lock (pair.Value) {
                if (Hidden(pair.Value)) {
                    return true;
                }
            }
        }
        return false;
    }

    // How much larger the enabled buffs held draw their holder, at least 1. The client takes the last one added that has a
    // scale (AdditionalCliList::GetScaleMultiplier, additionalcli_2.cpp:475; a suspended one counts there), the largest here:
    // the boxes lie in each other, so it covers whichever the client shows, and a holder drawn smaller is hit as before.
    public static float GrownScale(IEnumerable<Buff> held) {
        float grown = 1;
        foreach (Buff buff in held) {
            if (buff.Enabled && buff.Metadata.Property.Scale > 0) {
                grown = MathF.Max(grown, 1 + buff.Metadata.Property.Scale * buff.Stacks);
            }
        }
        return grown;
    }

    // How long a holder counts as grown after the buff ended: the client eases the size back at 3 a second
    // (PCBase::vfunc_52, pcbase.cpp:1064), half a second for the largest single row (1.5), and hears of the end later.
    // Chosen here, as SkillHitRules.JumpKeepMs.
    public const long GrownKeepMs = 1000;

    // Written by the holder's update and read by the packet handlers of the field's players, so one object, never changed.
    // Largest: the largest scale lately and Tick, when it was last seen; Now: the one at the last update.
    private sealed record Grown(float Largest, long Tick, float Now);
    private volatile Grown? grown;

    internal void TrackScale(List<Buff> held, long tick) {
        float scale = GrownScale(held);
        if (grown is not { } last) {
            grown = scale > 1 ? new Grown(scale, tick, scale) : null;
        } else if (scale >= last.Largest || tick - last.Tick > GrownKeepMs) {
            grown = scale > 1 ? new Grown(scale, tick, scale) : null;
        } else if (scale != last.Now) {
            grown = last with { Now = scale };
        }
    }

    // GrownScale at the holder's last update, or the larger one it had in the last GrownKeepMs.
    public float GrownScale(long tick) => grown is not { } last ? 1 : tick - last.Tick <= GrownKeepMs ? last.Largest : last.Now;

    // The share the enabled buffs held cut from the cooldowns of a cooldown group (SkillCastRules.GroupReduceRate).
    public float CooldownGroupRate(int groupId) {
        return Util.SkillCastRules.GroupReduceRate(EnumerateBuffs().Where(buff => buff.Enabled).Select(buff => buff.Metadata.Property.CooldownGroupRates), groupId);
    }

    // The special effects (SpecialEffectRules) of the enabled buffs held, one per buff.
    public IEnumerable<SpecialEffectMetadata> SpecialEffects() => SpecialEffects(EnumerateBuffs());

    public static IEnumerable<SpecialEffectMetadata> SpecialEffects(IEnumerable<Buff> held) {
        return held.Where(buff => buff.Enabled && buff.Metadata.Property.SpecialEffect != null)
            .Select(buff => buff.Metadata.Property.SpecialEffect!).ToList();
    }

    // The random the special effects roll with (tests set their own).
    public Random SpecialEffectRandom { get; set; } = Random.Shared;

    // The special effects of a type held that take effect this time (SpecialEffectRules.Taken). A player holder is
    // sent the activateMsg of each one taken.
    public List<SpecialEffectMetadata> TakeSpecialEffects(int type, Func<SpecialEffectMetadata, bool>? applies = null) {
        List<SpecialEffectMetadata> taken = RollSpecialEffects(type, applies);
        NotifySpecialEffects(taken);
        return taken;
    }

    // TakeSpecialEffects without the messages: the caller sends them with NotifySpecialEffects (after a store, say).
    public List<SpecialEffectMetadata> RollSpecialEffects(int type, Func<SpecialEffectMetadata, bool>? applies = null) {
        return SpecialEffectRules.Taken(SpecialEffects(), type, SpecialEffectRandom, applies);
    }

    // The messages of the effects taken (their activateMsg).
    public void NotifySpecialEffects(IEnumerable<SpecialEffectMetadata> taken) {
        if (Actor is FieldPlayer player) {
            foreach (string message in SpecialEffectRules.Messages(taken)) {
                player.Session.Send(NoticePacket.Message(message));
            }
        }
    }

    // The resistance rates of the buffs held, each times its stack count (Buff.StackFactor).
    public float GetResistance(BasicAttribute attribute) => Sums().Resistance(attribute);

    // The damage taken rate of the buffs held for physical (true) or magical (false) hits.
    public float DamageTakenRate(bool physical) => physical ? Sums().PhysicalDamageTaken : Sums().MagicalDamageTaken;

    // The recovery rate of the buffs held for potion heals (true) or other heals (false).
    public float RecoveryRate(bool item) => item ? Sums().ItemRecovery : Sums().HealRecovery;

    public (int, float) GetInvokeValues(InvokeEffectType invokeType, int skillId, params int[] skillGroup) {
        return Sums().Invokes(invokeType, skillId, skillGroup);
    }

    public (int, float) GetEffectInvokeValues(InvokeEffectType invokeType, int effectId, int effectGroupId) {
        return Sums().EffectInvokes(invokeType, effectId, effectGroupId);
    }

    // The invoke values and rates of a type for a skill, summed over every buff held, each times its stack count
    // (Buff.StackFactor), as the client sums them (additionalcli_2.cpp:938). The same buff from two casters counts
    // twice, and a removed buff leaves nothing behind. An invoke is keyed on the first of skillID, effectID,
    // skillGroupID and effectGroupID it has (CollectInvokeEffectStats, additionalcli_2.cpp:851): one with an effectID
    // and no skillID is an effect's, and counts for no skill.
    public static (int, float) SumInvokes(IEnumerable<(AdditionalEffectMetadataInvokeEffect? Invoke, int Stacks)> held,
            InvokeEffectType invokeType, int skillId, params int[] skillGroup) {
        return Sum(held, invokeType, meta => meta.SkillId != 0 ? meta.SkillId == skillId
            : meta.EffectId == 0 && meta.SkillGroupId != 0 && skillGroup.Contains(meta.SkillGroupId));
    }

    // The invoke values and rates of a type for an additional effect: the invokes keyed on its id (effectID) or on
    // its effect group (effectGroupID, the played client's groupIDs: AdditionalEffectMetadataProperty.InvokeGroupId),
    // summed as SumInvokes does. The client counts these for its own display only (dpsmetersystem.cpp:1145), so what
    // each type changes is chosen here (BuffManager.AddBuff, Buff.ApplyRecovery, StatsManager.AddBuffs).
    public static (int, float) SumEffectInvokes(IEnumerable<(AdditionalEffectMetadataInvokeEffect? Invoke, int Stacks)> held,
            InvokeEffectType invokeType, int effectId, int effectGroupId) {
        return Sum(held, invokeType, meta => EffectKeyed(meta, effectId, effectGroupId));
    }

    // Whether an invoke is an effect's and names this effect (its id, or its effect group when it has one).
    public static bool EffectKeyed(AdditionalEffectMetadataInvokeEffect meta, int effectId, int effectGroupId) {
        if (meta.SkillId != 0) {
            return false;
        }
        if (meta.EffectId != 0) {
            return meta.EffectId == effectId;
        }
        return meta.SkillGroupId == 0 && meta.EffectGroupId != 0 && meta.EffectGroupId == effectGroupId;
    }

    private static (int, float) Sum(IEnumerable<(AdditionalEffectMetadataInvokeEffect? Invoke, int Stacks)> held,
            InvokeEffectType invokeType, Func<AdditionalEffectMetadataInvokeEffect, bool> keyed) {
        float value = 0, rate = 0;
        foreach ((AdditionalEffectMetadataInvokeEffect? meta, int stacks) in held) {
            if (meta == null || !keyed(meta)) {
                continue;
            }
            for (int i = 0; i < meta.Types.Length; i++) {
                if (meta.Types[i] == invokeType) {
                    value += Buff.ByStacks(meta.Values[i], stacks);
                    rate += Buff.ByStacks(meta.Rates[i], stacks);
                }
            }
        }

        return ((int) value, rate);
    }

    // The health a shield starts with, set before it is held: a hit that finds a shield of 0 breaks it.
    private long FullShield(AdditionalEffectMetadataShield shield) => shield switch {
        { HpValue: > 0 } => shield.HpValue,
        { HpByTargetMaxHp: > 0f } => (long) (Actor.Stats.Values[BasicAttribute.Health].Total * shield.HpByTargetMaxHp),
        _ => 0,
    };

    // An npc's new shield starts over: the results of the one before are gone. A hit may have broken it already.
    private void SetShield(Buff buff) {
        if (buff.Metadata.Shield == null || Actor is not FieldNpc npc) {
            return;
        }

        lock (shieldLock) {
            if (!buff.ShieldEnded) {
                npc.AiExtraData[BrokenShieldSuccess] = 0;
                npc.AiExtraData[BrokenShieldFail] = 0;
                npc.AiExtraData[BrokenShieldRemainTick] = 0;
            }
            WriteShieldHealth();
        }
    }

    // <ModifyOverlapCountProperty>: each held copy of a named effect gains or loses stacks, and goes at 0. Run on the
    // add, or by DelayedStart once the level's delayTick is over.
    private void ModifyBuffStackCount(Buff buff) {
        if (buff.Metadata.ModifyOverlapCount.Length <= 0) {
            return;
        }
        foreach (AdditionalEffectMetadataModifyOverlapCount modifyOverlapCount in buff.Metadata.ModifyOverlapCount) {
            foreach (Buff buffResult in EnumerateBuffs(modifyOverlapCount.Id).Where(b => b.Stack(modifyOverlapCount.OffsetCount))) {
                if (buffResult.Stacks <= 0) {
                    Remove(buffResult.Id, buffResult.Caster.ObjectId);
                    continue;
                }
                Actor.Field.Broadcast(BuffPacket.Update(buffResult));
            }
        }
    }

    private void SetMount(Buff buff) {
        if (buff.Metadata.Property.RideId == 0 || Actor is not FieldPlayer player) {
            return;
        }

        if (!player.Session.Ride.Mount(buff.Metadata)) {
            logger.Error("Failed to mount {Id} on {Object}", buff.Id, Actor.ObjectId);
            Remove(buff.Id, Actor.ObjectId);
        }
    }

    private void SetUpdates(Buff buff) {
        // <CancelEffectProperty> takes the named buffs on the add only for a level without a delayTick; a delayed level
        // cancels when its delay is over (Buff.Update). The client loads delayTick (additionalactionadditional.cpp:1057,
        // AdditionalLevelData +0x3c) and reads it nowhere else, so the server times it. Taunting Feint's 11000284 (KR:
        // delayTick 1600) takes the feint 11000281-11000283 1.6 s after the cast, not with it.
        if (buff.Metadata.Update.Cancel != null && buff.Metadata.Property.DelayTick <= 0) {
            CancelBuffs(buff, buff.Metadata.Update.Cancel);
        }

        // A delayed level resets cooldowns and gives back uses once its delay is over too (DelayedStart): Soul
        // Binder's 11100005 (KR: delayTick 100) resets 11100101-11100105 with its cancel of 11100061, and 11100298
        // resets 11100292 with its stack change on 11100297.
        if (buff.Metadata.Property.DelayTick <= 0) {
            ResetCooldowns(buff);
            GiveBackRecharge(buff);
        }
    }

    // What a level with a delayTick does at its start once the delay is over (Buff.Update): its stack change, its
    // cooldown resets and its given-back uses. Its cancel is the buff's own (Buff.ApplyCancel).
    internal void DelayedStart(Buff buff) {
        ModifyBuffStackCount(buff);
        ResetCooldowns(buff);
        GiveBackRecharge(buff);
    }

    private void ResetCooldowns(Buff buff) {
        if (buff.Metadata.Update.ResetCooldown.Length > 0 && Actor is FieldPlayer player) {
            foreach (int skillId in buff.Metadata.Update.ResetCooldown) {
                player.Session.Config.SetSkillCooldown(skillId);
            }
        }
    }

    // <RemoveRechargingCount>: each start of the effect on a player, its first copy and every reapply that restarts
    // or stacks it, gives the skill its uses back (ConfigManager.GiveBackRecharge). The client reads the row nowhere,
    // so the server sends it. Focused Fire 10600181 puts 10600280 (2 uses, restarting) on its caster with each hit.
    private void GiveBackRecharge(Buff buff) {
        if (buff.Metadata.Update?.RemoveRecharge is { Count: > 0 } remove && Actor is FieldPlayer player) {
            player.Session.Config.GiveBackRecharge(remove.SkillId, remove.Count);
        }
    }

    // An event's skills give effects whose own events run inside it. In the game's data no such chain is longer than a few
    // steps. A server pack's effect can set itself off again, which would end in a stack overflow and with it the server,
    // or double at each step: past these limits the rest of the chain is left out. Chosen here.
    internal const int MaxEventDepth = 64;
    internal const int MaxChainedEvents = 2000;
    [ThreadStatic] private static int eventDepth;
    [ThreadStatic] private static int chainedEvents;
    private static long endedChainTick = long.MinValue;

    public void TriggerEvent(IActor caster, IActor owner, IActor target, EventConditionType type, int skillId = 0, int buffId = 0) {
        if (eventDepth == 0) {
            chainedEvents = 0;
        }
        if (eventDepth >= MaxEventDepth || ++chainedEvents > MaxChainedEvents) {
            NoteEndedChain(type, skillId, buffId);
            return;
        }
        eventDepth++;
        try {
            RunEvent(owner, target, type, skillId, buffId);
        } finally {
            eventDepth--;
        }
    }

    // One line in 10 s: such a chain can come back with every hit.
    private void NoteEndedChain(EventConditionType type, int skillId, int buffId) {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref endedChainTick);
        if (last != long.MinValue && now - last < 10_000 || Interlocked.CompareExchange(ref endedChainTick, now, last) != last) {
            return;
        }
        logger.Warning("A chain of effects on {ObjectId} that sets itself off was ended at {Type} of {Id}: see the event skills of that effect",
            Actor.ObjectId, type, buffId != 0 ? buffId : skillId);
    }

    private void RunEvent(IActor owner, IActor target, EventConditionType type, int skillId, int buffId) {
        foreach (Buff buff in EnumerateBuffs()) {
            if (!buff.Enabled) {
                continue;
            }
            // A hasBuffOwner test in a buff's event skills takes the copies of whoever cast that buff: the holder for a
            // buff of its own, the player for a debuff it put on an enemy (10300271 reaching 10 stacks on its target).
            // The event skills' caster (skillOwner or skillTarget 3) is the buff's caster too, as for its interval skills
            // (Buff.TickSkills): the client loads skillOwner and never reads it (additionalactionadditional.cpp:596-598).
            // So the Ranger's mark 10500281 casts its dot 10500282 as the Ranger, and 10800201 gives the Assassin its
            // 10800202; before, both were the marked holder's own. Every caller names the holder as the event's caster.
            owner.ApplyEffects(buff.Metadata.Skills, buff.Caster, owner, type, skillId, buffId, ownedBy: buff.Caster, targets: [target]);
        }
    }

    // A held effect given again takes away once more what it cancels. AddBuff leaves this out for an effect that keeps its
    // end (resetCondition 1), as nothing of it starts again; the caller asks for it where each giving counts by itself.
    public void CancelAgain(int id) {
        foreach (Buff buff in EnumerateBuffs(id)) {
            if (buff.Metadata.Update.Cancel != null && buff.Metadata.Property.DelayTick <= 0) {
                CancelBuffs(buff, buff.Metadata.Update.Cancel);
            }
        }
    }

    private void CancelBuffs(Buff buff, AdditionalEffectMetadataUpdate.CancelEffect cancel) {
        (int buffId, int casterId)[] buffsToRemove = EnumerateBuffs()
            .Where(held => held != buff && Buff.Cancels(cancel, buff.Caster.ObjectId, held.Id, held.Metadata.Property.Category, held.Caster.ObjectId))
            .Select(held => (held.Id, held.Caster.ObjectId))
            .ToArray();
        Remove(buffsToRemove);
    }

    // MotionProperty clearCondition: the holder taking one of the listed states ends the buff (Dark Sight 10800051 ends on
    // a jump, a ladder, an emotion or death; the npc hides 49100021-49100029 on a jump, their hit state 13 being one the
    // server's npc AI never takes). The client loads the list and leaves it to the server. A player's state comes from
    // its state sync on the packet handler's thread, so the buffs are copied as there.
    public void ClearOnState(ActorState state) {
        (int buffId, int casterId)[] cleared = EnumerateBuffs()
            .Where(buff => buff.Metadata.Property.ClearConditions is { } states && states.Contains(state))
            .Select(buff => (buff.Id, buff.Caster.ObjectId))
            .ToArray();
        if (cleared.Length > 0) {
            Remove(cleared);
        }
    }

    public void ModifyDuration(int buffId, int modifyValue) {
        foreach (Buff buff in EnumerateBuffs(buffId)) {
            buff.UpdateEndTime(modifyValue);
        }
    }

    public virtual void Update(long tickCount) {
        bool resume = procsHeld;
        procsHeld = false;
        List<Buff> held = EnumerateBuffs();
        TrackScale(held, tickCount);
        foreach (Buff buff in held) {
            if (resume) {
                buff.SkipMissedProcs(tickCount);
            }
            buff.Update(tickCount);
        }
    }

    // The holder gets no updates for now (dead, or given its field's buffs before it arrives there): its buffs' proc
    // timers keep their schedule, and the first update after pays none of the procs missed (Buff.SkipMissedProcs).
    // Before, a field's damage entrance buff kept on death (70002121: keepCondition 99, a 1 s interval, deadKeepEffect)
    // paid every missed second on the revive, one proc per update: 11 dots of its tick skill 70002182 in 0.3 s. Its
    // tick skill's begin condition has allowDeadState 0, so no dot lands on a dead holder either.
    public void HoldProcs() => procsHeld = true;

    public void LeaveField() {
        if (Actor.Field == null) {
            return;
        }
        List<(int id, int casterId)> buffsToRemove = [];
        foreach (MapEntranceBuff buff in Actor.Field.Metadata.EntranceBuffs) {
            buffsToRemove.Add((buff.Id, Actor.ObjectId));
        }
        foreach (Buff buff in EnumerateBuffs().Where(b => b.Metadata.Property.RemoveOnLeaveField)) {
            buffsToRemove.Add((buff.Id, buff.Caster.ObjectId));
        }
        Remove(buffsToRemove.ToArray());
    }

    private void EnterField() {
        HoldProcs(); // given before the arrival: the holder's first update in the field is later
        foreach (MapEntranceBuff buff in Actor.Field.Metadata.EntranceBuffs) {
            AddBuff(Actor, Actor, buff.Id, buff.Level, Actor.Field.FieldTick);
        }

        if (Actor.Field.Metadata.Property.Type == MapType.Pvp) {
            List<(int id, int casterId)> buffsToRemove = [];
            foreach (Buff buff in EnumerateBuffs()) {
                if (buff.Metadata.Property.RemoveOnPvpZone) {
                    buffsToRemove.Add((buff.Id, buff.Caster.ObjectId));
                }

                if (!buff.Metadata.Property.KeepOnEnterPvpZone) {
                    buffsToRemove.Add((buff.Id, buff.Caster.ObjectId));
                }
            }
            Remove(buffsToRemove.ToArray());
        }
        // The effects that clear their cooldown there can come again at once (SkillCastRules.PvpZoneClears); the
        // town ones come back on the way out (PvpCooldownHold).
        List<int> cleared = SkillCastRules.PvpZoneClears(Actor.Field.Metadata.Property.Type, CooldownTimes.Keys,
            id => Actor.Field.SkillMetadata.TryGetEffect(id, 1, out AdditionalEffectMetadata? effect) && effect.Property.ClearCooldownOnPvpZone);
        PvpHold.EnterMap(Actor.Field.Metadata.Property.Type == MapType.Pvp, CooldownTimes, cleared, Actor.Field.FieldTick);
        foreach (int id in cleared) {
            CooldownTimes.TryRemove(id, out _);
        }

        if (Actor.Field.Metadata.Property.Region == MapRegion.ShadowWorld) {
            if (Actor is FieldPlayer player) {
                AddBuff(Actor, Actor, player.Session.ServerTableMetadata.ConstantsTable.shadowWorldBuffHpUp, 1, Actor.Field.FieldTick);
                AddBuff(Actor, Actor, player.Session.ServerTableMetadata.ConstantsTable.shadowWorldBuffMoveProtect, 1, Actor.Field.FieldTick);
            }
        }
    }

    // The prestige abilities the account's prestige level has reached: each is an effect whose level is the
    // ability's step (PrestigeRules.AbilityStep). The client's prestige window shows an ability as locked
    // until the character has the effect at that level.
    public void RefreshPrestigeBuffs() {
        if (Actor is not FieldPlayer player) {
            return;
        }

        int prestigeLevel = player.Session.Exp.PrestigeLevel;
        foreach (PrestigeLevelAbilityMetadata ability in player.Session.TableMetadata.PrestigeLevelAbilityTable.Entries.Values) {
            short step = PrestigeRules.AbilityStep(ability.Id, ability.RequiredLevel, ability.Interval, ability.MaxCount, prestigeLevel);
            if (step > 0 && ability.BuffId > 0 && !HasBuff(ability.BuffId, step)) {
                AddBuff(Actor, Actor, ability.BuffId, step, Actor.Field.FieldTick);
            }
        }
    }

    // The effects of a worn item and of its gems.
    public IEnumerable<ItemMetadataAdditionalEffect> ItemEffects(Item item) {
        foreach (ItemMetadataAdditionalEffect effect in item.Metadata.AdditionalEffects) {
            yield return effect;
        }
        if (item.Socket == null) {
            yield break;
        }
        foreach (ItemGemstone? gem in item.Socket.Sockets) {
            if (gem != null && Actor.Field.ItemMetadata.TryGet(gem.ItemId, out ItemMetadata? metadata)) {
                foreach (ItemMetadataAdditionalEffect effect in metadata.AdditionalEffects) {
                    yield return effect;
                }
            }
        }
    }

    public IEnumerable<int> ItemEffectIds(Item item) => ItemEffects(item).Select(effect => effect.Id);

    // The effects the worn items gave at the last sync, with the level and the number of items and gems giving each.
    private Dictionary<int, (short Level, int Count)> itemEffects = new();

    // Each effect the given items and gems carry, at its highest level and with how many of them carry it.
    public static Dictionary<int, (short Level, int Count)> CountItemEffects(IEnumerable<ItemMetadataAdditionalEffect> effects) {
        return effects.GroupBy(effect => effect.Id)
            .ToDictionary(group => group.Key, group => (group.Max(effect => effect.Level), group.Count()));
    }

    /// <summary>
    /// Makes the worn items' effects held follow what is worn: every stat refresh calls it. An effect no counted item or
    /// gem gives any more is taken (a gem that left its socket, an item taken off or run out). An effect with a stack
    /// maximum has one stack per item or gem that gives it, up to the maximum, as the client's texts say: six gems of
    /// 40220121 ("Equip 6 to increase bonus attack by 220", effect 90051022 needs six stacks of 90051021), each armour piece
    /// of a set "adds 6% attack speed and physical damage" (90050809, maximum 5). An effect whose givers did not change
    /// is left alone, so a refresh neither adds a stack nor restarts it.
    /// </summary>
    public void SyncItemEffects(IEnumerable<Item> counted, IEnumerable<Item> uncounted) {
        Dictionary<int, (short Level, int Count)> before = itemEffects;
        Dictionary<int, (short Level, int Count)> now = CountItemEffects(counted.SelectMany(ItemEffects));
        itemEffects = now;

        // A lower level than before is given anew: AddBuff only raises a level.
        IEnumerable<int> lowered = now.Where(effect => before.TryGetValue(effect.Key, out (short Level, int Count) old) && effect.Value.Level < old.Level)
            .Select(effect => effect.Key);
        int[] taken = ItemEffectsToTake(uncounted.SelectMany(ItemEffectIds).Union(before.Keys), now.Keys, id => HasBuff(id, 0))
            .Union(lowered).ToArray();
        Remove(taken.Select(id => (id, Actor.ObjectId)).ToArray());

        foreach ((int id, (short level, int count)) in now) {
            if (!HasBuff(id, level)) {
                AddBuff(Actor, Actor, id, level, Actor.Field.FieldTick, count);
            } else if (before.TryGetValue(id, out (short Level, int Count) old) && GetBuff(id, Actor.ObjectId) is { } buff) {
                int stacks = Buff.AddStacks(count, buff.Metadata.Property.MaxCount) - Buff.AddStacks(old.Count, buff.Metadata.Property.MaxCount);
                if (stacks > 0) {
                    AddBuff(Actor, Actor, id, level, Actor.Field.FieldTick, stacks);
                } else if (stacks < 0) {
                    // One stays while an item gives it, also when something else had taken stacks off.
                    buff.RemoveStack(Math.Min(-stacks, buff.Stacks - 1));
                    Actor.Field.Broadcast(BuffPacket.Update(buff));
                }
            }
        }
    }

    // The item effects to take from the wearer: the ones of the worn items that no longer count, held now, that no
    // counted worn item gives as well.
    public static int[] ItemEffectsToTake(IEnumerable<int> uncounted, IEnumerable<int> counted, Func<int, bool> held) {
        return uncounted.Except(counted).Where(held).ToArray();
    }

    public void RemoveItemBuffs(Item item) {
        Remove(ItemEffectIds(item).Select(id => (id, Actor.ObjectId)).ToArray());
    }

    // The proc cooldowns still running and the ones held for the way out of a PvP zone, as the World keeps them.
    public List<EffectCooldownInfo> GetSaveCacheCooldowns(long currentTick, long stopTime) {
        return CooldownTimes.Select(cooldown => (cooldown.Key, cooldown.Value, false))
            .Concat(PvpHold.Snapshot().Held.Select(cooldown => (cooldown.Key, cooldown.Value, true)))
            .Where(cooldown => cooldown.Item2 > currentTick)
            .Select(cooldown => new EffectCooldownInfo {
                EffectId = cooldown.Item1,
                MsRemaining = (int) Math.Min(cooldown.Item2 - currentTick, int.MaxValue),
                StopTime = stopTime,
                PvpHeld = cooldown.Item3,
            }).ToList();
    }

    public void SetCacheCooldowns(IList<EffectCooldownInfo> cooldowns, bool pvpStay, long currentTick) {
        foreach (EffectCooldownInfo info in cooldowns.Where(info => !info.PvpHeld)) {
            CooldownTimes[info.EffectId] = currentTick + info.MsRemaining;
        }
        PvpHold.Load(cooldowns.Where(info => info.PvpHeld).Select(info => KeyValuePair.Create(info.EffectId, currentTick + info.MsRemaining)), pvpStay);
    }

    public void SetCacheBuffs(IList<BuffInfo> cacheBuffs, long currentTick) {
        if (Actor is not FieldPlayer player) {
            return;
        }

        foreach (BuffInfo info in cacheBuffs) {
            if (!player.Field.SkillMetadata.TryGetEffect(info.Id, (short) info.Level, out AdditionalEffectMetadata? additionalEffect)) {
                logger.Error("Invalid buff: {SkillId},{Level}", info.Id, info.Level);
                continue;
            }

            if (additionalEffect.Property.UseInGameTime || info.MsRemaining > 0) {
                AddBuff(Actor, Actor, info.Id, (short) info.Level, currentTick, info.Stacks, info.MsRemaining, restored: true, shieldHealth: info.HasShieldHealth ? info.ShieldHealth : null);
            }
        }
    }

    public void Remove(params (int id, int casterId)[] buffIds) {
        foreach ((int id, int casterId) in buffIds) {
            Remove(id, casterId);
        }
    }

    // A buff held once per caster (casterIndividualBuff) is removed only for the caster named, so a removal that
    // means "this buff" (death, leaving the field, a cancel, a broken shield) names the buff's own caster.
    public static bool RemoveMatches(bool casterIndividual, int buffCasterId, int casterId) {
        return !casterIndividual || buffCasterId == casterId;
    }

    // broadcast false: the client keeps its icon of the buff (a higher level put in its place, sent as an update).
    public bool Remove(int id, int casterId, bool broadcast = true) {
        //TODO: Check if buff is removable/should be removed
        bool refreshStats = false;
        List<Buff> buffsToRemove = [];
        foreach (Buff buff in EnumerateBuffs(id)) {
            if (!RemoveMatches(buff.Metadata.Property.CasterIndividualBuff, buff.Caster.ObjectId, casterId)) {
                continue;
            }

            buffsToRemove.Add(buff);
            if (HasStatus(buff.Metadata)) {
                refreshStats = true;
            }
        }

        if (Reflect?.SourceBuffId == id) {
            Reflect = null;
        }

        foreach (Buff buff in buffsToRemove) {
            // Taken off by another thread since the copy: that one tells the field and the triggers.
            if (!TryRemove(buff)) {
                continue;
            }
            // AdditionalCliList::Remove (additionalcli_2.cpp:259-265) takes the level's skill set off.
            if (Actor is FieldPlayer setHolder) {
                setHolder.Session.SkillSets.Remove(buff.Metadata.Property.SkillSetId);
            }
            NoteLost(buff, buff.Enabled);
            if (broadcast) {
                Actor.Field.Broadcast(BuffPacket.Remove(buff));
            }
            if (buff.Metadata.Property.RideId > 0) {
                refreshStats = true;
                if (Actor is FieldPlayer player && player.Session.Ride.Ride?.Action is RideOnActionBattle battle && battle.SkillId == buff.Id) {
                    player.Session.Ride.Dismount(RideOffType.AdditionalEffect);
                }
            }
            TriggerEvent(Actor, Actor, Actor, EventConditionType.OnEffectRemoved, buffId: buff.Id);
        }
        if (refreshStats) {
            Actor.Stats.Refresh();
        }
        if (buffsToRemove.Any(buff => buff.Metadata.Shield != null)) {
            lock (shieldLock) {
                WriteShieldHealth();
            }
        }
        if (Actor is FieldPlayer fishing && buffsToRemove.Any(buff => buff.Metadata.Property.EventType == BuffEventType.AutoFish)) {
            fishing.Session.Fishing.AutoFishRemoved(HasBuff(BuffEventType.AutoFish));
        }

        return true;
    }

    public void OnDeath() {
        foreach (Buff buff in EnumerateBuffs()) {
            if (!buff.Metadata.Property.KeepOnDeath) {
                Remove(buff.Id, buff.Caster.ObjectId);
                continue;
            }
            buff.UpdateEnabled();
        }
    }

    private bool CheckImmunity(int newBuffId, BuffCategory category) {
        foreach (Buff buff in EnumerateBuffs()) {
            // Only an enabled holder is immune, as only enabled buffs count in the client's has-buff tests (the client
            // loads ImmuneEffect, additionalactionadditional.cpp:1127-1132, and leaves the check to the server). KR
            // 10500292 and 10500297 are immune only while their begin condition holds (FORK.md). The condition is
            // tested now, not taken from the holder's last update, so a buff gained or lost just before counts.
            if (!buff.Metadata.Update.ImmuneIds.Contains(newBuffId) && !buff.Metadata.Update.ImmuneCategories.Contains(category)) {
                continue;
            }
            if (buff.UpdateEnabled()) {
                return false;
            }
        }

        return true;
    }

    public List<Buff> GetSaveCacheBuffs() {
        return EnumerateBuffs()
            .Where(buff => !buff.Metadata.Property.RemoveOnLogout)
            .ToList();
    }

    public void UpdateEnabled() {
        foreach (Buff buff in EnumerateBuffs()) {
            buff.UpdateEnabled();
        }
    }
}
