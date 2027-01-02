using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Rates;
using Maple2.Server.Game.LuaFunctions;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Extensions;
using Serilog;

namespace Maple2.Server.Game.Manager;

public sealed class ExperienceManager {
    private readonly GameSession session;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    private ConstantsTable Constants => session.ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    private long Exp {
        get => session.Player.Value.Character.Exp;
        set => session.Player.Value.Character.Exp = value;
    }
    private long RestExp {
        get => session.Player.Value.Character.RestExp;
        set => session.Player.Value.Character.RestExp = value;
    }

    private short Level {
        get => session.Player.Value.Character.Level;
        set => session.Player.Value.Character.Level = value;
    }

    public int PrestigeLevel {
        get => session.Player.Value.Account.PrestigeLevel;
        set => session.Player.Value.Account.PrestigeLevel = value;
    }

    public int PrestigeLevelsGained {
        get => session.Player.Value.Account.PrestigeLevelsGained;
        set => session.Player.Value.Account.PrestigeLevelsGained = value;
    }

    public long PrestigeExp {
        get => session.Player.Value.Account.PrestigeExp;
        set => session.Player.Value.Account.PrestigeExp = value;
    }

    public long PrestigeCurrentExp {
        get => session.Player.Value.Account.PrestigeCurrentExp;
        set => session.Player.Value.Account.PrestigeCurrentExp = value;
    }

    public IList<PrestigeMission> PrestigeMissions => session.Player.Value.Account.PrestigeMissions;
    public IList<int> PrestigeRewardsClaimed => session.Player.Value.Account.PrestigeRewardsClaimed;

    private int ChainKillCount { get; set; }
    private long lastKillTick = -1;

    public ExperienceManager(GameSession session) {
        this.session = session;
        Init();
    }

    private void Init() {
        if (session.Player.Value.Account.PrestigeMissions.Count == 0) {
            foreach ((int missionId, PrestigeMissionMetadata _) in session.TableMetadata.PrestigeMissionTable.Entries) {
                session.Player.Value.Account.PrestigeMissions.Add(new PrestigeMission(missionId));
            }
        }
    }

    // The kill streak (trophy 21210014, condition killcount): each kill reports the streak's length, and the trophy
    // keeps the longest one. KillStreakRules has the rule.
    public void OnKill(int npcLevel, long tickMs) {
        ChainKillCount = KillStreakRules.Next(ChainKillCount, Level, npcLevel, lastKillTick < 0 ? long.MaxValue : tickMs - lastKillTick);
        lastKillTick = tickMs;
        session.ConditionUpdate(ConditionType.killcount, counter: ChainKillCount);
    }

    // The exp rate of a kill: the stat rate plus the kill streak's bonus (the client's calcKillCountBonusExpRate, 1%
    // from 21 kills to 15% past 100). The streak counts the kill itself: OnKill runs before the exp is given.
    public double KillExpRate(double statRate) => statRate + KillStreakRules.BonusRate(ChainKillCount);

    // A gain worked out before it is given: Exp with its rest bonus, RestExp the rest exp it uses up, and what its
    // packet and its prestige exp need. A default one gives nothing.
    public readonly record struct Gain(long Exp, long RestExp, ExpMessageCode Message, ExpType? PrestigeType, decimal PrestigeRate);

    // The gain of an amount of exp. In a room without rewards (a design lab) only exp earned outside it is paid
    // (paysInLab); every other source, the lab's kills, objects, triggers and first visit, gives none. restSpent: the
    // rest exp that gains prepared before this one use up.
    private Gain Prepare(long amount, ExpMessageCode message, bool kill, ExpType? prestigeType, decimal prestigeRate, bool paysInLab, long restSpent = 0) {
        if (amount <= 0 || (!paysInLab && session.Field?.NoRewards == true)) {
            return default;
        }
        long held = Math.Max(0, RestExp - restSpent);
        (long gain, long rest) = RestExpRules.Spend(amount, held, kill, Constants.RestExpAcquireRate);
        return new Gain(gain, held - rest, message, prestigeType, prestigeRate);
    }

