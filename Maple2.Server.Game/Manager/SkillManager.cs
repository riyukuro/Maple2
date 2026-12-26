using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Serilog;

namespace Maple2.Server.Game.Manager;

public class SkillManager {
    private readonly GameSession session;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    private ConstantsTable Constants => session.ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    public readonly SkillBook SkillBook;
    public readonly SkillInfo SkillInfo;

    private readonly ILogger logger = Log.ForContext<SkillManager>();

    public SkillManager(GameSession session, SkillBook skillBook) {
        this.session = session;

        SkillBook = skillBook;

        JobTable jobTable = session.TableMetadata.JobTable;
        Job job = session.Player.Value.Character.Job;
        SkillInfo = new SkillInfo(jobTable, session.SkillMetadata, job, GetActiveTab());
        foreach ((int skillId, short level) in SkillBook.ExtraSkills) {
            SkillInfo.AddExtraSkill(skillId, level, notify: false);
        }
    }

    // Job 7: a skill book item teaches its skill as an extra skill of the book (JobSystem::vfunc_3, guess/jobsystem.cpp:224:
    // changed, learned and extra, kept only when the book does not hold it). The item is checked as the GMS2 client checks
    // it before its learn box (the check @0x14057d8b0: a skill book, the job, the level, the item's use rules, expiry, the
    // skill not learned), then the taken item and the learned skill are one store (StoredGift.UseForCharacter), and the
    // book is sent as Job 7, whose reader shows the "learned skill" notice. A refusal takes nothing and adds nothing; the
    // reasons the client's check names get its box.
    public SkillBookRules.LearnError LearnSkillBook(int job, long itemUid, int skillId, short level) {
        Item? item;
        SkillBookRules.LearnError error;
        lock (session.Item) {
            item = session.Item.Inventory.Get(itemUid);
            error = LearnRefusal(item, job, skillId, level);
        }
        if (item == null || error != SkillBookRules.LearnError.None) {
            StringCode? box = error switch {
                SkillBookRules.LearnError.Job => StringCode.s_msg_skillbook_error_job,
                SkillBookRules.LearnError.Level => StringCode.s_msg_skillbook_error_level,
                SkillBookRules.LearnError.Expired => StringCode.s_msg_skillbook_error_expired,
                SkillBookRules.LearnError.Held => StringCode.s_msg_skillbook_error_master,
                _ => null,
            };
            if (box != null) {
                session.Send(NoticePacket.MessageBox(box.Value));
            }
            return error;
        }

        if (!StoredGift.UseForCharacter(session, item, set: () => SkillBook.ExtraSkills[skillId] = level, unset: () => SkillBook.ExtraSkills.Remove(skillId),
                save: session.Config.Save)) {
            StoredGift.SendNotStored(session, item);
            return SkillBookRules.LearnError.NoItem;
        }
        SkillInfo.AddExtraSkill(skillId, level, notify: true);
        session.Send(JobPacket.Learn(session.Player, SkillInfo));
        return SkillBookRules.LearnError.None;
    }

    private SkillBookRules.LearnError LearnRefusal(Item? item, int job, int skillId, short level) {
        Character character = session.Player.Value.Character;
        if (item?.Metadata is not { Property: { Type: SkillBookRules.BookType, SubType: SkillBookRules.BookSubType }, Skill: { Id: > 0 } skill }
            || skill.Id != skillId || skill.Level != level || job != (int) character.Job.Code()
            || !session.SkillMetadata.TryGet(skillId, level, out _)) {
            return SkillBookRules.LearnError.NoItem;
        }
        // A skill of another job's tree: the cast check takes a tree skill only from the own tree.
        if (!SkillBookRules.LearnJobAllowed(item.Metadata.Limit.JobLimits, item.Metadata.Limit.DisableJobLimits, character.Job.Code())
            || (SkillInfo.InAnyTree(skillId) && SkillInfo.TreeLevel(skillId) == null)) {
            return SkillBookRules.LearnError.Job;
        }
        if (character.Level < item.Metadata.Limit.Level) {
            return SkillBookRules.LearnError.Level;
        }
        if (item.IsExpired()) {
            return SkillBookRules.LearnError.Expired;
        }
        if (!PacketHandlers.ItemUseHandler.UseAllowed(session, item)) {
            return SkillBookRules.LearnError.NotUsable;
        }
        if (SkillInfo.HasExtraSkill(skillId) || SkillInfo.TreeLevel(skillId) > 0) {
            return SkillBookRules.LearnError.Held;
        }
        return SkillInfo.TreeLevel(skillId) != null ? SkillBookRules.LearnError.InTree : SkillBookRules.LearnError.None;
    }

