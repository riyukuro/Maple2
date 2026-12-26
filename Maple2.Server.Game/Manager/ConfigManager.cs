using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.Manager;

public class ConfigManager {
    private const int TOTAL_HOT_BARS = 3;

    private readonly GameSession session;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    private ConstantsTable Constants => session.ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    private readonly IDictionary<int, KeyBind> keyBinds;
    private short activeHotBar;
    private readonly List<HotBar> hotBars;
    private bool pendingHotBarLoad;
    private IList<SkillMacro> skillMacros;
    private IList<Wardrobe> wardrobes;
    private IList<int> favoriteStickers;
    private readonly IList<long> favoriteDesigners;
    private readonly IDictionary<LapenshardSlot, int> lapenshards;
    private readonly IDictionary<int, SkillCooldown> skillCooldowns;
    // skillCooldowns and lastCasts are written from the session (casts, map loads, the save) and from the field
    // thread (an effect's cooldown reset or recharge give-back, BuffManager): each use locks skillCooldowns. A
    // SkillCooldown handed out (GetSkillCooldown, BlockingCooldown) is read after the lock.
    // The town cooldowns a PvP-zone entry ended, put back on the way out.
    public readonly PvpCooldownHold<SkillCooldown> PvpHold = NewPvpHold();
    private readonly IDictionary<int, SkillCastRules.LastCast> lastCasts;
    // The last town casts of those skills, put back with them: a job skill's cooldown is checked on its last cast
    // (CastTimingRefusal). Over a session move both are made again from the cooldowns kept (LastCastOf).
    private readonly PvpCooldownHold<SkillCastRules.LastCast> pvpCastHold = new(CastHoldEnd);
    // When the server last ended a skill's cooldown or gave it uses back (ResendCooldownAfterReset).
    private Dictionary<int, long>? resetTicks;
    // The last recharge use, a cast's or one a held repeat took at a tick sync (TakeSyncRechargeUse), of each record
    // (SkillCastRules.RechargeId), for the skill's gap. Cleared with lastCasts; made at the first such use.
    private Dictionary<int, (int CastTick, long ServerTick, int? CountedTick)>? rechargeUses;
    private SkillCastRules.LastMotion? lastMotion;
    public readonly LagBudget Lag = new(); // casts and held-skill iterations that arrive early
    public readonly LagBudget MoveLag = new(); // position syncs that arrive early
    public readonly LagBudget ItemCooldownLag = new(); // item skill uses that arrive early by a held earlier use
    public readonly ClockRate CastClock = new(ClockRate.CastBoundMs, ClockRate.CastBackMs);
    private StunWatch? stunWatch;
    public StunWatch StunWatch => LazyInitializer.EnsureInitialized(ref stunWatch)!; // which of its stuns the client has heard of
    public readonly ClockRate SyncClock = new(ClockRate.SyncBoundMs);
    // The log-only lines of the cast checks and the lines of the casts their timing refused; the log-only lines of the
    // attack point checks and the lines of the points dropped; the lines of the target packet hits skipped; the arrow hits further than the arrow flew, and
    // those behind a wall.
    public readonly LogGate CastLog = new();
    public readonly LogGate CastRefusedLog = new();
    public readonly LogGate PointLog = new();
    public readonly LogGate PointDroppedLog = new();
    public readonly LogGate HitLog = new();
    public readonly LogGate StepLog = new();
    public readonly LogGate WallLog = new();
    // Region target packets whose owner position lies past SkillHitRules.RegionOwnerTrust (the server position stands in).
    public readonly LogGate RegionLog = new();
    // Region hits past a box collider in the line of sight the client tests (SkillHitRules.SightBlocker), refused.
    public readonly LogGate SightLog = new();
    public readonly ArrowLag ArrowLag = new(); // arrow packets that arrive closer together than the arrow flew
    // InteractObject ends and StateReact packets that arrive early.
    public readonly LagBudget InteractLag = new();
    // InteractObject ends sooner than the object's cast after the start (InteractRules.EndTiming).
    public readonly LogGate InteractLog = new();
    // StateReact packets sooner than the reactor's cast after the last one (ReactorRules.ReactEarlyBy).
    public readonly LogGate ReactLog = new();
    // StateFallDamage heights above the z range of the records since the last one (FallHeightWatch), logged only.
    public readonly FallHeightWatch FallWatch = new();
    public readonly LogGate FallLog = new();
    private long heldCastUid;
    private long heldAttackSpeed;
    private readonly IDictionary<string, int> statLimits;

    public long DeathPenaltyEndTick {
        get => session.Player.Value.Character.DeathTick;
        private set => session.Player.Value.Character.DeathTick = value;
    }
    public short DeathCount {
        get => session.Player.Value.Character.DeathCount;
        private set => session.Player.Value.Character.DeathCount = value;
    }
    public int InstantReviveCount;
    private readonly StatAttributes statAttributes;
    private readonly SkillPoint skillPoints;
    public readonly IDictionary<int, int> GatheringCounts;
    public readonly IDictionary<int, int> GuideRecords;
    public int ExplorationProgress;

    public readonly SkillManager Skill;

    public ConfigManager(GameStorage.Request db, GameSession session) {
        this.session = session;
        keyBinds = new Dictionary<int, KeyBind>();
        hotBars = [];
        skillMacros = new List<SkillMacro>();
        lapenshards = new Dictionary<LapenshardSlot, int>();
        skillCooldowns = new Dictionary<int, SkillCooldown>();
        lastCasts = new Dictionary<int, SkillCastRules.LastCast>();

        (
            IList<KeyBind>? KeyBinds,
            IList<QuickSlot[]>? HotBars,
            IList<SkillMacro>? Macros,
            IList<Wardrobe>? Wardrobes,
            IList<int>? FavoriteStickers,
            IList<long>? FavoriteDesigners,
            IDictionary<LapenshardSlot, int>? Lapenshards,
            int InstantReviveCount,
            int ExplorationProgress,
            IDictionary<AttributePointSource, int>? StatPoints,
            IDictionary<BasicAttribute, int>? Allocation,
        SkillPoint? SkillPoint,
            IDictionary<int, int>? GatheringCounts,
            IDictionary<int, int>? GuideRecords,
        SkillBook? SkillBook
            ) load = db.LoadCharacterConfig(session.CharacterId);
        if (load.KeyBinds != null) {
            foreach (KeyBind keyBind in load.KeyBinds) {
                SetKeyBind(keyBind);
            }
        }
        Skill = new SkillManager(session, load.SkillBook ?? new SkillBook());

        for (int i = 0; i < TOTAL_HOT_BARS; i++) {
            hotBars.Add(new HotBar(load.HotBars?.ElementAtOrDefault(i)));
        }

        if (load.HotBars == null) {
            UpdateHotbarSkills();
        }

        skillMacros = load.Macros ?? new List<SkillMacro>();
        wardrobes = load.Wardrobes ?? new List<Wardrobe>();
        favoriteStickers = load.FavoriteStickers ?? new List<int>();
        favoriteDesigners = load.FavoriteDesigners ?? new List<long>();
        lapenshards = load.Lapenshards ?? new Dictionary<LapenshardSlot, int>();
        GatheringCounts = load.GatheringCounts ?? new Dictionary<int, int>();
        GuideRecords = load.GuideRecords ?? new Dictionary<int, int>();
        skillPoints = load.SkillPoint ?? new SkillPoint();
        ExplorationProgress = load.ExplorationProgress;
        // The day's paid revives, kept per character in character-config and cleared by the daily reset. The client
        // learns the count only from RevivalCount (CSceneStateGame::OnRevivalCount), so a login sends the stored one.
        InstantReviveCount = load.InstantReviveCount;

        statLimits = new Dictionary<string, int>() {
            { "StatPointLimit_str", Constants.StatPointLimit_str },
            { "StatPointLimit_dex", Constants.StatPointLimit_dex },
            { "StatPointLimit_int", Constants.StatPointLimit_int },
            { "StatPointLimit_luk", Constants.StatPointLimit_luk },
            { "StatPointLimit_hp", Constants.StatPointLimit_hp },
            { "StatPointLimit_cap", Constants.StatPointLimit_cap }
        };

        statAttributes = new StatAttributes(statLimits);
        LoadStoredStatPoints(load.StatPoints, load.Allocation);
    }

    // The stored stat point sources and allocation of a login. The prestige source is always counted again, so an
    // alt below AdventureLevelStartLevel has none; an allocation above the new total is reset.
    internal void LoadStoredStatPoints(IDictionary<AttributePointSource, int>? stored, IDictionary<BasicAttribute, int>? allocation) {
        if (stored != null) {
            foreach ((AttributePointSource source, int amount) in stored) {
                statAttributes.Sources[source] = amount;
            }
        }
        statAttributes.Sources[AttributePointSource.Prestige] = RefreshPrestigeAttributePoints();
        if (allocation != null) {
            // Reset points if total points exceed the limit.
            if (allocation.Values.Sum() > statAttributes.TotalPoints) {
                allocation.Clear();
            } else {
                foreach ((BasicAttribute attribute, int amount) in allocation) {
                    statAttributes.Allocation[attribute] = amount;
                }
            }
        }
    }