    // For a completion that stores its exp with itself (GameStorage.Request.SaveProgress): the gain is worked out first,
    // added to memory when the store is committed (AddUnsent, which sends and counts nothing), taken back when it does
    // not hold (TakeBack), and told once the store is done (NotifyAdded: the packets, the levels, the prestige exp and
    // the exp condition).
    public Gain Prepare(long amount, ExpMessageCode message, ExpType? prestigeType = null, bool paysInLab = false, long restSpent = 0) =>
        Prepare(amount, message, kill: false, prestigeType, 1m, paysInLab, restSpent);

    public void AddUnsent(Gain gain) {
        RestExp = Math.Max(0, RestExp - gain.RestExp);
        Exp += gain.Exp;
    }

    public void TakeBack(Gain gain) {
        Exp = Math.Max(0, Exp - gain.Exp);
        RestExp += gain.RestExp;
    }

    // Returns the exp gained.
    public long NotifyAdded(Gain gain, int npcObjectId = 0) {
        if (gain.Exp <= 0) {
            return 0;
        }
        int level = Level;
        // KMS2 sends the exp (its total after the levels it takes) before the level up, then the prestige exp it brings.
        LevelUp(() => session.Send(ExperienceUpPacket.Add(gain.Exp, Exp, RestExp, gain.Message, npcObjectId)));
        // A gain of type none is a fixed amount: it brings no prestige exp.
        ExpType prestigeType = gain.PrestigeType ?? gain.Message.Type();
        if (prestigeType != ExpType.none) {
            AddPrestigeExp(prestigeType, gain.PrestigeRate);
        }
        // The target is the level the exp is gained at, at least (22400002: exp gained from level 50 on, target 50).
        session.ConditionUpdate(ConditionType.exp, counter: gain.Exp, targetLong: level);
        return gain.Exp;
    }

    // The levels stored exp is worth, taken when the character enters: a completion stores its exp without the level it
    // reaches (GameStorage.Request.SaveProgress), and a crash right after it leaves the exp past the next level. The
    // ExpUp of 0 sends the exp left, as before every level up.
    public void TakeStoredLevels() {
        if (Level >= Constants.characterMaxLevel || !session.TableMetadata.ExpTable.NextExp.TryGetValue(Level, out long nextExp) || Exp < nextExp) {
            return;
        }
        LevelUp(() => session.Send(ExperienceUpPacket.Add(0, Exp, RestExp, ExpMessageCode.s_msg_take_exp)));
    }

    // The home rest exp tick (RestExpRules.Tick), sent as ExpUp 1 (SetRestExp) as the client reads it
    // (CSceneStateGame::OnExpUp, scenestategame.cpp:4186). Nothing is sent when the rest exp is at its cap.
    public void TickRestExp() {
        if (!session.TableMetadata.ExpTable.NextExp.TryGetValue(Level, out long nextExp)
            || !session.TableMetadata.ExpTable.ExpBase.TryGetValue(RestExpRules.TickTableId, Level, out long expBase)) {
            return;
        }
        long rest = RestExpRules.Tick(RestExp, expBase, nextExp, Constants.RestExpMaxAcquireRate);
        if (rest == RestExp) {
            return;
        }
        RestExp = rest;
        session.Send(ExperienceUpPacket.SetRestExp(RestExp));
    }

    public long AddExp(long expGained, ExpMessageCode message = ExpMessageCode.s_msg_take_exp) => AddExp(expGained, message, kill: false);

    // Exp whose prestige is given apart (a reward contents row with an adventureExpTableID): ExpType.none brings none.
    public long AddExp(long expGained, ExpMessageCode message, ExpType prestigeType) =>
        AddExp(expGained, message, kill: false, prestigeType: prestigeType);

    // A quest's complete reward: its reason (1010 or 1053) and the prestige type of its quest type. It pays in a design
    // lab too: the quest was done outside (DesignLabRules.PaysInLab).
    public long AddQuestExp(long expGained, ExpMessageCode message, ExpType prestigeType) =>
        AddExp(expGained, message, kill: false, prestigeType: prestigeType, paysInLab: true);

    // A kill whose exp is the npc's own (customExp): the kill reason and the npc's object id, no rest exp bonus.
    public long AddCustomKillExp(long expGained, int npcObjectId, int npcClass = 1) =>
        AddExp(expGained, ExpType.monster.Message(), kill: false, npcObjectId, prestigeRate: KillPrestigeRate(npcClass));