    public void LoadSkillBook() {
        session.Send(SkillBookPacket.Load(SkillBook));
    }

    // The passive buffs the skill tree gave last time (buff id, level). The client applies no passive itself: it
    // shows what the server's buff packets say, so a passive that is unlearned or lowered (a reset, an apply with
    // fewer points, an applied tab with another tree) is taken off here, before the tree's passives are put on.
    private readonly Dictionary<int, short> passiveBuffs = [];

    // changedOnly: puts on only the buffs the tree gave at another level last time or not at all. The others stay as they
    // are: applying a held buff again adds a stack to it or restarts its time.
    public void UpdatePassiveBuffs(bool notifyField = true, bool changedOnly = false) {
        var wanted = new Dictionary<int, short>();
        var effects = new List<(int SkillId, SkillEffectMetadata Effect)>();
        // Add job passive skills to Player.
        foreach (SkillInfo.Skill skill in session.Config.Skill.SkillInfo.GetSkills(SkillType.Passive, SkillRank.Both)) {
            // A passive that the worn items raise acts at the raised level, which the skill book shows for it.
            short skillLevel = SkillTierTable.Level(skill.Level, TierBonus(skill.Id), skill.MaxLevel);
            if (skillLevel <= 0) {
                continue;
            }

            if (!session.SkillMetadata.TryGet(skill.Id, skillLevel, out SkillMetadata? metadata)) {
                logger.Error("Invalid skill: {SkillId},{Level}", skill.Id, skillLevel);
                continue;
            }

            foreach (SkillEffectMetadata effect in metadata.Data.Skills) {
                if (effect.Condition is not { Target: SkillTargetType.Owner }) {
                    continue;
                }

                effects.Add((metadata.Id, effect));
                foreach (SkillEffectMetadata.Skill buff in effect.Skills) {
                    wanted[buff.Id] = Math.Max(wanted.GetValueOrDefault(buff.Id), buff.Level);
                }
            }
        }

        if (changedOnly) {
            effects = effects.Select(entry => (entry.SkillId, entry.Effect with {
                Skills = entry.Effect.Skills.Where(buff => passiveBuffs.GetValueOrDefault(buff.Id) != wanted[buff.Id]).ToArray(),
            })).Where(entry => entry.Item2.Skills.Length > 0).ToList();
        }
        RemoveStalePassives(wanted);
        foreach ((int skillId, SkillEffectMetadata effect) in effects) {
            session.Player.ApplyEffect(session.Player, session.Player, effect, session.Player.Field.FieldTick, EventConditionType.Activate, skillId: skillId, notifyField: notifyField);
        }
    }

    // The totals of the skill level tiers (skill_levelup_tier_1 to 14) the worn items, sets and buffs give, as the last
    // stats rebuild sent them, and what they were a moment before (RecentHighest).
    private int[] tierLevels = new int[SkillTierTable.Count];
    private readonly RecentHighest[] recentTierLevels = Enumerable.Range(0, SkillTierTable.Count).Select(_ => new RecentHighest()).ToArray();