    // The prestige stat points: the statPoint rows up to the account's prestige level, held while the character is
    // below AdventureLevelStartLevel. The adventure window shows those rows locked below that level and the
    // character window gives the reason text with them only from it (uiadventureleveldialog.cpp:483,
    // uipcinfodialog.cpp:778, Client::Constants AdventureLevelStartLevel +0x9298).
    private int RefreshPrestigeAttributePoints() {
        if (session.Player.Value.Character.Level < Constants.AdventureLevelStartLevel) {
            return 0;
        }
        IEnumerable<PrestigeLevelRewardMetadata> entries = session.TableMetadata.PrestigeLevelRewardTable.Entries.Values.Where(entry => entry.Level <= session.Player.Value.Account.PrestigeLevel && entry.Type == PrestigeAwardType.statPoint);
        return entries.Sum(entry => entry.Value);
    }

    public void UpdateHotbarSkills() {
        SortedDictionary<int, SkillInfo.Skill> skills = Skill.SkillInfo.GetMainLearnedJobSkills(SkillType.Active, SkillRank.Both);

        foreach (HotBar hotBar in hotBars) {
            foreach (QuickSlot quickSlot in hotBar.Slots) {
                if (quickSlot.SkillId > 0 && !skills.ContainsKey(quickSlot.SkillId) && Skill.RaisedLevel(quickSlot.SkillId) is not > 0) {
                    hotBar.RemoveQuickSlot(quickSlot.SkillId, 0);
                }
            }
        }

        foreach ((int skillId, SkillInfo.Skill skill) in skills.Where(skill => skill.Value.Id > 10000000)) {
            if (hotBars[activeHotBar].FindQuickSlotIndex(skillId) == -1) {
                hotBars[activeHotBar].MoveQuickSlot(-1, new QuickSlot(skillId), false);
            }
        }
        session.Send(KeyTablePacket.LoadHotBar(activeHotBar, hotBars));
    }

    public void LoadKeyTable() {
        pendingHotBarLoad = keyBinds.Count == 0;
        session.Send(pendingHotBarLoad
            ? KeyTablePacket.LoadDefault()
            : KeyTablePacket.Load(KeyBindRules.ForSend(keyBinds.Values, GmCheck.IsGm(session.Player.Value.Account.AdminPermissions)), activeHotBar, hotBars));
    }

    // When EnterServer sent LoadDefault (mode 0, default=true), the client skipped reading hotbars
    // (CKeyTable::OnKeyTable, client/ms2/keytable.cpp:292-302), so the first field enter sends LoadHotBars once.
    public bool TakePendingHotBarLoad() {
        if (!pendingHotBarLoad) {
            return false;
        }
        pendingHotBarLoad = false;
        return true;
    }

    public void LoadHotBars() {
        pendingHotBarLoad = false;
        session.Send(KeyTablePacket.LoadHotBar(activeHotBar, hotBars));
    }

    public void InitMacros() {
        session.Send(SkillMacroPacket.Init(skillMacros));
    }

    public void LoadMacros() {
        session.Send(SkillMacroPacket.Load(skillMacros));
    }

    public void LoadWardrobe() {
        for (int i = 0; i < wardrobes.Count; i++) {
            session.Send(WardrobePacket.Load(i, wardrobes[i]));
        }
    }

    #region SkillCooldowns
    public void SetCacheSkillCooldowns(IList<SkillCooldownInfo> cooldowns, long currentTick) {
        lock (skillCooldowns) {
            foreach (SkillCooldownInfo cooldown in cooldowns) {
                SkillCooldown kept = FromCache(cooldown, currentTick, CooldownGroupOf);
                skillCooldowns[cooldown.SkillId] = kept;
                // The client gets the same end (LoadSkillCooldowns), so its next cast of the skill waits for it too.
                if (LastCastOf(kept, currentTick) is { } cast) {
                    lastCasts[kept.SkillId] = cast;
                }
            }
        }
    }

    // The PvP-zone hold the cache kept; none after a World restart (an empty list, no stay).
    public void SetCachePvpHold(IList<SkillCooldownInfo> held, bool stay, long currentTick) {
        PvpHold.Load(held.Select(cooldown => FromCache(cooldown, currentTick, CooldownGroupOf)), cooldown => cooldown.SkillId, stay);
        pvpCastHold.Load(held.Select(cooldown => LastCastOf(FromCache(cooldown, currentTick, CooldownGroupOf), currentTick)).OfType<SkillCastRules.LastCast>(),
            cast => cast.SkillId, stay);
    }

    // A cooldown that ran when the player left the last session (a relog, another channel, a dungeon's server), as a cast
    // now with the time that is left; null when none is left, or for recharge uses (their record is checked itself).
    // Without it the first cast of each skill in a new session was checked against nothing.
    public static SkillCastRules.LastCast? LastCastOf(SkillCooldown cooldown, long tick) =>
        cooldown.RechargeMs > 0 || cooldown.EndTick <= tick ? null
            : new SkillCastRules.LastCast(cooldown.SkillId, cooldown.GroupId, cooldown.EndTick - tick, tick, tick.Truncate32());

    // The hold of the town cooldowns: a skill with recharge uses compares its uses out first.
    public static PvpCooldownHold<SkillCooldown> NewPvpHold() =>
        new(SettledEnd, cooldown => cooldown.RechargeMs > 0 ? cooldown.Charges : 0);

    // The tick a last cast stops holding back the next one at (its cooldown from the cast, at most).
    public static long CastHoldEnd(SkillCastRules.LastCast cast, long tick) => cast.ServerTick + cast.CooldownMs;

    // The cooldown group of a skill level as the metadata gives it now, if the metadata has the level.
    private int? CooldownGroupOf(int skillId, short level) =>
        session.SkillMetadata.TryGet(skillId, level, out SkillMetadata? skill) ? skill.State.CooldownGroupId : null;

    // A kept cooldown takes its skill's cooldown group from the metadata where groupOf finds the skill (a re-ingest
    // can move a skill to another group), else the group it was kept with.
    public static SkillCooldown FromCache(SkillCooldownInfo cooldown, long currentTick, Func<int, short, int?>? groupOf) {
        return new SkillCooldown(cooldown.SkillId, (short) cooldown.SkillLevel) {
            EndTick = currentTick + cooldown.MsRemaining,
            GroupId = groupOf?.Invoke(cooldown.SkillId, (short) cooldown.SkillLevel) ?? cooldown.GroupId,
            Charges = cooldown.Charges,
            RechargeMs = cooldown.RechargeMs,
        };
    }

    public static SkillCooldownInfo ToCache(SkillCooldown cooldown, long currentTick, long stopTime) {
        return new SkillCooldownInfo {
            SkillId = cooldown.SkillId,
            SkillLevel = cooldown.Level,
            GroupId = cooldown.GroupId,
            // Under 0 once it has ended: the World settles the recharge uses of the time away from there.
            MsRemaining = (int) Math.Clamp(cooldown.EndTick - currentTick, int.MinValue, int.MaxValue),
            StopTime = stopTime,
            Charges = cooldown.Charges,
            RechargeMs = cooldown.RechargeMs,
        };
    }

    // The end tick of a kept cooldown at this tick, its recharge uses settled.
    public static long SettledEnd(SkillCooldown cooldown, long tick) {
        if (cooldown.RechargeMs > 0) {
            (cooldown.EndTick, cooldown.Charges) = SkillCastRules.SettleRecharge(cooldown.EndTick, cooldown.Charges, cooldown.RechargeMs, tick);
        }
        return cooldown.EndTick;
    }
    // castTick: the tick the client sent with the cast, null for a use that carries none.
    public void SaveSkillCooldown(SkillMetadata skill, long startTick, int? castTick = null) {
        lock (skillCooldowns) {
            // An accepted cast always starts its cooldown again (it may come up to the slack early); a skill with
            // recharge uses keeps the one that runs while uses are still out (SkillCastRules.SettleRecharge).
            // Skills that share their uses keep one record, on the skill they are counted on.
            long sentTick = castTick is { } sent ? SentTick(sent, startTick) : startTick;
            long lengthMs = CooldownMs(skill, sentTick);
            bool recharge = skill.State.RechargeMaxCount > 0 && !skill.Data.Consume.UseItem;
            (int recordId, short level, int groupId, long stepMs) = recharge ? RechargeRecord(skill, lengthMs, sentTick) : (skill.Id, skill.Level, skill.State.CooldownGroupId, 0);
            skillCooldowns.TryGetValue(recordId, out SkillCooldown? cooldown);
            if (recharge && cooldown != null) {
                ShortenRecharge(cooldown, stepMs);
                (cooldown.EndTick, cooldown.Charges) = SkillCastRules.SettleRecharge(cooldown.EndTick, cooldown.Charges, cooldown.RechargeMs, startTick);
            }
            if (cooldown == null || !recharge || cooldown.Charges <= 0) {
                cooldown = new SkillCooldown(recordId, level) {
                    EndTick = (lengthMs > 0 ? lengthMs : stepMs) + startTick,
                    GroupId = groupId,
                    RechargeMs = stepMs,
                };
                skillCooldowns[recordId] = cooldown;
            }
            if (skill.State.RechargeMaxCount > 0) {
                cooldown.Charges = Math.Clamp(cooldown.Charges + 1, cooldown.Charges, skill.State.RechargeMaxCount);
            }
        }
    }