    private decimal KillPrestigeRate(int npcClass) =>
        PrestigeRules.KillFactor(npcClass, Constants.AdventureExpFactorElite, Constants.AdventureExpFactorBoss);

    // A kill's ExpUp carries the npc's object id, as KMS2 sends it. The prestige exp is the type's row (the reason's
    // type unless one is given) times prestigeRate.
    private long AddExp(long expGained, ExpMessageCode message, bool kill, int npcObjectId = 0, ExpType? prestigeType = null,
                        decimal prestigeRate = 1m, bool paysInLab = false) {
        Gain gain = Prepare(expGained, message, kill, prestigeType, prestigeRate, paysInLab);
        AddUnsent(gain);
        return NotifyAdded(gain, npcObjectId);
    }

    // message: the reason to name instead of the exp type's own (a gather or a craft names its mastery type).
    // paysInLab: the exp was earned outside a design lab (an experience orb from a box, mail or quest), so it is paid there too.
    public long AddExp(ExpType expType, float modifier = 1f, long additionalExp = 0, ExpMessageCode? message = null,
                       bool paysInLab = false) {
        Gain gain = Prepare(expType, modifier, additionalExp, message, paysInLab);
        AddUnsent(gain);
        return NotifyAdded(gain);
    }

    // As Prepare above, for the exp of a type.
    public Gain Prepare(ExpType expType, float modifier = 1f, long additionalExp = 0, ExpMessageCode? message = null,
                        bool paysInLab = false, long restSpent = 0) {
        if (session.Field is null) return default;
        if (!session.TableMetadata.CommonExpTable.Entries.TryGetValue(expType, out CommonExpTable.Entry? entry)
            || !session.TableMetadata.ExpTable.ExpBase.TryGetValue(entry.ExpTableId, out IReadOnlyDictionary<int, long>? expBase)) {
            return default;
        }

        int level;
        switch (CommonExpRules.Level(expType)) {
            case CommonExpRules.LevelSource.Character:
                level = Level;
                break;
            case CommonExpRules.LevelSource.Field:
                level = CommonExpRules.FieldLevel(session.Field.Metadata.Drop.Level, Level);
                break;
            default:
                Log.Logger.Warning("Unhandled ExpType: {ExpType}", expType);
                return default;
        }
        if (!expBase.TryGetValue(level, out long expValue)) {
            return default;
        }

        // Fishing, arcade, performing, gathering, crafting and PvP exp are raised by their special attributes (CommonExpRules.RateAttribute).
        if (CommonExpRules.RateAttribute(expType) is { } attribute) {
            modifier = CommonExpRules.WithRate(modifier, session.Player.Stats.Values[attribute].Multiplier());
        }

        // A mini game round's prestige exp is its row times the round's exp rate, like its exp.
        decimal prestigeRate = PrestigeRules.ScalesWithExpRate(expType) ? (decimal) modifier : 1m;
        // A massive event game's exp line raises the round's exp in its own field (MassiveAbilityRules); it raises no
        // prestige exp, so it is applied after the prestige rate is taken.
        if (MassiveAbilityRules.ExpAttribute(expType, session.Field.MapId) is { } massive) {
            modifier = CommonExpRules.WithRate(modifier, session.Player.Stats.Values[massive].Multiplier());
        }
        return Prepare(CommonExpRules.Amount(expValue, modifier, entry.Factor, additionalExp), message ?? expType.Message(), kill: false,
            PrestigeRules.OwnRow(expType), prestigeRate, paysInLab || DesignLabRules.PaysInLab(expType), restSpent);
    }

    // Decorating exp for a cube the player placed in a home (ConstructExpRules); the count is stored before the exp. It is
    // the server-side feature ConstructExp (192; the client only names its error), so it is paid only while the feature
    // server table (the operator's feature.xml) has it on, and the common exp table has its construct row.
    public void AddConstructExp() {
        Character character = session.Player.Value.Character;
        bool enabled = session.ServerTableMetadata.FeatureTable.IsOn("ConstructExp")
                       && session.TableMetadata.CommonExpTable.Entries.ContainsKey(ExpType.construct);
        int paidToday = PetFusionRules.DailyCount(character.ConstructExpCount, character.ConstructExpTime, PetFusionRules.LastResetTime());
        ConstructExpRules.Step step = ConstructExpRules.Check(enabled,
            paidToday, session.ServerTableMetadata.ConstantsTable.ConstructExpMaxCount);
        if (step == ConstructExpRules.Step.None) {
            return;
        }
        character.ConstructExpCount = paidToday + 1;
        character.ConstructExpTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (step == ConstructExpRules.Step.OverTime) {
            session.Send(CubePacket.ConstructExpOverTime());
            return;
        }
        AddExp(ExpType.construct);
    }