    // The levels the tiers give a skill (JobSystemCli::vfunc_5, jobsystemcli.cpp:131): its own, else its main skill's.
    private int TierBonus(int skillId, IReadOnlyList<int> levels) {
        SkillTierTable table = session.TableMetadata.SkillTierTable;
        int bonus = table.Bonus(skillId, levels);
        return bonus > 0 || SkillInfo.MainOf(skillId) is not (> 0 and var main) ? bonus : table.Bonus(main, levels);
    }

    public int TierBonus(int skillId) => TierBonus(skillId, tierLevels);

    // The level the client casts an own tree's skill at (JobSystem::vfunc_1, guess/jobsystem.cpp:193): the learned level,
    // 0 for one not learned (JobSystemCli::vfunc_2 takes a raised one as held), and the tiers' levels, up to the skill's
    // highest. null for a skill the own tree lacks.
    public short? RaisedLevel(int skillId) => RaisedLevel(skillId, tierLevels);

    // The same for a cast sent at the tick: the client casts at the old level until the packet that takes it down came.
    public short? RaisedLevel(int skillId, long tick) => RaisedLevel(skillId, recentTierLevels.Select(level => (int) Math.Max(0, level.Highest(tick))).ToArray());

    private short? RaisedLevel(int skillId, IReadOnlyList<int> levels) =>
        SkillInfo.TreeLevel(skillId) is { } learned ? SkillTierTable.Level(learned, TierBonus(skillId, levels), SkillInfo.MaxLevel(skillId)) : null;

    // A passive put on or off below rebuilds the stats, which ends here again. A passive whose buff gives a tier itself
    // (no KR row does) would go on without end: the inner calls are left to the outer one, which looks a few times.
    private const int MaxTierPasses = 3;
    private bool refreshingTiers;

    // After a stats rebuild: takes the tiers' new totals, and puts on the passives whose level they changed.
    public void RefreshTierLevels() {
        if (refreshingTiers) {
            return;
        }
        refreshingTiers = true;
        try {
            for (int pass = 0; pass < MaxTierPasses && TakeTierLevels(); pass++) { }
        } finally {
            refreshingTiers = false;
        }
    }

    // True when a passive was put on or off, so the totals may have changed again.
    private bool TakeTierLevels() {
        int[] before = tierLevels;
        int[] now = Enumerable.Range(0, SkillTierTable.Count)
            .Select(i => (int) session.Player.Stats.Values[(SpecialAttribute) ((int) SpecialAttribute.SkillLevelUpTier1 + i)].Total)
            .ToArray();
        if (now.AsSpan().SequenceEqual(before)) {
            return false;
        }
        tierLevels = now;
        for (int i = 0; i < now.Length; i++) {
            recentTierLevels[i].Set(now[i], session.Player.Field.FieldTick);
        }
        if (!SkillInfo.GetSkills(SkillType.Passive, SkillRank.Both).Any(skill => TierBonus(skill.Id, before) != TierBonus(skill.Id, now))) {
            return false;
        }
        UpdatePassiveBuffs(changedOnly: true);
        return true;
    }

    internal void RemoveStalePassives(IReadOnlyDictionary<int, short> wanted) {
        foreach (int buffId in SkillBookRules.StalePassiveBuffs(passiveBuffs, wanted)) {
            session.Player.Buffs.Remove(buffId, session.Player.ObjectId);
        }
        passiveBuffs.Clear();
        foreach ((int buffId, short level) in wanted) {
            passiveBuffs[buffId] = level;
        }
    }

    #region SkillBook
    public SkillTab? GetActiveTab() => GetSkillTab(SkillBook.ActiveSkillTabId);

    // A job change rebuilds the tree at its base levels; the active tab's points are put back on it, as at login. An
    // awakening (Knight to Knight II) keeps the tabs, so without this every rank 1 skill fell to its base level until
    // the next login, and the Job 2 tree sent to the field showed them so.
    public void ChangeJob(Job job) {
        SkillInfo.SetJob(job);
        SkillInfo.SetTab(GetActiveTab());
    }