    // The cooldown the client starts for a cast of the skill now (SkillCastRules.CooldownMs).
    // A reduction the player lost a moment ago counts too: the client may not have known when it sent the cast.
    // tick: when it sent it (SentTick).
    private long CooldownMs(SkillMetadata skill, long tick) {
        (int invokeSeconds, float invokeRate, float groupRate) =
            session.Player.Buffs.RecentCooldownCuts(skill.Id, skill.Property.SkillGroup, skill.State.CooldownGroupId, tick);
        return SkillCastRules.CooldownMs(skill.Data.Condition.CooldownTime, skill.State.IgnoreReduceCooldown, groupRate,
            session.Player.Stats.RecentReduceCooldown(tick) / 1000.0, invokeSeconds, invokeRate);
    }

    // The record a recharge skill's uses are counted on (SkillCastRules.RechargeId), and the length its timer starts again
    // at while uses are out. A skill counted on another one may have no cooldown itself: the client then starts the
    // other one's, at the level the player has it (the cast's level when the job has no such skill).
    private (int SkillId, short Level, int GroupId, long StepMs) RechargeRecord(SkillMetadata skill, long lengthMs, long tick) {
        int recordId = SkillCastRules.RechargeId(skill);
        if (recordId == skill.Id) {
            return (skill.Id, skill.Level, skill.State.CooldownGroupId, lengthMs);
        }
        short level = Skill?.RaisedLevel(recordId) is { } learned and > 0 ? learned : skill.Level;
        if (!session.SkillMetadata.TryGet(recordId, level, out SkillMetadata? origin)) {
            return (recordId, skill.Level, skill.State.CooldownGroupId, lengthMs);
        }
        long originMs = CooldownMs(origin, tick);
        return (recordId, origin.Level, origin.State.CooldownGroupId, originMs > 0 ? originMs : lengthMs);
    }

    // The skill a cooldown of this one is kept on (SkillCastRules.RechargeId); the skill itself when the metadata does not have it.
    private int CooldownIdOf(int skillId, short level = 1) =>
        session.SkillMetadata.TryGet(skillId, level, out SkillMetadata? skill) ? SkillCastRules.RechargeId(skill) : skillId;

    // Takes the length the client would start a recharge cooldown at now when it is shorter than the kept one
    // (SkillCastRules.ShortenRecharge).
    private static void ShortenRecharge(SkillCooldown cooldown, long lengthMs) {
        if (cooldown.RechargeMs > 0 && cooldown.Charges > 0) {
            (cooldown.EndTick, cooldown.RechargeMs) = SkillCastRules.ShortenRecharge(cooldown.EndTick, cooldown.RechargeMs, lengthMs);
        }
    }

    // Brings the recharge uses of the kept cooldowns up to this tick.
    private void SettleRecharges(long tick) {
        foreach (SkillCooldown cooldown in skillCooldowns.Values) {
            if (cooldown.RechargeMs > 0) {
                (cooldown.EndTick, cooldown.Charges) = SkillCastRules.SettleRecharge(cooldown.EndTick, cooldown.Charges, cooldown.RechargeMs, tick);
            }
        }
    }

    // The cooldown, the skill's own or one of its cooldown group, that refuses a use at this tick; null when none.
    public SkillCooldown? BlockingCooldown(SkillMetadata skill, long tick) {
        lock (skillCooldowns) {
            return SkillCastRules.BlockingCooldown(skillCooldowns.Values, skill.Id, skill.State.CooldownGroupId, tick);
        }
    }

    // Why a cast comes too early, null when it does not (SkillCastRules.TimingRefusal): before the motion of the
    // last accepted cast lets the next one in, or (cooldown: a job skill) before the cooldown of the last accepted
    // cast of it or of its cooldown group ends, at the length the client started (SkillCastRules.CooldownMs: the
    // group reductions and cooldown invoke effects of buffs and the caster's cooldown reduction). A skill with
    // recharge uses has its own check (RechargeShortfall). A cast that only arrives early draws once from the
    // session's lag budget, for the longer of the two.
    // clockTurnedFast: this cast's tick is the first of a fast time of the client's clock (to be logged).
    public string? CastTimingRefusal(SkillMetadata skill, bool cooldown, int castTick, long tick, out bool clockTurnedFast) {
        lock (skillCooldowns) {
            clockTurnedFast = CastClock.Add(castTick, tick);
            bool ticksCount = CastClock.Holds(castTick, tick, SkillCastRules.HeldUpMs);
            long attackSpeed = AttackSpeedAt(SentTick(castTick, tick));
            long motionMs = lastMotion is { } last
                ? SkillCastRules.MotionShortfall(last, skill.Id, skill.Property.ImmediateActive, attackSpeed, castTick, tick, ticksCount) : 0;
            long cooldownMs = cooldown && skill.State.RechargeMaxCount <= 0
                ? SkillCastRules.CooldownShortfall(lastCasts.Values, skill.Id, skill.State.CooldownGroupId, castTick, tick, attackSpeed, ticksCount) : 0;
            long rechargeMs = RechargeShortfall(skill, castTick, tick);
            cooldownMs = Math.Max(cooldownMs, rechargeMs);
            string? reason = SkillCastRules.TimingRefusal(Math.Max(motionMs, cooldownMs), CastClock.IsFast(tick), Lag, tick);
            return reason == null ? null : $"{(cooldownMs < motionMs ? "motion" : rechargeMs >= cooldownMs && rechargeMs > 0 ? "recharge" : "cooldown")}: {reason}";
        }
    }

    // The time a recharge skill's cast comes too early by: with no use left, or within the skill's gap after its
    // last use (SkillCastRules.RechargeEmptyShortfall, RechargeGapShortfall). Not checked for a skill that uses an
    // item (its cooldown is checked on its own) or one that counts its uses on a skill the metadata does not name (older
    // metadata, UncountedRecharge).
    private long RechargeShortfall(SkillMetadata skill, int castTick, long tick) {
        if (UncountedRecharge(skill)) {
            return 0;
        }
        int recordId = SkillCastRules.RechargeId(skill);
        if (!skillCooldowns.TryGetValue(recordId, out SkillCooldown? cooldown) || cooldown.RechargeMs <= 0) {
            return 0;
        }
        long sentTick = SentTick(castTick, tick);
        ShortenRecharge(cooldown, RechargeRecord(skill, CooldownMs(skill, sentTick), sentTick).StepMs);
        (long endTick, int usesOut) = SkillCastRules.SettleRecharge(cooldown.EndTick, cooldown.Charges, cooldown.RechargeMs, tick);
        if (usesOut <= 0) {
            return 0;
        }
        bool ticksCount = CastClock.Holds(castTick, tick, SkillCastRules.HeldUpMs);
        long gapMs = rechargeUses != null && rechargeUses.TryGetValue(recordId, out (int CastTick, long ServerTick, int? CountedTick) use)
            ? SkillCastRules.RechargeGapShortfall(skill.Data.Condition.RechargeGap, castTick, use.CastTick, tick, use.ServerTick, ticksCount, use.CountedTick) : 0;
        return Math.Max(gapMs, SkillCastRules.RechargeEmptyShortfall(usesOut, skill.State.RechargeMaxCount, endTick, tick));
    }

    private static bool UncountedRecharge(SkillMetadata skill) =>
        skill.State.RechargeMaxCount <= 0 || skill.State is { RechargeShared: true, RechargeOriginId: 0 } || skill.Data.Consume.UseItem;

    // Keeps the last use of a recharge record for its gap; the caller holds the lock.
    private void SaveRechargeUse(SkillMetadata skill, int castTick, long tick, int? countedTick) =>
        (rechargeUses ??= [])[SkillCastRules.RechargeId(skill)] = (castTick, tick, countedTick);

    // Why a held repeat's tick sync comes before the client would send it, null when it does not. At a loop end the
    // client sends the repeat (CSkillRecord::SendSkill) only when the skill's cooldown, its own or its group's, has
    // run out or a recharge use is ready (StateSkill, stateskill.cpp:917-927: CanUseRechargeSkill, FUN_141765fe0);
    // else it holds the loop until one is. A skill that continues while held (its cooldown is the loop's time left
    // then, FUN_1417f16f0) or a charging skill (basic/combo chargingSkill) repeats with no such wait: not checked.
    // The cooldown is the cast's (the repeat restarts none), checked for a job skill as at a cast
    // (CastTimingRefusal). intervalEarlyMs: the time the sync comes before the motion's loop ends (SkillHitBudget.
    // SyncEarlyBy). A sync that only arrives early draws once from the session's lag budget, for the longest of the
    // three, as a cast does; the caller then takes it with no second draw (SkillHitBudget.Sync earlyDrawn). A fast
    // client clock refuses only a cooldown or recharge shortfall, as before (the loop's own time never asked it).
    public string? SyncTimingRefusal(SkillMetadata skill, bool jobSkill, int syncTick, long tick, long intervalEarlyMs) {
        bool waits = SkillCastRules.SyncWaitsForCooldown(skill.Property.ContinueSkill, skill.State.ChargingSkill);
        lock (skillCooldowns) {
            long cooldownMs = waits && jobSkill && skill.State.RechargeMaxCount <= 0
                ? SkillCastRules.CooldownShortfall(lastCasts.Values, skill.Id, skill.State.CooldownGroupId, syncTick, tick, AttackSpeed, CastClock.Holds(syncTick, tick, SkillCastRules.HeldUpMs)) : 0;
            long rechargeMs = waits ? RechargeShortfall(skill, syncTick, tick) : 0;
            long timingMs = Math.Max(cooldownMs, rechargeMs);
            string? reason = SkillCastRules.TimingRefusal(Math.Max(timingMs, intervalEarlyMs), timingMs > 0 && CastClock.IsFast(tick), Lag, tick);
            return reason == null ? null
                : $"{(intervalEarlyMs > timingMs ? "interval" : rechargeMs >= cooldownMs ? "recharge" : "cooldown")}: {reason}";
        }
    }