    // The client's CExpTable::GetTypeValue at the character's level: the type's common exp curve, its base exp times its
    // factor rounded and at least 1; 0 for a type without a curve or a level past the table.
    public long TypeValue(ExpType expType) {
        if (expType == ExpType.none
            || !session.TableMetadata.CommonExpTable.Entries.TryGetValue(expType, out CommonExpTable.Entry? entry)
            || !session.TableMetadata.ExpTable.ExpBase.TryGetValue(entry.ExpTableId, out IReadOnlyDictionary<int, long>? expBase)
            || !expBase.TryGetValue(Level, out long expValue)) {
            return 0;
        }
        return QuestExpRules.CurveValue(expValue, entry.Factor);
    }

    // paysInLab: the exp was earned outside a design lab (an item's effect, an npc's trade), so it is paid there too.
    public void AddStaticExp(long amount, bool paysInLab = false) {
        if (amount <= 0 || (!paysInLab && session.Field?.NoRewards == true)) {
            return;
        }
        Exp += amount;
        int level = Level;
        LevelUp(() => {
            session.Send(ExperienceUpPacket.Add(amount, Exp, RestExp, ExpMessageCode.s_msg_take_exp));
            session.ConditionUpdate(ConditionType.exp, counter: amount, targetLong: level);
        });
    }

    // The exp of a kill: the monster exp table's column for the npc's class (elite, boss, dungeon elite or boss, else
    // common) at its level; a level the table lacks falls back to the exp base table 2, its common column. The
    // modifier is a double: in float, 225 at +4% came to 233, not 234. The server's rate (RateSet) is a percent of the whole
    // exp that comes out, which it never takes to 0.
    public void AddMobExp(int moblevel, int npcClass = 1, double modifier = 1d, long additionalExp = 0, int npcObjectId = 0, int serverRate = RateSet.ONE) {
        long expValue = MobExp(moblevel, npcClass);
        if (expValue <= 0) {
            return;
        }

        AddExp(RateSet.Apply((long) (expValue * modifier), serverRate) + additionalExp, ExpType.monster.Message(), kill: true, npcObjectId,
            prestigeRate: KillPrestigeRate(npcClass));
    }

    // The monster exp table's value for a kill, 0 when neither table has the level.
    public long MobExp(int moblevel, int npcClass) {
        if (session.ServerTableMetadata.MonsterExpTable.Entries.TryGetValue(moblevel, out MonsterExpMetadata? row)) {
            return row.ForClass(npcClass);
        }
        if (session.TableMetadata.ExpTable.ExpBase.TryGetValue(2, out IReadOnlyDictionary<int, long>? expBase)
            && expBase.TryGetValue(moblevel, out long expValue)) {
            return expValue;
        }
        return 0;
    }

    // The field boss bonus (BossKillRules), sent after the kill exp with the boss's object id.
    public long AddFieldBossBonusExp(long killExp, int npcObjectId, int serverRate = RateSet.ONE) {
        return AddExp(RateSet.Apply(BossKillRules.FieldBossBonus(killExp), serverRate), ExpMessageCode.s_msg_take_assist_bonus_exp, kill: false, npcObjectId);
    }

    // The level and exp after the exp is spent on levels: each level whose next exp the exp covers is taken, up to
    // the last level (maxLevel). Reaching a level adds `bonus` of it more (the burning levelup's GetBonusLevel for the picked
    // character, BurningLevelupRules.BonusLevel), also capped at the last level; the exp left carries on.
    public static (int Level, long Exp) LevelSteps(int level, long exp, IReadOnlyDictionary<int, long> nextExp, int maxLevel, Func<int, int> bonus) {
        while (level < maxLevel) {
            if (!nextExp.TryGetValue(level, out long expToNextLevel) || expToNextLevel > exp) {
                break;
            }

            exp -= expToNextLevel;
            level++;
            level = Math.Min(level + bonus(level), maxLevel);
        }
        return (level, exp);
    }