    /// <summary>
    /// A job change, by every route (the job script's confirm, the awakening quest, the GM job command): the character
    /// takes the job and its tree, the field gets the Job packet (mode 2), then the new tree's passives go on and those it
    /// lacks come off, each with its buff packet, and the stats follow. Every other held buff stays. The retail server
    /// sends the Job packet first, then only those passive adds and removes, then the stats (a first job change in the
    /// KMS2 retail server: Job mode 2, Buff add, Stat), and the client keeps its buff list across it
    /// (CSceneStateGame::OnJob, scenestategame.cpp:7449, touches no buff). Taking every buff off and putting the passives
    /// back unsent (as the job script's confirm and the GM command did) left the client without the passives the server
    /// held.
    /// </summary>
    public void AdvanceJob(Job job) {
        session.Player.Value.Character.Job = job;
        session.Player.RaiseFlag(PlayerObjectFlag.Job);
        ChangeJob(job);
        session.Field?.Broadcast(JobPacket.Advance(session.Player, SkillInfo));
        if (session.Field != null) {
            UpdatePassiveBuffs();
        }
        session.PlayerInfo.SendUpdateAsync(new PlayerUpdateRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Job = (int) job,
            Async = false,
        });
        session.Stats.Refresh();
        session.Dungeon.UpdateDungeonEnterLimit();
    }

    public SkillTab? GetSkillTab(long id) {
        return SkillBook.SkillTabs.FirstOrDefault(skillTab => skillTab.Id == id);
    }

    // clientRank: the client's rank number of the request, echoed in the reply.
    // banned: the ban word check for a new tab's name (BanWordStorage.Checker).
    public bool SaveSkillTab(long activeSkillTabId, SkillRank ranks, int clientRank, SkillTab? tab = null, Func<string, bool>? banned = null) {
        // The active tab named is taken only with a save that is taken (a refused save leaves it as it was) and only
        // when that tab already existed, as before.
        bool activeKnown = GetSkillTab(activeSkillTabId) != null;
        // A change of the active tab comes only through the tab switch's confirm, which the client opens only when it
        // can apply a tree (UISkillBookTreeDialog::PromptChangeTab asks CanApply, uiskillbookautodistributedialog.cpp:
        // 612-631, :1165-1168): no battle stance, no map with limit content 0x10 (JobHandler.ApplyRefused, as the
        // RequestJob after it). Before, the tab changed in battle while the RequestJob that follows was refused.
        bool switches = activeKnown && activeSkillTabId != SkillBook.ActiveSkillTabId;
        if (switches && Maple2.Server.Game.PacketHandlers.JobHandler.ApplyRefused(session)) {
            logger.Information("Skill tab switch to {TabId} refused in battle or on a limited map for {CharacterId}", activeSkillTabId, session.CharacterId);
            return false;
        }

        // Switching Active Tab
        if (tab == null) {
            if (activeKnown) {
                SkillBook.ActiveSkillTabId = activeSkillTabId;
            }
            SkillTab? activeTab = GetActiveTab();
            if (activeTab != null) {
                SkillInfo.SetTab(activeTab);
                // The switched tab's passives and hot bar follow at once, as after a RequestJob (JobHandler.HandleUpdate).
                if (switches) {
                    session.Config.UpdateHotbarSkills();
                    if (session.Field != null) {
                        UpdatePassiveBuffs();
                    }
                }
            }
            session.Send(SkillBookPacket.Save(SkillBook, 0, clientRank));
            return true;
        }

        // AddOrUpdate SkillTab: the saved ranks' skills are taken from the packet (main skills of the job only), the
        // other ranks' stay as stored. A new tab takes the main skills of every rank.
        SkillTab? existingTab = GetSkillTab(tab.Id);
        SkillRank taken = existingTab == null ? SkillRank.Both : ranks;
        var skills = new Dictionary<int, int>();
        if (existingTab != null) {
            foreach ((int skillId, int points) in existingTab.Skills) {
                if (SkillInfo.GetMainSkill(skillId, ranks) == null) {
                    skills[skillId] = points;
                }
            }
        }
        foreach ((int skillId, int points) in tab.Skills) {
            if (SkillInfo.GetMainSkill(skillId, taken) != null) {
                skills[skillId] = points;
            }
        }

        // The tab's points are what the client's simulator gives per skill (UISkillBookTreeDialog::RequestTree,
        // uiskillbookautodistributedialog.cpp:1122: GetUsedPoints) for a tree built under its rules; the send is not
        // always after SkillPointSimulator::Validate (apply sends it before RequestJob, rename, add paid tab and close
        // with no Validate, :1009, 733, 718, 940), but an honest tab is such a tree all the same. A tab switch puts
        // its points on the skills (SkillInfo.SetTab). So the tree it gives passes the check Job 9 makes
        // (JobSkillRules.Check: points from the level and every extra source, max levels, required skills, level and
        // quests), or the save is dropped. Before, any points were stored, and a switch to the tab set every skill
        // to its max level.
        List<JobSkillState>? tree = JobSkillRules.TabTree(Tree(), skills);
        JobSkillError error = tree == null ? JobSkillError.MaxLevel : Check(tree);
        // A new tab's name: the client sends none empty (OnAddTabConfirm, uiskillbookautodistributedialog.cpp:1074) and
        // checks it as a rename (SkillBookHandler.HandleRename: SkillBookRules.NameAllowed and the ban words).
        if (existingTab == null && banned != null && SkillBookRules.NameAllowed(tab.Name) && SkillBookRules.NameBanned(tab.Name, banned)) {
            session.Send(NoticePacket.MessageBox(StringCode.s_ban_check_err_any));
            return false;
        }
        if (error != JobSkillError.None || (existingTab == null && !SkillBookRules.NameAllowed(tab.Name))) {
            logger.Information("Skill tab {TabId} save refused ({Error}) for {CharacterId}", tab.Id, error, session.CharacterId);
            return false;
        }

        if (existingTab == null) {
            tab.Skills = skills;
            bool result = CreateSkillTab(tab);
            if (result) {
                if (activeKnown) {
                    SkillBook.ActiveSkillTabId = activeSkillTabId;
                }
                session.Send(SkillBookPacket.Save(SkillBook, tab.Id, clientRank));
            }
            return result;
        }

        existingTab.Skills = skills;
        if (activeKnown) {
            SkillBook.ActiveSkillTabId = activeSkillTabId;
        }
        session.Send(SkillBookPacket.Save(SkillBook, tab.Id, clientRank));
        return true;
    }

    public bool ExpandSkillTabs(bool useCoupon = false) {
        // The client asks only when its own tabs fill its book (UISkillBookTreeDialog onAddTab,
        // uiskillbookautodistributedialog.cpp:2249) and then waits for mode 4 (:1116, cleared at :2019). The book has a
        // tab with no stored row when a tab of the window was never stored (a paid tab whose row could not be
        // created): that tab is already paid for, so it is answered with the book as it is and nothing is taken; the
        // client adds the tab (AddPaidTab) and its save fills the free one. Before, nothing was sent and the window
        // waited until it was closed.
        if (SkillBook.SkillTabs.Count < SkillBook.MaxSkillTabs) {
            session.Send(SkillBookPacket.Expand(SkillBook));
            return true;
        }

        // The paid tab (OnAddTabPayConfirm, uiskillbookautodistributedialog.cpp:1086-1117): the price is
        // SkillBookTreeAddTabFeeMerat (KR 990) in plain merets (the box names the price in currency 3 while feature 0x43
        // RedMerat is off, :2257, as in KR and NA), or one coupon (tag 0x76) when the coupon box is ticked and one is
        // held. Each pay path takes in one step and only then adds the tab, so a refused request takes nothing.
        if (SkillBook.MaxSkillTabs >= Constant.MaxSkillTabCount) {
            RefuseExpand(null);
            return false;
        }
        long price = Constants.SkillBookTreeAddTabFeeMerat;
        bool hasCoupon = useCoupon && session.Item.Inventory.Find(ItemTag.SkillBookTreeAddTabCoupon).Any();
        // The price and the book's new tab count are stored together under the account lock (TrySavePurchase), or
        // not at all. Taken in memory only, a purchase save of anything else stored the wallet with the price taken
        // while the tab count waited for the session save, so a crash between them kept the price and lost the tab.
        int maxTabs = SkillBook.MaxSkillTabs + 1;
        switch (SkillBookRules.ExpandPaidBy(useCoupon, hasCoupon, session.Currency.Meret, price)) {
            case SkillBookRules.ExpandPayment.Coupon: {
                IReadOnlyList<(long Uid, int Amount)>? plan = session.Item.Inventory.PlanConsume([new IngredientInfo(ItemTag.SkillBookTreeAddTabCoupon, 1)]);
                if (plan == null) {
                    RefuseExpand(null);
                    return false;
                }
                bool taken = true;
                bool stored = session.TrySavePurchase(db => {
                    foreach ((long uid, int amount) in plan) {
                        if (!session.Item.Inventory.SaveConsumed(db, uid, amount)) {
                            return false;
                        }
                    }
                    if (!SaveTabRoom(db, maxTabs)) {
                        return false;
                    }
                    db.AfterCommit(() => {
                        foreach ((long uid, int amount) in plan) {
                            taken &= session.Item.Inventory.ConsumeStored(uid, amount);
                        }
                    });
                    return true;
                });
                if (!stored) {
                    logger.Error("Skill tab of {CharacterId} not stored; the coupon is kept", session.CharacterId);
                    RefuseExpand(null);
                    return false;
                }
                if (!taken) {
                    logger.Error("Skill tab of {CharacterId} stored, but its coupon was not used up", session.CharacterId);
                }
                break;
            }
            case SkillBookRules.ExpandPayment.Meret:
                if (!session.Currency.TryTakeMeret(price, notify: false)) {
                    RefuseExpand(StringCode.s_err_lack_merat);
                    return false;
                }
                // Given back before the account lock is, so a session save waiting for it stores the merets kept.
                if (!session.TrySavePurchase(db => SaveTabRoom(db, maxTabs), () => session.Currency.ReturnMeret(price))) {
                    logger.Error("Skill tab of {CharacterId} not stored; merets given back", session.CharacterId);
                    RefuseExpand(null);
                    return false;
                }
                session.Currency.NotifyMeretTaken(price);
                break;
            default:
                RefuseExpand(StringCode.s_err_lack_merat);
                return false;
        }
        // The paid tab is the book's room for one more tab; its row is made by the save the client sends right after
        // the answer (AddPaidTab, :715). A row the database refuses leaves the room paid and free: the refused save is
        // answered with the stored tabs, the window then has a free tab to add, and a new paid-tab request is answered
        // without a charge (above).
        session.Send(SkillBookPacket.Expand(SkillBook));

        return true;
    }

    // The new tab count in the purchase's transaction; the book takes it at the commit, still under the account lock,
    // so a session save waiting for the lock writes the new count, never the old one over the stored new one.
    private bool SaveTabRoom(GameStorage.Request db, int maxTabs) {
        if (!db.SaveSkillTabRoom(session.CharacterId, maxTabs)) {
            return false;
        }
        db.AfterCommit(() => SkillBook.MaxSkillTabs = maxTabs);
        return true;
    }

    // A refused paid tab is still answered: the window waits after the request (:1116) and only mode 4 or a Job 9, 10
    // or 11 answer clears it (:2019; CSceneStateGame::OnJob, scenestategame.cpp:7514). Mode 4 would add a tab
    // (AddPaidTab), so the answer is Job 10 with the stored tree, which only re-reads the book and refreshes the window.
    // Before, nothing was sent and the window waited until it was closed. A lack of merets also gets the client's
    // notice for it (its own check shows the charge box instead, :1107).
    private void RefuseExpand(StringCode? notice) {
        logger.Information("Skill tab expansion refused for {CharacterId}", session.CharacterId);
        if (notice != null) {
            session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, notice.Value));
        }
        session.Send(JobPacket.Reset(session.Player, SkillInfo));
    }

    private bool CreateSkillTab(SkillTab skillTab) {
        using GameStorage.Request db = session.GameStorage.Context();
        if (SkillBook.SkillTabs.Count >= SkillBook.MaxSkillTabs) {
            return false;
        }

        SkillTab? createdSkillTab = db.CreateSkillTab(session.CharacterId, skillTab);
        if (createdSkillTab == null) {
            return false;
        }

        SkillBook.SkillTabs.Add(createdSkillTab);
        return true;
    }
    #endregion

    #region SkillInfo
    public void UpdateSkill(int skillId, short level, bool enabled) {
        SkillInfo.Skill? skill = SkillInfo.GetMainSkill(skillId);
        if (skill == null) {
            return;
        }

        // Level must be set to 0 if not enabled since there is a placeholder value of 1.
        if (!enabled) {
            skill.SetLevel(0);
            return;
        }

        skill.SetLevel(level);
    }
    #endregion

    // The main skills of both ranks as they are stored, the tree JobSkillRules checks.
    public List<JobSkillState> Tree() {
        var current = new List<JobSkillState>();
        foreach (SkillRank rank in new[] { SkillRank.Basic, SkillRank.Awakening }) {
            foreach (SkillType type in Enum.GetValues<SkillType>()) {
                foreach (SkillInfo.Skill skill in SkillInfo.GetMainSkills(type, rank)) {
                    current.Add(new JobSkillState(skill.Id, rank, skill.BaseLevel, skill.MaxLevel, skill.Level));
                }
            }
        }
        return current;
    }

    // The client's own check of a tree (JobSkillRules.Check) against the character's level, extra points and
    // rewarded quests now.
    public JobSkillError Check(IReadOnlyCollection<JobSkillState> tree) {
        // The global client refuses a level its skill data has no row for (CSkillPointSimulator::CheckRequirements).
        if (ClientVersion.IsGms2 && JobSkillRules.LacksLevel(tree, (skillId, level) => session.SkillMetadata.TryGet(skillId, level, out _))) {
            return JobSkillError.MaxLevel;
        }
        return JobSkillRules.Check(tree, session.Player.Value.Character.Level,
            Constants.SkillPointLimitLevel1, Constants.SkillPointLimitLevel2, session.Config.ExtraSkillPoints(),
            (skillId, level) => session.SkillMetadata.TryGet(skillId, level, out SkillMetadata? metadata) ? metadata.Data.Upgrade : null,
            QuestRewarded);
    }

    // The skill's required quest as the client's simulator asks it (CSkillPointSimulator::CheckRequirements,
    // skillpointsimulator.cpp:306): CQuestManagerCommon::IsQuestRewarded (questdata.cpp:419), a held quest whose state
    // is 2 (CQuest::IsRewarded, questmanager_1.cpp:120). The server's Completed is that state: it is set when the
    // reward is given and sent to the client as 2 (Quest.WriteTo). A started quest whose goals are all met is the
    // client's IsQuestComplete (state 1, questmanager_1.cpp:106), which the tree does not take, and neither does this.
    public bool QuestRewarded(int questId) {
        return session.Quest.TryGetQuest(questId, out Quest? quest) && quest.State == QuestState.Completed;
    }

    public void ResetSkills(SkillRank rank = SkillRank.Both) {
        foreach (SkillType type in Enum.GetValues(typeof(SkillType))) {
            foreach (SkillInfo.Skill skill in SkillInfo.GetMainSkills(type, rank)) {
                skill.SetLevel(0);
            }
        }
    }
}