    // A held repeat of a recharge skill takes one of its uses, as a cast does (CSkillSystem::OnRechargeSkillUsed: the
    // uses out go up by one and the gap starts again); no other cooldown starts again. A skill that continues while
    // held or a charging skill takes one too: the client sends its repeat with no wait and takes the use at every
    // loop end (stateskill.cpp:917-927, the else branch), so it is counted, never refused (SyncTimingRefusal). Not for
    // a skill whose uses are not counted (UncountedRecharge).
    public void TakeSyncRechargeUse(SkillMetadata skill, int syncTick, long tick) {
        if (UncountedRecharge(skill)) {
            return;
        }
        SaveSkillCooldown(skill, tick);
        lock (skillCooldowns) {
            SaveRechargeUse(skill, syncTick, tick, null);
        }
    }

    public void SaveCastTime(SkillMetadata skill, SkillMetadataMotionProperty motion, int castTick, long tick) {
        lock (skillCooldowns) {
            // A cooldown under 1 s is not reduced (SkillCastRules.RequiredGap); one that a reduction brings under 1 s
            // is not checked. The check holds the cast to the length the client starts (CooldownMs), by the
            // same shares of the caster's rate (CEquipment::GetAbilityTotal: items, buffs, set items, SAHotTime events).
            long fullMs = (long) (skill.Data.Condition.CooldownTime * TimeSpan.FromSeconds(1).TotalMilliseconds);
            long cooldownMs = fullMs < 1000 ? fullMs : CooldownMs(skill, SentTick(castTick, tick));
            if (fullMs >= 1000 && cooldownMs < 1000) {
                cooldownMs = 0;
            }
            // The client starts a cooldown that is not shown at the motion's speed and reduces it by nothing
            // (SkillCastRules.RequiredGap), so nothing lengthens it either.
            bool shown = skill.Data.Condition.CooldownShownInUi;
            if (!shown) {
                cooldownMs = Math.Min(cooldownMs, fullMs);
            }
            long attackSpeed = AttackSpeedAt(SentTick(castTick, tick));
            long gapMs = skill.State.RechargeMaxCount > 0 ? SkillCastRules.RechargeGapMs(skill.Data.Condition.RechargeGap) : 0;
            int countedTick = SkillCastRules.CountedTick(castTick, CastClock.Late(), SkillCastRules.WaitedFor(lastCasts.Values, skill.Id, skill.State.CooldownGroupId)
                .Select(last => (last.CountedTick ?? last.CastTick, skill.State.RechargeMaxCount > 0 ? gapMs : last.RequiredMs(attackSpeed))));
            lastCasts[skill.Id] = new SkillCastRules.LastCast(skill.Id, skill.State.CooldownGroupId, cooldownMs, tick, castTick, attackSpeed, motion.SequenceSpeed, motion.MoveType, shown,
                countedTick);
            if (skill.State.RechargeMaxCount > 0) {
                SaveRechargeUse(skill, castTick, tick, countedTick);
            }
        }
    }

    // Tells the client the cooldown of a cast that came just after the server ended the skill's last one or gave it uses
    // back: a cast sent before that answer arrived has its cooldown in the client ended by it, while it runs here, and the
    // client's next cast would be refused. The end is given by the cast's own tick, so a client that started it after
    // the answer sees no change. Not for a cooldown under 1 s.
    public void ResendCooldownAfterReset(int skillId, int castTick, long tick) {
        SkillCooldown sent;
        lock (skillCooldowns) {
            if (resetTicks == null) {
                return;
            }
            int recordId = CooldownIdOf(skillId);
            if (!resetTicks.TryGetValue(recordId, out long resetTick) || !SkillCastRules.ChangedWithinSlack(resetTick, SentTick(castTick, tick))) {
                return;
            }
            if (!skillCooldowns.TryGetValue(recordId, out SkillCooldown? cooldown) || !lastCasts.TryGetValue(skillId, out SkillCastRules.LastCast last)
                || cooldown.RechargeMs <= 0 && last.CooldownMs < 1000) {
                return;
            }
            long leftMs = cooldown.RechargeMs > 0 ? cooldown.EndTick - tick : last.RequiredMs(last.AttackSpeed) + SkillCastRules.JobCooldownSlackMs;
            sent = new SkillCooldown(recordId, cooldown.Level) {
                GroupId = cooldown.GroupId,
                EndTick = castTick + leftMs,
                Charges = cooldown.Charges,
            };
        }
        session.Send(SkillPacket.Cooldown(sent));
    }

    // When a cast that arrives now was sent, by the server's clock: earlier than now only by the time the line held it
    // up, HeldUpMs at most (ClockRate.HeldUp). A cooldown cut or an attack speed the player lost since then, or shortly
    // before it, was still the client's.
    private long SentTick(int castTick, long tick) => tick - CastClock.HeldUp(castTick, tick, SkillCastRules.HeldUpMs);

    // The attack speed the client plays a motion at: every time of a cast is counted with it.
    private long AttackSpeedAt(long tick) =>
        SkillCastRules.MotionAttackSpeed(ClientVersion.IsGms2, session.Player.Stats.RecentAttackSpeed(tick), session.Field?.Metadata.Property.Type);

    private long AttackSpeed => AttackSpeedAt(session.Field?.FieldTick ?? Environment.TickCount64);

    // Keeps an accepted cast's motion for the next cast. A cast whose motion has no sequence on the player's rig
    // leaves the last kept motion as it is.
    public void SaveCastMotion(SkillMetadataMotionProperty motion, int skillId, int castTick, long tick) {
        AnimationSequenceMetadata? sequence = null;
        session.Player.Animation.RigMetadata?.Sequences.TryGetValue(motion.SequenceName, out sequence);
        if (sequence == null || SkillCastRules.MotionKeys(sequence.Keys) is not { } keys) {
            return;
        }
        long attackSpeed = AttackSpeedAt(SentTick(castTick, tick));
        int countedTick = SkillCastRules.CountedTick(castTick, CastClock.Late(),
            lastMotion is { } last ? [(last.CountedTick ?? last.CastTick, SkillCastRules.MotionRequiredMs(last, skillId, attackSpeed))] : []);
        lastMotion = new SkillCastRules.LastMotion(skillId, keys.Next, keys.Self, motion.SequenceSpeed, attackSpeed, tick, castTick, motion.MoveType, countedTick);
    }

    // A cancelled cast's motion ends there: the next cast is not measured against it.
    public void ClearCastMotion(int skillId) {
        if (lastMotion?.SkillId == skillId) {
            lastMotion = null;
        }
    }

    // How long the motion plays on the player's rig at the player's attack speed, 0 when the rig lacks its sequence.
    public long MotionMs(SkillMetadataMotionProperty motion) {
        AnimationSequenceMetadata? sequence = null;
        session.Player.Animation.RigMetadata?.Sequences.TryGetValue(motion.SequenceName, out sequence);
        return sequence == null ? 0 : (long) (sequence.Time * 1000 / SkillCastRules.MotionSpeed(motion.SequenceSpeed, AttackSpeed, motion.MoveType));
    }

    // The shortest time between two iterations of a held skill with this motion (SkillHitRules.HeldInterval);
    // 0 when the motion's sequence has no loop on the player's rig. The highest attack speed seen during the cast
    // counts: the client may keep the loop's speed when a buff ends.
    public long HeldInterval(SkillMetadataMotionProperty motion, long castUid) {
        heldAttackSpeed = castUid == heldCastUid ? Math.Max(heldAttackSpeed, AttackSpeed) : AttackSpeed;
        heldCastUid = castUid;
        AnimationSequenceMetadata? sequence = null;
        session.Player.Animation.RigMetadata?.Sequences.TryGetValue(motion.SequenceName, out sequence);
        if (sequence == null) {
            return 0;
        }
        float? start = SkillCastRules.KeyTime(sequence.Keys, "loopstart");
        float? end = SkillCastRules.KeyTime(sequence.Keys, "loopend");
        if (start == null || end == null) {
            return 0;
        }
        return SkillHitRules.HeldInterval(end.Value - start.Value, SkillCastRules.MotionSpeed(motion.SequenceSpeed, heldAttackSpeed, motion.MoveType));
    }