    // gained: sends the gain once the level and exp are set and before the level up (KMS2 sends ExpUp with the exp left
    // after the levels, then the death penalty and LevelUp).
    public bool LevelUp(Action? gained = null) {
        int startLevel = Level;
        // At the last level the exp table is not read (as before the steps took a bonus).
        (int level, long exp) = Level >= Constants.characterMaxLevel ? (Level, Exp) : LevelSteps(Level, Exp, session.TableMetadata.ExpTable.NextExp, Constants.characterMaxLevel, session.GameEvent.BurningLevelupBonus);
        Level = (short) level;
        Exp = exp;
        gained?.Invoke();
        if (Level > startLevel) {
            LevelReached(startLevel);
        }
        return startLevel != Level;
    }

    // A level that is set and not earned by exp: a level potion or the GM command, which may also set a lower one. KMS2
    // answers a potion as a level up whose gain is an empty ExpUp of its command reason with a total of 0: the exp held
    // for the old level is gone, the rest exp stays. The picked burning levelup character lands where a level up by exp
    // would (GetBonusLevel of the level).
    // reached: what the level brings besides, before the trophies (the potion's quests). storeFlags false: the caller
    // stores the burning levelup's flags with the level in a save of its own.
    public void SetLevel(int level, Action? reached = null, bool storeFlags = true) {
        int startLevel = Level;
        Level = (short) session.GameEvent.BurningLevelupLanding(level);
        Exp = 0;
        session.Send(ExperienceUpPacket.Add(0, Exp, RestExp, ExpMessageCode.userCommand));
        LevelReached(startLevel, reached, storeFlags);
    }