    // Whether the motion's loop is not known from the player's rig, so a tick sync is taken (SkillCastRules.SyncLoops):
    // the rig lacks the sequence, or has a prefixed one of it that loops. The client plays the name its actor
    // resolves (CAnimationManager::ResolveAnimationName, animationmanager.cpp:209-230): a prefix of the actor (a
    // transform or a variant) put before the name when the model has that sequence, which the server cannot tell.
    // Kept per sequence name: the rig does not change during the session.
    public bool LoopUnknown(SkillMetadataMotionProperty motion) {
        IReadOnlyDictionary<string, AnimationSequenceMetadata>? sequences = session.Player.Animation.RigMetadata?.Sequences;
        if (sequences == null || !sequences.ContainsKey(motion.SequenceName)) {
            return true;
        }
        ConcurrentDictionary<string, bool> cache = loopUnknown ?? Interlocked.CompareExchange(ref loopUnknown, new ConcurrentDictionary<string, bool>(), null) ?? loopUnknown!;
        return cache.GetOrAdd(motion.SequenceName, name => sequences.Any(entry => entry.Key.Length > name.Length
            && entry.Key.EndsWith(name, StringComparison.OrdinalIgnoreCase)
            && SkillCastRules.KeyTime(entry.Value.Keys, "loopstart") != null && SkillCastRules.KeyTime(entry.Value.Keys, "loopend") != null));
    }
    private ConcurrentDictionary<string, bool>? loopUnknown;

    // The skill's cooldown record, or the one its recharge uses are counted on.
    public SkillCooldown? GetSkillCooldown(int skillId) {
        lock (skillCooldowns) {
            return skillCooldowns.TryGetValue(skillId, out SkillCooldown? cooldown) || skillCooldowns.TryGetValue(CooldownIdOf(skillId), out cooldown) ? cooldown : null;
        }
    }

    // Gives the skill count recharge uses back (an effect's <RemoveRechargingCount>, SkillCastRules.GiveBackRecharge)
    // and tells the client (min 0: chosen here, no data gives another). The record is the one casts of
    // the skill are counted on; the client takes the skill's recharge origin itself. None out drops the record, as the client ends the
    // cooldown.
    public void GiveBackRecharge(int skillId, int count) {
        lock (skillCooldowns) {
            int recordId = CooldownIdOf(skillId);
            (resetTicks ??= [])[recordId] = Environment.TickCount64;
            if (skillCooldowns.TryGetValue(recordId, out SkillCooldown? cooldown) && cooldown.RechargeMs > 0) {
                (cooldown.EndTick, cooldown.Charges) = SkillCastRules.GiveBackRecharge(cooldown.EndTick, cooldown.Charges, cooldown.RechargeMs,
                    Environment.TickCount64, count);
                if (cooldown.Charges <= 0) {
                    skillCooldowns.Remove(recordId);
                }
            }
        }
        session.Send(SkillPacket.RechargeUses(skillId, 0, count));
    }

    // Ends every skill cooldown and recharge record at once (the GM command resetcooldown) and tells the client with
    // SkillResetCooldown 0x43, which has no body: CSceneStateGame::OnSkillResetCooldown (@0x14172f1c0) ends every
    // cooldown of the skill system and drops its recharge uses (CSkillSystem::FUN_141765de0). The last casts go too,
    // so the next cast of any skill is not checked against them. The town cooldowns a PvP zone holds stay held.
    public int ResetSkillCooldowns() {
        int count;
        lock (skillCooldowns) {
            count = skillCooldowns.Count;
            foreach (int skillId in skillCooldowns.Keys) {
                (resetTicks ??= [])[skillId] = Environment.TickCount64;
            }
            skillCooldowns.Clear();
            lastCasts.Clear();
            rechargeUses?.Clear();
        }
        session.Send(SkillPacket.ResetCooldown());
        return count;
    }

    // The cooldown of a skill that counts its recharge uses on another one is that one's.
    public void SetSkillCooldown(int skillId, short level = 1, int endTick = 0) {
        lock (skillCooldowns) {
            int recordId = CooldownIdOf(skillId, level);
            // The client keeps a cooldown under its group and its skill (the first 8 bytes sent, CSceneStateGame::
            // OnSkillCooldown): with another group it ends nothing.
            int groupId = skillCooldowns.TryGetValue(recordId, out SkillCooldown? held) && held.GroupId != 0 ? held.GroupId : CooldownGroupOf(recordId, level) ?? 0;
            var cooldown = new SkillCooldown(recordId, level) {
                EndTick = endTick,
                GroupId = groupId,
            };
            skillCooldowns[recordId] = cooldown;
            (resetTicks ??= [])[recordId] = Environment.TickCount64;
            // A reset cooldown lets the next cast come at once.
            lastCasts.Remove(skillId);
            lastCasts.Remove(recordId);
            rechargeUses?.Remove(recordId);

            session.Send(SkillPacket.Cooldown(cooldown));
        }
    }

    public void LoadSkillCooldowns() {
        lock (skillCooldowns) {
            SettleRecharges(Environment.TickCount64);
            if (session.Field is { } field) {
                // Entering a PvP zone ends the cooldowns of the skills that clear there (SkillCastRules.PvpZoneClears);
                // the town ones come back on the way out (PvpCooldownHold).
                List<int> cleared = SkillCastRules.PvpZoneClears(field.Metadata.Property.Type, skillCooldowns.Keys,
                    id => field.SkillMetadata.TryGet(id, skillCooldowns[id].Level, out SkillMetadata? skill) && skill.State.ClearCooldownOnPvpZone);
                PvpHold.EnterMap(field.Metadata.Property.Type == MapType.Pvp, skillCooldowns, cleared, Environment.TickCount64);
                pvpCastHold.EnterMap(field.Metadata.Property.Type == MapType.Pvp, lastCasts, cleared, Environment.TickCount64);
                foreach (int skillId in cleared) {
                    SetSkillCooldown(skillId, skillCooldowns[skillId].Level);
                }
            }
            foreach ((int skillId, SkillCooldown cooldown) in skillCooldowns) {
                if (Environment.TickCount64 > cooldown.EndTick) {
                    skillCooldowns.Remove(skillId);
                }
            }
            if (skillCooldowns.Count > 0) {
                session.Send(SkillPacket.Cooldown(skillCooldowns.Values.ToArray()));
            }
        }
    }

    public IList<SkillCooldown> GetCurrentSkillCooldowns() {
        lock (skillCooldowns) {
            IList<SkillCooldown> cooldowns = new List<SkillCooldown>();
            SettleRecharges(Environment.TickCount64);
            foreach ((int skillId, SkillCooldown cooldown) in skillCooldowns) {
                if (Environment.TickCount64 > cooldown.EndTick) {
                    continue;
                }
                cooldowns.Add(cooldown);
            }
            return cooldowns;
        }
    }
    #endregion

    #region PremiumClub
    // The VIP end time after adding hours: from now when the VIP time has ended, else from its end.
    public static long PremiumTimeAfter(long premiumTime, long hours, DateTime now) =>
        premiumTime < now.ToEpochSeconds()
            ? now.AddHours(hours).ToEpochSeconds()
            : Math.Min(premiumTime.FromEpochSeconds().AddHours(hours).ToEpochSeconds(), long.MaxValue);

    public void UpdatePremiumTime(long hours) {
        bool started = !IsPremiumClubActive();
        session.Player.Value.Account.PremiumTime = PremiumTimeAfter(session.Player.Value.Account.PremiumTime, hours, DateTime.Now);
        PremiumTimeChanged(started);
    }

    // What follows a new account VIP time (already set): the notice, the VIP packet and the copies of the time.
    // started: the VIP time had ended before.
    public void PremiumTimeChanged(bool started) {
        if (started) {
            session.Dungeon.UpdateDungeonEnterLimit();
            session.Send(NoticePacket.Notice(NoticePacket.Flags.Message | NoticePacket.Flags.Alert, StringCode.s_vip_coupon_new_msg));
        } else {
            session.Send(NoticePacket.Notice(NoticePacket.Flags.Message | NoticePacket.Flags.Alert, StringCode.s_vip_coupon_extend_msg));
        }

        session.Send(PremiumCubPacket.Activate(session.Player.ObjectId, session.Player.Value.Account.PremiumTime));
        session.Player.Value.Character.PremiumTime = session.Player.Value.Account.PremiumTime;
        session.PlayerInfo.SendUpdateAsync(new PlayerUpdateRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            PremiumTime = session.Player.Value.Account.PremiumTime,
            Async = false,
        });
    }

    public void RefreshPremiumClubBuffs() {
        if (session.Player.Value.Account.PremiumTime > DateTime.Now.ToEpochSeconds() && session.Field is not null) {
            foreach ((int buffId, PremiumClubTable.Buff buff) in session.TableMetadata.PremiumClubTable.Buffs) {
                session.Player.Buffs.AddBuff(session.Player, session.Player, buff.Id, buff.Level, session.Field.FieldTick);
            }
        }
    }

    public bool IsPremiumClubActive() => session.Player.Value.Account.PremiumTime > DateTime.Now.ToEpochSeconds();
    #endregion

    #region ChatStickers
    public void LoadChatStickers() {
        List<ChatSticker> stickers = [];
        foreach (KeyValuePair<int, long> set in session.Player.Value.Unlock.StickerSets) {
            stickers.Add(new(set.Key, set.Value));
        }
        session.Send(ChatStickerPacket.Load(favoriteStickers.ToList(), stickers));
    }

    public bool TryFavoriteChatSticker(int stickerId) {
        if (favoriteStickers.Contains(stickerId)) {
            return false;
        }

        favoriteStickers.Add(stickerId);
        return true;
    }

    // Takes out every favourite the test picks; returns the ones taken out.
    public List<int> RemoveFavoriteChatStickers(Func<int, bool> match) {
        List<int> removed = favoriteStickers.Where(match).ToList();
        foreach (int stickerId in removed) {
            favoriteStickers.Remove(stickerId);
        }
        return removed;
    }

    public bool TryUnfavoriteChatSticker(int stickerId) {
        if (!favoriteStickers.Contains(stickerId)) {
            return false;
        }

        favoriteStickers.Remove(stickerId);
        return true;
    }
    #endregion

    public void LoadStatAttributes() {
        session.Send(AttributePointPacket.Sources(statAttributes));
        session.Send(AttributePointPacket.Allocation(statAttributes));
    }

    public int StatPoints(AttributePointSource source) => statAttributes.Sources[source];

    // Counts the prestige stat points again (a prestige or character level up); sends the sources when they change.
    public void RecountPrestigeStatPoints() {
        int points = RefreshPrestigeAttributePoints();
        if (statAttributes.Sources[AttributePointSource.Prestige] == points) {
            return;
        }
        statAttributes.Sources[AttributePointSource.Prestige] = points;
        session.Send(AttributePointPacket.Sources(statAttributes));
    }

    // send false: the points of a save not yet committed, sent by a later AddStatPoint (an amount of 0 sends only).
    public void AddStatPoint(AttributePointSource source, int amount, bool send = true) {
        statAttributes.Sources[source] += amount;
        if (send) {
            session.Send(AttributePointPacket.Sources(statAttributes));
        }
    }

    public void LoadSkillPoints() {
        session.Send(SkillPointPacket.Sources(skillPoints));
    }

    // The extra skill points of each rank (0 base, 1 awakening) summed over their sources, as the client adds them
    // to the points from the level (SceneStateGame OnSkillPoint).
    public int[] ExtraSkillPoints() {
        var result = new int[SkillPoint.RANKS];
        foreach (SkillPoint.PointRank point in skillPoints.Points.Values) {
            foreach ((short rank, int amount) in point.Ranks) {
                if (rank >= 0 && rank < result.Length) {
                    result[rank] += amount;
                }
            }
        }
        return result;
    }

    public void AddSkillPoint(SkillPointSource source, int amount, short rank = 0, bool send = true) {
        skillPoints[source][rank] += amount;
        if (send) {
            session.Send(SkillPointPacket.Sources(skillPoints));
        }
    }

    public IList<long> GetFavoriteDesigners() {
        return favoriteDesigners;
    }

    public void AddFavoriteDesigner(long designer) {
        favoriteDesigners.Add(designer);
    }

    public void RemoveFavoriteDesigner(long designer) {
        favoriteDesigners.Remove(designer);
    }

    public void LoadRevival() {
        (long, int) before = (DeathPenaltyEndTick, DeathCount);
        if (RevivalRules.PenaltyLapsed(session.Player.Field.FieldTick, DeathPenaltyEndTick, DeathCount)) {
            DeathPenaltyEndTick = 0;
            DeathCount = 0;
        }
        session.Send(RevivalPacket.RevivalCount(InstantReviveCount));
        SendPenalty(before);
    }

    // The penalty as it stands to the player, and a changed one to the others of the field: their clients keep the count
    // and the end of every character they show (CSceneStateGame::OnRevivalConfirm finds any of them by its id,
    // scenestategame.cpp:7356; FieldAddUser brings both when it appears, pc.cpp:2644) and read the count
    // for the tombstone's bar and the pet's revive (PC::IsRevivalBlocked, pc.cpp:2009).
    private void SendPenalty((long EndTick, int Count) before) {
        ByteWriter packet = RevivalPacket.UpdatePenalty(session.Player.ObjectId, (int) DeathPenaltyEndTick, DeathCount);
        session.Send(packet);
        if (before != (DeathPenaltyEndTick, DeathCount)) {
            session.Field?.Broadcast(packet, session);
        }
    }

    /// <summary>
    /// Updates the death penalty for the player
    /// </summary>
    /// <param name="endTick">The tick when the penalty ends, or 0 to reset</param>
    public void UpdateDeathPenalty(long endTick) {
        // No penalty for low level players; the clear of a level up is sent at every level, as KMS2 sends it.
        if (endTick != 0 && session.Player.Value.Character.Level < Constants.UserRevivalPaneltyMinLevel) {
            return;
        }

        (long, int) before = (DeathPenaltyEndTick, DeathCount);
        // Reset penalty if endTick is 0
        if (endTick == 0) {
            DeathCount = 0;
            DeathPenaltyEndTick = 0;
        }
        // Otherwise update penalty
        else {
            // Reset count if previous penalty expired
            if (session.Field?.FieldTick > DeathPenaltyEndTick) {
                DeathCount = 0;
            }
            DeathCount++;
            DeathPenaltyEndTick = endTick;
        }

        SendPenalty(before);
    }

    /// <summary>
    /// Sends RevivalConfirm for a revive. The original server sends it at every revive: on a field with the death penalty it carries
    /// the new penalty, elsewhere (and below the penalty level) the penalty as it stands, 0 and 0 when there is none.
    /// </summary>
    /// <param name="penaltyEndTick">The new penalty end on a field with the death penalty, else 0</param>
    public void ConfirmRevival(long penaltyEndTick) {
        if (penaltyEndTick != 0 && session.Player.Value.Character.Level >= Constants.UserRevivalPaneltyMinLevel) {
            UpdateDeathPenalty(penaltyEndTick);
            return;
        }
        (long, int) before = (DeathPenaltyEndTick, DeathCount);
        if (RevivalRules.PenaltyLapsed(session.Field?.FieldTick ?? 0, DeathPenaltyEndTick, DeathCount)) {
            DeathPenaltyEndTick = 0;
            DeathCount = 0;
        }
        SendPenalty(before);
    }

    public void SetDeathPenalty(DeathInfo deathInfo, long currentTick) {
        DeathPenaltyEndTick = currentTick + deathInfo.MsRemaining;
        DeathCount = (short) deathInfo.Count;
    }

    public void AddInstantReviveCount(int count = 1) {
        if (count < 0) {
            InstantReviveCount = 0;
        } else {
            InstantReviveCount += count;
        }

        session.Send(RevivalPacket.RevivalCount(InstantReviveCount));
    }

    #region KeyBind
    public int KeyBindCount => keyBinds.Count;

    public bool HasKeyBind(int keyCode) {
        return keyBinds.ContainsKey(keyCode);
    }

    public void SetKeyBind(in KeyBind keyBind) {
        keyBinds[keyBind.KeyCode] = keyBind;
    }
    #endregion

    #region HotBar
    public void SetActiveHotBar(short hotBarId) {
        if (hotBarId < 0 || hotBarId >= hotBars.Count) {
            return;
        }

        activeHotBar = hotBarId;
    }

    public bool TryGetHotBar(short hotBarId, [NotNullWhen(true)] out HotBar? hotBar) {
        if (hotBarId < 0 || hotBarId >= hotBars.Count) {
            hotBar = null;
            return false;
        }

        hotBar = hotBars[hotBarId];
        return true;
    }
    #endregion

    #region Macros
    public void UpdateMacros(List<SkillMacro> updated) {
        skillMacros = updated;
    }
    #endregion

    #region Wardrobe
    public bool AddWardrobe(string name) {
        if (wardrobes.Count >= Constant.MaxClosetMaxCount) {
            return false;
        }
        if (name.Length > Constant.MaxClosetTabNameLength) {
            return false;
        }

        wardrobes.Add(new Wardrobe(0, name));
        return true;
    }

    public bool TryGetWardrobe(int index, [NotNullWhen(true)] out Wardrobe? wardrobe) {
        if (index < 0 || index >= wardrobes.Count) {
            wardrobe = null;
            return false;
        }

        wardrobe = wardrobes[index];
        return true;
    }
    #endregion

    #region StatPoints
    public void AllocateStatPoint(BasicAttribute type, int amount) {
        if (amount <= 0) {
            return;
        }

        // Invalid stat type.
        if (StatAttributes.PointAllocation.StatLimit(type, statLimits) <= 0) {
            return;
        }

        // No points remaining.
        if (statAttributes.UsedPoints >= statAttributes.TotalPoints) {
            return;
        }

        amount = Math.Min(amount, statAttributes.TotalPoints - statAttributes.UsedPoints);

        // Reached limit for allocation.
        if (session.Config.statAttributes.Allocation[type] + amount > StatAttributes.PointAllocation.StatLimit(type, statLimits)) {
            session.Send(NoticePacket.Message("s_char_info_limit_stat_point"));
            return;
        }

        session.Config.statAttributes.Allocation[type] += amount;
        // KMS2 sends the allocation, then the whole stat block: the spent point also moves the attack and resistance.
        session.Send(AttributePointPacket.Allocation(session.Config.statAttributes));
        session.Stats.Refresh();
    }

    // The epic quest restart (EpicRestart) takes back the points of the chapter book entries it opens again (those
    // whose end quest it removed: QuestManager.CompleteChapter pays them again when that quest is completed again);
    // a chapter whose end quest is kept stays done and keeps its points. Chosen here: spent stat points beyond what
    // is left are all given back, as the client's reset does, without its notice.
    // Changes memory only, for a store that writes the settings (Save): PutBack undoes it when that store is refused,
    // Notify tells the client once it is stored.
    public (Action PutBack, Action Notify) TakeChapterPoints(IEnumerable<ChapterBookTable.Entry> entries) {
        var ranks = new Dictionary<short, int>();
        int statPoints = 0;
        SkillPoint.PointRank chapter = skillPoints[SkillPointSource.Chapter];
        foreach (ChapterBookTable.Entry entry in entries) {
            foreach (ChapterBookTable.Entry.SkillPoint point in entry.SkillPoints) {
                int held = chapter.Ranks.TryGetValue(point.Rank, out int points) ? points : 0;
                int taken = Math.Min(held, point.Amount);
                chapter[point.Rank] = held - taken;
                ranks[point.Rank] = ranks.GetValueOrDefault(point.Rank) + taken;
            }
            int stat = Math.Min(statAttributes.Sources[AttributePointSource.Quest], entry.StatPoints);
            statAttributes.Sources[AttributePointSource.Quest] -= stat;
            statPoints += stat;
        }

        var spent = new Dictionary<BasicAttribute, int>();
        if (statAttributes.UsedPoints > statAttributes.TotalPoints) {
            foreach (BasicAttribute type in statAttributes.Allocation.Attributes) {
                spent[type] = statAttributes.Allocation[type];
                statAttributes.Allocation[type] = 0;
            }
        }

        return (() => {
            foreach ((short rank, int taken) in ranks) {
                chapter[rank] += taken;
            }
            statAttributes.Sources[AttributePointSource.Quest] += statPoints;
            foreach ((BasicAttribute type, int points) in spent) {
                statAttributes.Allocation[type] = points;
            }
        }, () => {
            session.Send(SkillPointPacket.Sources(skillPoints));
            session.Send(AttributePointPacket.Sources(statAttributes));
            if (spent.Count > 0) {
                session.Send(AttributePointPacket.Allocation(statAttributes));
                session.Stats.Refresh();
            }
        });
    }

    public void ResetStatPoints() {
        // The client sends a reset only with points spent (CStatPointManager::RequestReset).
        if (statAttributes.UsedPoints == 0) {
            return;
        }

        foreach (BasicAttribute type in session.Config.statAttributes.Allocation.Attributes) {
            session.Config.statAttributes.Allocation[type] = 0;
        }

        // KMS2 order: the allocation, the notice, then the stat block.
        session.Send(AttributePointPacket.Allocation(session.Config.statAttributes));
        session.Send(NoticePacket.Message("s_char_info_reset_stat_pointsuccess_msg"));
        session.Stats.Refresh();
    }

    // The spent points are not kept in the stats: every rebuild (StatsManager.Refresh) adds them again.
    public void AddStatAllocation(Maple2.Server.Game.Model.Stats values) {
        foreach (BasicAttribute type in statAttributes.Allocation.Attributes) {
            values.AddAllocation(type, statAttributes.Allocation[type]);
        }
    }
    #endregion

    #region Lapenshard
    public void LoadLapenshard() {
        session.Send(LapenshardPacket.Load(lapenshards));
    }

    public int TryGetLapenshard(LapenshardSlot slot) {
        return lapenshards.TryGetValue(slot, out int id) ? id : -1;
    }

    // The item ids of the worn shards.
    public int[] WornLapenshards() => lapenshards.Values.Where(id => id > 0).ToArray();

    public void SetLapenshard(LapenshardSlot slot, int id) {
        lapenshards[slot] = id;
    }

    #region CharacterAbility
    private Character AbilityCharacter => session.Player.Value.Character;

    // Bonus points have no source in the client, so none are given.
    public void LoadCharacterAbilities() {
        session.Send(CharacterAbilityPacket.Load(AbilityCharacter.Abilities, AbilityCharacter.AbilityResetTime, 0));
    }

    // CharacterAbility mode 2.
    public bool LearnCharacterAbility(int abilityId) {
        ConstantsTable constants = session.ServerTableMetadata.ConstantsTable;
        Character character = AbilityCharacter;
        bool questDone = session.Quest.TryGetQuest(constants.CharacterAbilityOpenQuestID, out Quest? quest) && quest.State == QuestState.Completed;
        if (!CharacterAbilityRules.IsOpen(session.ServerTableMetadata.FeatureTable.IsOn(CharacterAbilityRules.Feature), character.Level, questDone)) {
            return false;
        }

        int requireLevel = session.TableMetadata.CharacterAbilityTable.Entries.TryGetValue(abilityId, out CharacterAbilityTable.Entry? entry) ? entry.RequireLevel : -1;
        int free = CharacterAbilityRules.FreePoints(character.Level, constants.CharacterAbilityDefaultPoint, 0, character.Abilities.Count);
        if (!CharacterAbilityRules.CanLearn(requireLevel, character.Abilities.Contains(abilityId), character.Level, free)) {
            return false;
        }

        character.Abilities.Add(abilityId);
        session.Send(CharacterAbilityPacket.Learn(abilityId));
        RefreshCharacterAbilityBuffs();
        // Trophies 23100216-23100220: character_ability_learn, target = the ability's category.
        session.ConditionUpdate(ConditionType.character_ability_learn, targetLong: entry!.CategoryId);
        return true;
    }

    // CharacterAbility mode 3 (GM only, checked by the handler): learns every table ability, then sends the
    // load packet with the whole list. Chosen here: no trophy counts, as for a GM tool.
    public void LearnAllCharacterAbilities() {
        Character character = AbilityCharacter;
        List<int> ids = CharacterAbilityRules.LearnAllIds(session.TableMetadata.CharacterAbilityTable.Entries.Keys, character.Abilities);
        character.Abilities.AddRange(ids);
        LoadCharacterAbilities();
        RefreshCharacterAbilityBuffs();
    }

    // CharacterAbility mode 1: for CharacterAbilityResetMeso mesos, once per CharacterAbilityResetCoolTimeMinute.
    // Refused while the feature is off: the client then has no window to reset from.
    public bool ResetCharacterAbilities() {
        if (!session.ServerTableMetadata.FeatureTable.IsOn(CharacterAbilityRules.Feature)) {
            return false;
        }
        ConstantsTable constants = session.ServerTableMetadata.ConstantsTable;
        Character character = AbilityCharacter;
        long now = DateTime.Now.ToEpochSeconds();
        long wait = CharacterAbilityRules.ResetWait(character.AbilityResetTime, now, constants.CharacterAbilityResetCoolTimeMinute);
        long price = constants.CharacterAbilityResetMeso;
        // KMS2 order: the meso, the load packet with the empty list and the reset time, the trophy, then one
        // buff removal per ability. It sends no mode 1 answer (the client's reader for it is empty). The meso
        // is checked and taken in one step, and is stored with the empty list and the reset time: refused, the mesos,
        // the abilities and the time are as before.
        long mesoSends = session.Currency.MesoSends;
        if (CharacterAbilityRules.CanReset(character.Abilities.Count, wait, session.Currency.Meso, price) != CharacterAbilityRules.ResetStep.Reset
            || !session.Currency.TryTakeMeso(price, notify: false)) {
            return false;
        }
        int[] learned = character.Abilities.ToArray();
        long before = character.AbilityResetTime;
        if (!session.TrySavePurchase(db => {
                character.Abilities.Clear();
                character.AbilityResetTime = now;
                return db.SavePlayer(session.Player);
            }, undo: () => {
                character.Abilities.Clear();
                character.Abilities.AddRange(learned);
                character.AbilityResetTime = before;
                session.Currency.ReturnHeldMeso(price, mesoSends);
            })) {
            session.Send(NoticePacket.Message(StringCode.s_common_error_unknown));
            return false;
        }
        session.Currency.NotifyMeso();
        int[] effectIds = learned
            .Select(abilityId => session.TableMetadata.CharacterAbilityTable.Entries.TryGetValue(abilityId, out CharacterAbilityTable.Entry? entry) ? entry.AdditionalEffectId : 0)
            .Where(effectId => effectId > 0).ToArray();
        LoadCharacterAbilities();
        // Trophy 23100221: character_ability_reset, no target.
        session.ConditionUpdate(ConditionType.character_ability_reset);
        foreach (int effectId in effectIds) {
            session.Player.Buffs.Remove(effectId, session.Player.ObjectId);
        }
        return true;
    }

    // The cool time reset stone (ResetAbilityCoolTime): use stores the stone used with the reset time it is given to
    // set (and to put back when that is refused), and runs only while the ability window is open, the one
    // test the client makes before its confirm box (@0x140d22b50; message 0xc63 otherwise). It does not test the
    // cool time, so a stone is used with none running too. The reset time goes back to 0 ("never reset",
    // CharacterAbilityRules.ResetWait) and the load packet carries it to the window.
    public bool ResetCharacterAbilityCoolTime(Func<Action, Action, bool> use) {
        ConstantsTable constants = session.ServerTableMetadata.ConstantsTable;
        Character character = AbilityCharacter;
        bool questDone = session.Quest.TryGetQuest(constants.CharacterAbilityOpenQuestID, out Quest? quest) && quest.State == QuestState.Completed;
        if (!CharacterAbilityRules.IsOpen(session.ServerTableMetadata.FeatureTable.IsOn(CharacterAbilityRules.Feature), character.Level, questDone)) {
            return false;
        }
        long before = character.AbilityResetTime;
        if (!use(() => character.AbilityResetTime = 0, () => character.AbilityResetTime = before)) {
            return false;
        }

        LoadCharacterAbilities();
        return true;
    }

    // Gives the effects of the learned abilities that the player does not have
    // (CharacterAbilityRules.MissingEffects). Called on learn and at every field entry. With CharacterAbility
    // (id 45) off the client has no ability window (FUN_1401e0800, characterability.cpp:290), so the abilities a
    // character learned while it was on give no effect: the effects are not saved, so none is held past the next entry.
    public void RefreshCharacterAbilityBuffs() {
        if (session.Field is not { } field || !session.ServerTableMetadata.FeatureTable.IsOn(CharacterAbilityRules.Feature)) {
            return;
        }

        IReadOnlyDictionary<int, CharacterAbilityTable.Entry> entries = session.TableMetadata.CharacterAbilityTable.Entries;
        foreach ((int id, short level) in CharacterAbilityRules.MissingEffects(AbilityCharacter.Abilities,
                     abilityId => entries.TryGetValue(abilityId, out CharacterAbilityTable.Entry? entry) ? (entry.AdditionalEffectId, entry.AdditionalEffectLevel) : null,
                     (id, level) => session.Player.Buffs.HasBuff(id, level))) {
            if (field.SkillMetadata.TryGetEffect(id, level, out _)) {
                session.Player.Buffs.AddBuff(session.Player, session.Player, id, level, field.FieldTick);
            }
        }
    }
    #endregion

    // Gives the effects of the worn lapenshards that the player does not have (LapenshardRules.MissingEffects).
    // Called when a shard is put on or taken off and at every field entry.
    public void RefreshLapenshardBuffs() {
        if (session.Field is not { } field) {
            return;
        }

        foreach ((int id, short level) in LapenshardRules.MissingEffects(lapenshards.Values.ToArray(),
                     itemId => session.ItemMetadata.TryGet(itemId, out ItemMetadata? metadata) ? metadata.AdditionalEffects : null,
                     (id, level) => session.Player.Buffs.HasBuff(id, level))) {
            if (field.SkillMetadata.TryGetEffect(id, level, out _)) {
                session.Player.Buffs.AddBuff(session.Player, session.Player, id, level, field.FieldTick);
            }
        }
    }

    public bool EquipLapenshard(long itemUid, LapenshardSlot slot) {
        if (!Enum.IsDefined<LapenshardSlot>(slot)) {
            return false;
        }

        Item? lapenshard = session.Item.Inventory.Get(itemUid);
        if (lapenshard == null) {
            session.Send(NoticePacket.MessageBox(StringCode.s_item_invalid_do_not_have));
            return false;
        }
        if (!lapenshard.Type.IsLapenshard) {
            return false;
        }
        StringCode result = EquipManager.ValidateEquipItem(session, lapenshard);
        if (result != StringCode.s_empty_string) {
            session.Send(NoticePacket.MessageBox(result));
            return false;
        }

        // Cannot equip the same lapenshard twice.
        foreach (LapenshardSlot lapenshardSlot in Enum.GetValues<LapenshardSlot>()) {
            if (lapenshards.TryGetValue(lapenshardSlot, out int existing) && existing == lapenshard.Id) {
                return false;
            }
        }

        // Nor a second shard of a group already worn, but for a swap of the slot's own shard (the client's check).
        lapenshards.TryGetValue(slot, out int slotItemId);
        if (LapenshardRules.IsSameGroupWorn(lapenshard.Id, slotItemId, lapenshards.Values.Where(id => id > 0),
                id => session.TableMetadata.LapenshardUpgradeTable.Entries.TryGetValue(id, out LapenshardUpgradeTable.Entry? entry) ? entry.GroupId : 0)) {
            return false;
        }

        if (lapenshard.Type.IsRedLapenshard && slot is not (LapenshardSlot.Red1 or LapenshardSlot.Red2)) {
            return false;
        }
        if (lapenshard.Type.IsBlueLapenshard && slot is not (LapenshardSlot.Blue1 or LapenshardSlot.Blue2)) {
            return false;
        }
        if (lapenshard.Type.IsGreenLapenshard && slot is not (LapenshardSlot.Green1 or LapenshardSlot.Green2)) {
            return false;
        }

        if (!UnequipLapenshard(slot)) {
            return false;
        }
        // The config with the shard worn and the bag row without it are stored together or not at all, as for the
        // unequip: the bag's change was left to the next session save, so an equip and an unequip, then a crash or a
        // failed save, left the old bag row beside the unequip's new one (two shards after the next login).
        lapenshards[slot] = lapenshard.Id;
        // The bag lets the shard go at the commit, still under the account lock, so no session save comes between
        // the stored rows and the bag (one there wrote the shard's row back to the character while it was worn).
        bool taken = false;
        if (!session.TrySavePurchase(db => {
                Save(db);
                if (!session.Item.Inventory.SaveConsumed(db, itemUid, 1)) {
                    return false;
                }
                db.AfterCommit(() => taken = session.Item.Inventory.ConsumeStored(itemUid, 1));
                return true;
            })) {
            lapenshards.Remove(slot);
            return false;
        }
        if (!taken) {
            // Checked above on the same thread; the stored rows hold the equip, as the next login reads it.
            Serilog.Log.Logger.ForContext<ConfigManager>().Error("Lapenshard {ItemUid} stored as worn but not taken from the bag of {CharacterId}", itemUid, session.CharacterId);
        }

        session.Send(LapenshardPacket.Equip(slot, lapenshard.Id));
        RefreshLapenshardBuffs();

        return true;
    }

    public bool UnequipLapenshard(LapenshardSlot slot) {
        if (!Enum.IsDefined<LapenshardSlot>(slot)) {
            return false;
        }

        if (!lapenshards.TryGetValue(slot, out int lapenshardId)) {
            return true; // Nothing to unequip
        }

        Item? lapenshard = session.Field?.ItemDrop.CreateItem(lapenshardId, Constant.LapenshardGrade);
        if (lapenshard == null) {
            return false;
        }

        lapenshard.Transfer?.Bind(session.Player.Value.Character);
        if (!session.Item.Inventory.CanAdd(lapenshard)) {
            session.Send(ItemInventoryPacket.Error(ItemInventoryError.s_err_inventory));
            return false;
        }

        if (!lapenshards.Remove(slot, out lapenshardId)) {
            return false;
        }

        // The config without the shard and the shard's item row are stored together or not at all. The item row used
        // to be written at once (Inventory.Add) and the config only by the next session save, so a crash or a failed
        // save in between left the shard both worn and in the bag after the next login.
        lapenshard.Slot = -1;
        Item? stored = null;
        if (!session.TrySavePurchase(db => {
                Save(db);
                stored = db.CreateItem(session.CharacterId, lapenshard);
                return stored != null;
            }) || stored == null) {
            lapenshards[slot] = lapenshardId; // Revert removal
            return false;
        }
        if (!session.Item.Inventory.Add(stored)) {
            // The room was checked above; the stored row is the character's bag item, so the next login has it.
            Serilog.Log.Logger.ForContext<ConfigManager>().Error("Lapenshard {ItemId} stored but not added to the bag of {CharacterId}", lapenshardId, session.CharacterId);
        }

        session.Send(LapenshardPacket.Unequip(slot));
        // The shard's effects end with it; one that another worn shard gives too is given again.
        if (session.ItemMetadata.TryGet(lapenshardId, out ItemMetadata? unequipped)) {
            session.Player.Buffs.Remove(unequipped.AdditionalEffects.Select(effect => (effect.Id, session.Player.ObjectId)).ToArray());
        }
        RefreshLapenshardBuffs();
        return true;
    }
    #endregion

    public bool Save(GameStorage.Request db) {
        return db.SaveCharacterConfig(
            session.CharacterId, keyBinds.Values.ToList(),
            hotBars.Select(hotBar => hotBar.Slots).ToList(),
            skillMacros,
            wardrobes,
            favoriteStickers,
            favoriteDesigners,
            lapenshards,
            InstantReviveCount,
            ExplorationProgress,
            statAttributes.Allocation,
            statAttributes.Sources,
            skillPoints,
            GatheringCounts,
            GuideRecords,
            Skill.SkillBook
        );
    }
}