    // Everything a new level does, whatever way it came. A level up of several levels at once is one level up.
    private void LevelReached(int startLevel, Action? reached = null, bool storeFlags = true) {
        session.Player.RaiseFlag(PlayerObjectFlag.Level);
        session.PlayerInfo.SendUpdateAsync(new PlayerUpdateRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Level = Level,
            Async = false,
        });
        session.Dungeon.UpdateDungeonEnterLimit();
        // KMS2 order: the death penalty cleared, the level up, the skill tree (Job 1), the stat block, the hot bars
        // (KeyTable 7), a potion's quests, then the trophies.
        session.Config.UpdateDeathPenalty(0);
        session.Field?.Broadcast(LevelUpPacket.LevelUp(session.Player));
        session.Field?.Broadcast(JobPacket.Basic(session.Player, session.Config.Skill.SkillInfo));
        session.Stats.Refresh(levelUp: true);
        session.Config.RecountPrestigeStatPoints();
        session.Config.LoadHotBars();
        session.AdventureProtect.Update();
        reached?.Invoke();
        if (Level > startLevel) {
            session.ConditionUpdate(ConditionType.level_up, codeLong: (int) session.Player.Value.Character.Job.Code(), targetLong: Level);
            session.ConditionUpdate(ConditionType.level, counter: Level, targetLong: Level);
        }
        session.GameEvent.BurningLevelupReach(startLevel, Level, storeFlags);
    }

    private void AddPrestigeExp(ExpType expType, decimal rate) {
        if (Level < Constants.AdventureLevelStartLevel) {
            return;
        }

        if (!session.ServerTableMetadata.PrestigeExpTable.Entries.TryGetValue(expType, out long amount)) {
            return;
        }

        GainPrestigeExp(PrestigeRules.Scale(amount, rate));
    }

    // A fixed amount of prestige exp (a reward contents row's adventureExpTableID value), under the same daily rule.
    public void AddPrestigeExp(long amount) {
        if (Level < Constants.AdventureLevelStartLevel) {
            return;
        }
        GainPrestigeExp(amount);
    }

    private void GainPrestigeExp(long amount) {
        // A running AdventureLevelBonusExpRate event adds its share; the client names the gain with the event's text
        // (s_msg_take_event_additional) while the event runs. EventSaleRules.RunningRate names the one of several that counts.
        // The bonus is added before the daily factor below: the client has no part of this sum (the server sends the
        // total), so the order is the server's choice; the event then widens the gain the factor sees, as a bigger
        // gain would.
        amount += EventSaleRules.EventBonus(amount, EventSaleRules.RunningRate(session.FindEvent(GameEventType.AdventureLevelBonusExpRate)));
        // The day's first level's worth counts in full, the rest at AdventureLevelFactor (a gain that crosses it is split).
        long gainedToday = PrestigeCurrentExp - PrestigeExp + (PrestigeLevelsGained * (long) Constants.AdventureLevelLvUpExp);
        amount = PrestigeRules.Gain(amount, gainedToday, Constants.AdventureLevelLvUpExp, Constants.AdventureLevelFactor);
        if (amount <= 0) {
            return;
        }

        PrestigeCurrentExp = Math.Min(amount + PrestigeCurrentExp, long.MaxValue);

        // PrestigeLevelUp adds the levels; adding them here as well counted every level twice.
        int gained = PrestigeRules.LevelsGained(PrestigeCurrentExp, Constants.AdventureLevelLvUpExp, PrestigeLevel, Constants.AdventureLevelLimit);
        PrestigeCurrentExp -= gained * Constants.AdventureLevelLvUpExp;
        session.Send(PrestigePacket.AddExp(PrestigeCurrentExp, amount));
        if (gained > 0) {
            PrestigeLevelUp(gained);
        }
    }

    public void PrestigeLevelUp(int amount = 1) {
        PrestigeLevel = Math.Clamp(PrestigeLevel + amount, amount, Constants.AdventureLevelLimit);
        PrestigeLevelsGained += amount;
        foreach (PrestigeMission mission in PrestigeMissions) {
            mission.GainedLevels += amount;
        }

        // KMS2 order: the level (Prestige 2), the missions (7), the level's item, then the trophies.
        // The client finds the PC by object id and sets its level and plays the effect for any PC in
        // the field, so the level goes to the whole field like the character level up.
        if (session.Field != null) {
            session.Field.Broadcast(PrestigePacket.LevelUp(session.Player.ObjectId, PrestigeLevel));
        } else {
            session.Send(PrestigePacket.LevelUp(session.Player.ObjectId, PrestigeLevel));
        }
        session.Send(PrestigePacket.LoadMissions(session.Player.Value.Account));

        // The rest stores: inside a store of this session (exp an item gives in an event claim's AfterCommit, a
        // promotion's item) it runs once that store has given its lock back (GameSession.AfterStore), at once outside
        // one. The level's store and its item's were refused there (the World's account lock is not re-entrant). The
        // level and the missions above are sent at once; the item and the trophies follow in the same order.
        session.AfterStore(() => {
            // The level and its items' rows are stored together, so a crash neither gives a level's item again when the
            // exp is earned a second time nor loses it. A refused store does not take back a level already earned and
            // shown: its items wait with it for the next save of the session, about a second later, and come by mail.
            StoredGift? gift = StoredGift.Store(session, LevelItems(amount), alsoSave: db => db.SavePrestigeProgress(session.Player));
            if (gift == null) {
                Log.Logger.Warning("Prestige level {Level} not stored with its items, the next save stores it", PrestigeLevel);
                foreach (Item item in LevelItems(amount)) {
                    // A store whose end is unknown may hold the items already: the next login loads them, or the level is
                    // reached again.
                    if (session.StoreEndUnknown || !session.Item.MailAtNextSave(item)) {
                        Log.Logger.Error("Prestige level {Level} item {ItemId} x{Amount} not given", PrestigeLevel, item.Id, item.Amount);
                    }
                }
                session.SaveSoon();
            }
            gift?.Hand();

            // The prestige rank reached (21100052 "Reach Prestige Rank {0}", grades 10, 20, ...), kept at the highest.
            session.ConditionUpdate(ConditionType.adventure_level, counter: PrestigeLevel);
            session.ConditionUpdate(ConditionType.adventure_level_up, counter: amount);
            if (session.Field != null) {
                session.Player.Buffs.RefreshPrestigeBuffs();
            }
            // Every statPoint row up to the new level, also those of levels a gain passed over.
            session.Config.RecountPrestigeStatPoints();
        });
    }

    private List<Item> LevelItems(int levels) {
        var items = new List<Item>();
        for (int i = 0; i < levels; i++) {
            if (session.Item.CreateItem(Constants.AdventureLevelLvUpRewardItem) is { } item) {
                items.Add(item);
            }
        }
        return items;
    }
}
