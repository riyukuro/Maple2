using System.Collections.Concurrent;
using System.Net;
using Grpc.Core;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Game.Event;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using Maple2.Tools;
using Maple2.Tools.Extensions;
using Serilog;
using Serilog.Events;
using MigrationType = Maple2.Server.World.Service.MigrationType;

namespace Maple2.Server.Game.Manager;

public class DungeonManager {
    private readonly GameSession session;

    public IDictionary<int, DungeonRecord> Records { get; set; }
    private IDictionary<int, DungeonEnterLimit> EnterLimits => session.Player.Value.Character.DungeonEnterLimits;
    private IDictionary<int, DungeonRankReward> RankRewards => session.Player.Value.Unlock.DungeonRankRewards;

    public DungeonFieldManager? Lobby { get; private set; }
    public DungeonRoomMetadata? Metadata;
    public DungeonRoomRecord? DungeonRoomRecord => Lobby?.DungeonRoomRecord;
    public DungeonUserRecord? UserRecord;
    private int LobbyRoomId { get; set; }
    private DungeonFieldManager? stageField;

    private Party? Party => session.Party.Party;

    private readonly ILogger logger = Log.Logger.ForContext<DungeonManager>();
    private readonly object seasonMailLock = new();
    // Season reward items this server cannot make: named in the log once per server start.
    private static readonly ConcurrentDictionary<int, byte> MissingSeasonItems = new();
    // The account reward rooms whose account record exists; their counts are saved for the account too.
    private readonly HashSet<int> accountRooms = [];

    // When this session began: the client's kept open periods are the events it has seen since.
    private readonly DateTime loginTime = DateTime.Now;

    public DungeonManager(GameSession session) {
        this.session = session;
        Records = new Dictionary<int, DungeonRecord>();
        Init();
    }

    private void Init() {
        using GameStorage.Request db = session.GameStorage.Context();
        Records = db.GetDungeonRecords(session.CharacterId);
        Dictionary<int, DungeonRecord> accountRecords = db.GetDungeonAccountRecords(session.AccountId);
        long now = DateTime.Now.ToEpochSeconds();
        int seasonRankMinLevel = session.ServerTableMetadata.ConstantsTable.DungeonSeasonRankMinLevel;

        foreach (DungeonRoomMetadata metadata in session.TableMetadata.DungeonRoomTable.Entries.Values) {
            if (!Records.TryGetValue(metadata.Id, out DungeonRecord? record)) {
                record = new DungeonRecord(metadata.Id);
                record = db.CreateDungeonRecord(record, session.CharacterId);
                if (record == null) {
                    logger.Error("Failed to create dungeon record for dungeonId {dungeonId}", metadata.Id);
                    continue;
                }
                Records.Add(metadata.Id, record);
            }
            // An account reward room (isAccountReward) counts its rewards for the account: the character's record
            // shows the account's counts (DungeonAccountRecord). The first account count is made from what the
            // account's characters took in their periods, so another character does not get a fresh limit.
            if (metadata.Reward.AccountWide) {
                if (accountRecords.TryGetValue(metadata.Id, out DungeonRecord? account)) {
                    CopyAccountCounts(account, record);
                    accountRooms.Add(metadata.Id);
                } else {
                    // The sum goes to the character's record only once the account row holds it: a failed create
                    // leaves the record its own counts, so the next login does not add them twice.
                    var merged = new DungeonRecord(metadata.Id);
                    DungeonRoomRules.MergeAccountCounts(merged, db.GetAccountCharacterDungeonRecords(session.AccountId, metadata.Id), now);
                    if (db.CreateDungeonAccountRecord(session.AccountId, merged)) {
                        CopyAccountCounts(merged, record);
                        accountRooms.Add(metadata.Id);
                    } else {
                        logger.Error("Failed to create the account dungeon record for dungeonId {dungeonId}", metadata.Id);
                    }
                }
            }
            // A period end written by an older rule is healed before the client or a script reads it.
            DungeonRoomRules.HealCooldown(record, metadata.CooldownType, metadata.CooldownValue, DateTime.Now);
            // A season week end written before the week ended at the season's start time of day: the same week's end.
            if (DungeonScoreRules.IsSeasonRankRoom(metadata.GroupType, metadata.Limit.MinLevel, seasonRankMinLevel)) {
                record.CooldownTimestamp = DungeonScoreRules.NormalizeSeasonExpiry(record.CooldownTimestamp, session.TableMetadata.DungeonSeasonTable);
            }

            DungeonEnterLimit limit = GetEnterLimit(metadata);
            EnterLimits[metadata.Id] = limit;
        }
    }

    public void Load() {
        MailSeasonRewards();
        session.Send(DungeonRoomPacket.Load(Records));
        session.Send(DungeonRoomPacket.RankRewards(RankRewards));
        session.Send(FieldEntrancePacket.Load(EnterLimits));
        Account account = session.Player.Value.Account;
        session.Send(DungeonRoomPacket.BoostState(account.UnitedRewardResetExpiry, account.UnitedRewardResetCharacterId));
    }

    // The reset of the united weekly count (RoomDungeon 0x15, DungeonRoomRules.UnitedRewardResetError): record 1006's
    // weekly count goes to 0, and the account keeps the character and the end of its reward week, so no character of
    // the account resets again before then and the client shows the boost (0x16) for that character. The record and
    // the account's mark are stored at once, together; a failed store keeps both as they were and answers 0x21 (the
    // reset switched off). The client shows no price for the reset, so it is free. The steps earned again pay what they
    // pay the first time.
    public void ResetUnitedReward() {
        // The reset button shows only with the client feature (uidungeonhelper.cpp:273), so a client without the feature
        // never asks. On KMS the feature's level (99) is above the server's, so it is off there, and the KMS data has no
        // text for the room errors 31 to 33 (a KMS client would show an empty notice): with the feature off the request
        // is ignored and nothing is sent.
        if (!session.ServerTableMetadata.FeatureTable.IsOn(DungeonRoomRules.UnitedRewardResetFeature)) {
            return;
        }
        Account account = session.Player.Value.Account;
        long now = DateTime.Now.ToEpochSeconds();
        Records.TryGetValue(DungeonRoomRules.UnitedRewardRoomId, out DungeonRecord? record);
        int weeklyMax = 0;
        if (record != null && session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(DungeonRoomRules.UnitedRewardRoomId, out DungeonRoomMetadata? metadata)) {
            weeklyMax = metadata.Reward.Count + DungeonRoomRules.BonusCountNow(record, now);
        }
        DungeonRoomError? error = DungeonRoomRules.UnitedRewardResetError(session.Player.Value.Character.Level,
            session.ServerTableMetadata.ConstantsTable.DungeonUnitedRewardCountResetLevel, RewardCount(record, now), weeklyMax,
            account.UnitedRewardResetExpiry, now);
        if (error != null || record == null) {
            session.Send(DungeonRoomPacket.Error(error ?? DungeonRoomError.s_room_dungeon_error_still_have_united_reawrd));
            return;
        }

        var clears = record.UnionClears;
        (long characterId, long expiry) = (account.UnitedRewardResetCharacterId, account.UnitedRewardResetExpiry);
        record.UnionClears = 0;
        account.UnitedRewardResetCharacterId = session.CharacterId;
        account.UnitedRewardResetExpiry = record.UnionCooldownTimestamp;
        if (!session.TrySavePurchase(db => db.SaveUnitedRewardReset(session.Player)
                && db.SaveDungeonRecords(session.AccountId, session.CharacterId, accountRooms, record))) {
            record.UnionClears = clears;
            account.UnitedRewardResetCharacterId = characterId;
            account.UnitedRewardResetExpiry = expiry;
            logger.Error("Failed to store the united reward reset of {CharacterId}", session.CharacterId);
            session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_room_dungeon_error_shutdown_united_reawrd_reset));
            return;
        }

        session.Send(DungeonRoomPacket.Update(record));
        session.Send(DungeonRoomPacket.BoostState(account.UnitedRewardResetExpiry, account.UnitedRewardResetCharacterId));
        session.Send(DungeonRoomPacket.UnitedRewardReset());
    }

    // A record whose day is not over (a clear since midnight set its next midnight) keeps its count: see DailyReset.
    public void ResetDailyClears() {
        long now = DateTime.Now.ToEpochSeconds();
        foreach (DungeonRecord record in Records.Values) {
            if (record.UnionSubCooldownTimestamp <= now) {
                record.UnionSubClears = 0;
            }
        }
        using GameStorage.Request db = session.GameStorage.Context();
        db.SaveDungeonRecords(session.AccountId, session.CharacterId, accountRooms, Records.Values.ToArray());
        session.Send(DungeonRoomPacket.Load(Records));
    }

    // The weekly season reward. When a season week has ended with scores (DungeonScoreRules.FinishedWeeks), the
    // week's total (SeasonTotal) picks the season's reward (DungeonSeason::GetReward), mailed with the season's
    // systemMailID; the week's scores are then set to 0 (the client shows CurrentRecord only before its expiry, so
    // nothing it shows changes). Run at login, at the weekly reset and before a season rank clear writes its score
    // (a week that ended while the player was online would otherwise lose its score to the new week's); a week that
    // ended while the player was offline is mailed at the next login. The season of a week is the one holding the
    // second before its end. A reward box the item data does not have is mailed as what it holds (MakeSeasonReward);
    // a week with nothing to mail is settled too, so it is not tried at every login. One run at a time (the reset and
    // a clear come on different threads), and a settled week's scores are 0, so it goes once.
    // How long a clear's store waits for a reset being stored (tests shorten it).
    internal static TimeSpan ClearResetWait { get; set; } = TimeSpan.FromSeconds(30);

    public void MailSeasonRewards() {
        lock (seasonMailLock) {
            MailSeasonRewardsLocked();
        }
    }

    private void MailSeasonRewardsLocked() {
        FieldManager? field = session.Field;
        if (field == null) {
            return;
        }
        int minLevel = session.ServerTableMetadata.ConstantsTable.DungeonSeasonRankMinLevel;
        IEnumerable<DungeonRecord> seasonRecords = Records.Values.Where(record =>
            session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(record.DungeonId, out DungeonRoomMetadata? metadata)
            && DungeonScoreRules.IsSeasonRankRoom(metadata.GroupType, metadata.Limit.MinLevel, minLevel));
        List<IGrouping<long, DungeonRecord>> weeks = DungeonScoreRules.FinishedWeeks(seasonRecords, DateTime.Now.ToEpochSeconds()).ToList();
        if (weeks.Count == 0) {
            return;
        }

        foreach (IGrouping<long, DungeonRecord> week in weeks) {
            Item? item = null;
            int systemMailId = 0;
            DungeonSeasonTable.Entry? season = session.TableMetadata.DungeonSeasonTable.Current(week.Key.FromEpochSeconds().AddSeconds(-1));
            if (season != null) {
                int total = DungeonScoreRules.SeasonTotal(week.Select(record => record.CurrentRecord));
                DungeonSeasonTable.Reward? reward = season.GetReward(total);
                if (reward != null && reward.ItemId != 0) {
                    item = MakeSeasonReward(field, reward, season);
                    systemMailId = season.SystemMailId;
                }
            }
            // The mail and the week's scores set to 0 are stored together: a mail stored before the scores let a
            // crash in between mail the week again at the next login. Refused, both stay as they were (tried again
            // at the next run).
            DungeonRecord[] records = week.ToArray();
            short[] scores = records.Select(record => record.CurrentRecord).ToArray();
            Mail? mail = null;
            if (!session.TrySavePurchase(db => {
                foreach (DungeonRecord record in records) {
                    record.CurrentRecord = DungeonRecord.NoSeasonScore;
                }
                return db.SaveDungeonRecords(session.AccountId, session.CharacterId, accountRooms, records)
                    && (item == null || (mail = StoreRewardMail(db, item, systemMailId)) != null);
            }, undo: () => {
                for (int i = 0; i < records.Length; i++) {
                    records[i].CurrentRecord = scores[i];
                }
            })) {
                logger.Error("Season reward of the week ending {Week} not stored for {CharacterId}", week.Key, session.CharacterId);
                continue;
            }
            NotifyMail(mail);
        }
    }

    // The season's reward item, or what it holds when the item data does not have it (DungeonScoreRules.SeasonBoxTokens);
    // null when neither can be made. Item data does not change while the server runs, so that is no reason to wait.
    private Item? MakeSeasonReward(FieldManager field, DungeonSeasonTable.Reward reward, DungeonSeasonTable.Entry season) {
        Item? item = field.ItemDrop.CreateItem(reward.ItemId, reward.Grade, reward.Count);
        if (item != null) {
            return item;
        }
        int tokens = DungeonScoreRules.SeasonBoxTokens(reward.ItemId) * reward.Count;
        if (tokens > 0) {
            item = field.ItemDrop.CreateItem(DungeonScoreRules.SeasonTokenId, amount: tokens);
        }
        if (MissingSeasonItems.TryAdd(reward.ItemId, 0)) {
            logger.Warning("Season {SeasonId} reward item {ItemId} is not in the item data, given instead: {TokenId} x{Count}",
                season.SeasonId, reward.ItemId, item?.Id ?? 0, item?.Amount ?? 0);
        }
        return item;
    }

    // A reward item for a system mail (systemMailId, an id of string/systemmailcontent); null when it cannot be made.
    private Item? MakeRewardItem(FieldManager field, int itemId, int grade, int count, int systemMailId) {
        Item? item = field.ItemDrop.CreateItem(itemId, grade, count);
        if (item == null) {
            logger.Warning("Dungeon reward item {ItemId} (system mail {SystemMailId}) could not be made", itemId, systemMailId);
        }
        return item;
    }

    // The system mail with its one item, in the caller's request (stored with what marks the reward given); null when
    // the mail or its item is refused, and the caller's store then fails whole.
    private Mail? StoreRewardMail(GameStorage.Request db, Item item, int systemMailId) {
        Mail? mail = db.CreateMail(new Mail {
            Type = MailType.System,
            ReceiverId = session.CharacterId,
            Content = systemMailId.ToString(),
        });
        if (mail == null) {
            return null;
        }
        Item? added = db.CreateItem(mail.Id, item);
        if (added == null) {
            logger.Error("Dungeon reward item {ItemId} could not be added to mail {MailId}", item.Id, mail.Id);
            return null;
        }
        mail.Items.Add(added);
        return mail;
    }

    // After the commit: the mailbox's new mail notice.
    private void NotifyMail(Mail? mail) {
        if (mail == null) {
            return;
        }
        try {
            session.World.NotifyMail(session.CharacterId, mail.Id);
        } catch { /* ignored */ }
    }

    public void ResetWeeklyClears() {
        // The ended week's mail is stored after the reset: a reset is taken inside a store (BeginWithResets), where
        // the mail's own store would take the account lock again (GameSession.AfterStore).
        session.AfterStore(MailSeasonRewards);
        // Each record by its own period (PeriodOver), not the world's weekly day: one still in its period keeps its
        // counts. The bought extra counts expire with the record's period (DungeonRecordCli::GetBonusCountNow).
        long now = DateTime.Now.ToEpochSeconds();
        foreach (DungeonRecord record in Records.Values.Where(record => DungeonRoomRules.PeriodOver(record, now))) {
            record.UnionClears = 0;
            record.ExtraSubClears = 0;
        }
        using GameStorage.Request db = session.GameStorage.Context();
        db.SaveDungeonRecords(session.AccountId, session.CharacterId, accountRooms, Records.Values.ToArray());
        session.Send(DungeonRoomPacket.Load(Records));
    }

    // The original server sends the stage burst right after RequestFieldEnter (before ResponseFieldEnter), once when
    // the player first enters a non-lobby field of the room, never in the lobby and never repeated across
    // intra-dungeon stage maps (the client replaces RoomStageDungeonCli on every RoomStageDungeon mode 0). On later
    // stage transitions, only per-field give-up or post-result stage changes are synced without recreating the stage.
    public void SendStageEnter() {
        if (Lobby == null || Metadata == null
            || session.Field is not DungeonFieldManager field
            || field.FieldInstance.Type == InstanceType.DungeonLobby) {
            return;
        }

        byte stage = (byte) (Lobby.DungeonRoomRecord.State != DungeonState.None ? 1 : 0);
        if (stageField != null) {
            if (field.GiveUpEnabled) {
                session.Send(DungeonMissionPacket.SetAbandon(true));
            } else if (stageField.GiveUpEnabled) {
                session.Send(DungeonMissionPacket.SetAbandon(false));
            }
            if (stage != 0) {
                session.Send(DungeonMissionPacket.Stage(stage));
            }
            stageField = field;
            return;
        }

        stageField = field;
        session.Send(RoomStageDungeonPacket.Set(Metadata.Id, stage, field.GiveUpEnabled));
        if (UserRecord != null && UserRecord.Missions.Count > 0) {
            session.Send(DungeonMissionPacket.Load(UserRecord.Missions));
        }
        session.Send(RevivalPacket.DungeonReviveCount(UserRecord?.RevivalCount ?? 0));
    }

    public void LoadField() {
        if (Lobby == null || session.Field is not DungeonFieldManager) {
            return;
        }

        if (session.Field.FieldInstance.Type == InstanceType.DungeonLobby) {
            session.Send(DungeonWaitingPacket.Set(Lobby.DungeonId, Lobby.Size));
        }
    }

    // The client keeps the dungeon stage (mission list, the party window's give-up state, the quest guide's
    // field mission skip) until RoomStageDungeon mode 1; a field change alone does not clear it. KMS2 sends it
    // as the player leaves a dungeon room field. A move to another room field of the dungeon keeps the stage.
    public void LeaveStage() {
        stageField = null;
        if (session.Field is DungeonFieldManager field && field.FieldInstance.Type != InstanceType.DungeonLobby) {
            session.Send(RoomStageDungeonPacket.Clear());
        }
    }

    // The room's defaultRevivalLimitCount: 0 means no limit (UIRevivalDialog::GetFirstButtonLabel).
    public bool HasDefaultRevivalLeft() {
        if (session.Field is not DungeonFieldManager || Metadata == null || UserRecord == null) {
            return true;
        }
        return Metadata.Limit.MaxRevivalCount <= 0 || UserRecord.RevivalCount < Metadata.Limit.MaxRevivalCount;
    }

    public void CountDefaultRevival() {
        if (UserRecord == null) {
            return;
        }
        UserRecord.RevivalCount++;
        session.Send(RevivalPacket.DungeonReviveCount(UserRecord.RevivalCount));
    }

    public void UpdateDungeonEnterLimit() {
        bool updated = false;
        foreach (int dungeonId in EnterLimits.Keys) {
            if (!session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(dungeonId, out DungeonRoomMetadata? metadata)) {
                continue;
            }

            DungeonEnterLimit newLimit = GetEnterLimit(metadata);
            if (EnterLimits[dungeonId] != newLimit) {
                EnterLimits[dungeonId] = newLimit;
                updated = true;
            }
        }

        if (updated) {
            session.PlayerInfo.SendUpdateAsync(new PlayerUpdateRequest {
                AccountId = session.AccountId,
                CharacterId = session.CharacterId,
                DungeonEnterLimits = {
                    EnterLimits.Select(dungeon => new DungeonEnterLimitUpdate {
                        DungeonId = dungeon.Key,
                        Limit = (int) dungeon.Value,
                    })
                },
                Async = false,
            });
            session.Send(FieldEntrancePacket.Load(EnterLimits));
        }
    }

    private DungeonEnterLimit GetEnterLimit(DungeonRoomMetadata metadata) {
        DungeonRoomLimitMetadata limitMetadataMetadata = metadata.Limit;
        if (limitMetadataMetadata.MinLevel > session.Player.Value.Character.Level) {
            return DungeonEnterLimit.MinLevel;
        }

        if (limitMetadataMetadata.RequiredAchievementId > 0 && !session.Achievement.HasAchievement(limitMetadataMetadata.RequiredAchievementId)) {
            return DungeonEnterLimit.Achievement;
        }

        if (limitMetadataMetadata.VipOnly && !session.Config.IsPremiumClubActive()) {
            return DungeonEnterLimit.Vip;
        }

        if (limitMetadataMetadata.GearScore > 0 && session.Stats.Values.GearScore < limitMetadataMetadata.GearScore) {
            return DungeonEnterLimit.Gearscore;
        }

        if (limitMetadataMetadata.ClearDungeonIds.Length > 0) {
            foreach (int clearDungeonId in limitMetadataMetadata.ClearDungeonIds) {
                DungeonRecord clearDungeonRecord = GetRecord(clearDungeonId);
                if (clearDungeonRecord.ClearTimestamp == 0) {
                    return DungeonEnterLimit.DungeonClear;
                }
            }
        }

        if (limitMetadataMetadata.Buffs.Length > 0 && limitMetadataMetadata.Buffs.Any(buffId => !session.Buffs.HasBuff(buffId))) {
            return DungeonEnterLimit.Buff;
        }

        if (limitMetadataMetadata.EquippedRecommendedWeapon) {
            if (!session.Item.Equips.Gear.TryGetValue(EquipSlot.RH, out Item? item)) {
                return DungeonEnterLimit.RecommendedWeapon;
            }
            switch (session.Player.Value.Character.Job.Code()) {
                case JobCode.Newbie:
                    if (!item.Type.IsBludgeon) {
                        return DungeonEnterLimit.RecommendedWeapon;
                    }
                    break;
                case JobCode.Knight:
                    if (!item.Type.IsLongsword) {
                        return DungeonEnterLimit.RecommendedWeapon;
                    }
                    break;
                case JobCode.Berserker:
                    if (!item.Type.IsGreatsword) {
                        return DungeonEnterLimit.RecommendedWeapon;
                    }
                    break;
                case JobCode.Wizard:
                    if (!item.Type.IsStaff) {
                        return DungeonEnterLimit.RecommendedWeapon;
                    }
                    break;
                case JobCode.Priest:
                    if (!item.Type.IsScepter) {
                        return DungeonEnterLimit.RecommendedWeapon;
                    }
                    break;
                case JobCode.Archer:
                    if (!item.Type.IsBow) {
                        return DungeonEnterLimit.RecommendedWeapon;
                    }
                    break;
                case JobCode.HeavyGunner:
                    if (!item.Type.IsCannon) {
                        return DungeonEnterLimit.RecommendedWeapon;
                    }
                    break;
                case JobCode.Assassin:
                    if (!item.Type.IsThrowingStar) {
                        return DungeonEnterLimit.RecommendedWeapon;
                    }
                    break;
                case JobCode.Thief:
                    if (!item.Type.IsDagger) {
                        return DungeonEnterLimit.RecommendedWeapon;
                    }
                    break;
                case JobCode.RuneBlader:
                    if (!item.Type.IsBlade) {
                        return DungeonEnterLimit.RecommendedWeapon;
                    }
                    break;
                case JobCode.Striker:
                    if (!item.Type.IsKnuckle) {
                        return DungeonEnterLimit.RecommendedWeapon;
                    }
                    break;
                case JobCode.SoulBinder:
                    if (!item.Type.IsOrb) {
                        return DungeonEnterLimit.RecommendedWeapon;
                    }
                    break;
            }
        }

        return IsVeteran(metadata.Id) ? DungeonEnterLimit.Veteran : DungeonEnterLimit.Rookie;
    }

    public void SetDungeon(DungeonFieldManager field) {
        if (Lobby != field) {
            stageField = null;
        }
        Lobby = field;
        LobbyRoomId = field.RoomId;
        Metadata = field.DungeonMetadata;
        // One record per player and room: a player who leaves and enters the room again keeps the record,
        // and with it the revivals already used in this run.
        UserRecord = field.DungeonRoomRecord.UserResults.GetOrAdd(session.CharacterId,
            _ => new DungeonUserRecord(field.DungeonId, session.CharacterId) { Veteran = IsVeteran(field.DungeonId) });

        field.DungeonRoomRecord.SetFirstUser(session.CharacterId);
        FillMissions(UserRecord, Metadata.PartyMissions, Metadata.UserMissions, session.TableMetadata.DungeonMissionTable.Missions);
    }

    /// <summary>
    /// A new record gets the room's missions in the client's order (DungeonRoom::GetMissions: the party
    /// missions, then the user missions). Ids without a mission row are skipped, as the client does.
    /// </summary>
    public static void FillMissions(DungeonUserRecord record, int[] partyMissions, int[] userMissions, IReadOnlyDictionary<int, DungeonMissionMetadata> table) {
        if (record.Missions.Count > 0) {
            return;
        }
        foreach (int missionId in partyMissions.Concat(userMissions)) {
            if (table.TryGetValue(missionId, out DungeonMissionMetadata? mission)) {
                record.Missions.TryAdd(missionId, new DungeonMission(mission, userMissions.Contains(missionId)));
            }
        }
    }

    // The open hours the running DungeonEnterTimeLimit events give.
    private IEnumerable<DungeonEnterTime> EnterTimes() {
        return session.FindEvent(GameEventType.DungeonEnterTimeLimit)
            .SelectMany(gameEvent => gameEvent.Metadata.Data is DungeonEnterTimeLimit limit ? limit.Times : []);
    }

    // Why the room is closed now, null when it is open: its days of the week, its hours and its open period. Every
    // way into a new room asks this: the room request, the dungeon match and party search (the rooms searched and
    // the room the match makes).
    public DungeonRoomError? ClosedError(DungeonRoomMetadata metadata) {
        DateTime now = DateTime.Now;
        // The server's local day, as the cooldowns use it.
        if (!DungeonRoomRules.OpenOnDay(metadata.Limit.DayOfWeeks, now.DayOfWeek)) {
            return DungeonRoomError.s_room_dungeon_canEnterDayOfWeeks;
        }
        if (!DungeonRoomRules.OpenAtTime(metadata.Limit.IsLimitTime, metadata.Id, EnterTimes(), now.TimeOfDay)) {
            return DungeonRoomError.s_room_dungeon_NotAllowTime;
        }
        return DungeonRoomRules.OpenPeriodError(metadata.Limit.OpenPeriodDate, metadata.Limit.OpenPeriodTag,
            DungeonRoomRules.OpenPeriodTags(session.OpenPeriods, loginTime, now), now);
    }

    public void CreateDungeonRoom(int dungeonId, bool withParty, bool useTicket = false) {
        int size = 1;
        if (!session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(dungeonId, out DungeonRoomMetadata? metadata)) {
            session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_room_dungeon_notOpenTimeDungeon));
            return;
        }

        if (EnterLimits.TryGetValue(dungeonId, out DungeonEnterLimit limit) && limit != DungeonEnterLimit.Veteran && limit != DungeonEnterLimit.Rookie) {
            session.Send(FieldEntrancePacket.Error(dungeonId, limit));
            return;
        }

        DungeonRoomError? closedError = ClosedError(metadata);
        if (closedError != null) {
            session.Send(DungeonRoomPacket.Error(closedError.Value));
            return;
        }

        // A limitEnter room is entered only while its reward record has a count left. The client's OnError 4
        // reads the room id and shows that room's record expire (dungeonrecordcli.cpp:338).
        // With useTicket (UIDungeonRoomInfo::AskExtraTicketEnter, uidungeonroomdialog.cpp:1675: the confirmed box of
        // a room with an extra reward ticket and no count left) one extra reward count is bought, as mode 8 buys it,
        // once every other check has passed (so a refused request spends no ticket); a refused purchase gets that
        // purchase's error and no room.
        (DungeonRoomMetadata Room, int Id)? ticketReward = null;
        if (metadata.LimitEnter) {
            (DungeonRoomMetadata rewardRoom, int rewardId) = RewardRoom(metadata);
            Records.TryGetValue(rewardId, out DungeonRecord? rewardRecord);
            if (!DungeonRoomRules.HasCountLeft(rewardRecord, rewardRoom.Reward.Count, rewardRoom.Reward.SubRewardCount, DateTime.Now.ToEpochSeconds(), ExtraRewardCount(rewardId))) {
                if (!useTicket) {
                    // The reward room's record (a union's shared room) holds the count: the client's OnError 4 shows the
                    // expiry of the record of the room it is given (dungeonrecordcli.cpp:338-349).
                    session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_room_party_err_cooldown, rewardId));
                    return;
                }
                ticketReward = (rewardRoom, rewardId);
            }
        }

        if (withParty) {
            if (Party == null) {
                session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_room_dungeon_error_invalidPartyOID));
                return;
            }
            if (Party.LeaderCharacterId != session.CharacterId) {
                session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_room_party_err_not_chief));
                return;
            }
            size = Party.Members.Count;
            // Each member's enter limit, as the client's room window shows it; the reply names the room and limit.
            DungeonEnterLimit? blocking = DungeonRoomRules.PartyBlockingLimit(
                Party.Members.Values.OrderBy(member => member.JoinTime).Select(member =>
                    (IReadOnlyDictionary<int, DungeonEnterLimit>) (member.CharacterId == session.CharacterId ? EnterLimits : member.Info.DungeonEnterLimits)), dungeonId);
            if (blocking != null) {
                session.Send(FieldEntrancePacket.Error(dungeonId, blocking.Value));
                return;
            }
            if (GuildRaidError(metadata, Party, Party.Members.Keys) is { } guildError) {
                session.Send(DungeonRoomPacket.Error(guildError));
                return;
            }
        }

        // The client's enter buttons: solo only without a minimum user count and not party only, party only up to
        // the maximum.
        switch (DungeonRoomRules.CanCreate(withParty, size, metadata.Limit.MinUserCount, metadata.Limit.MaxUserCount,
                    GmCheck.IsGm(session.Player.AdminPermissions), DungeonRoomRules.IsPartyOnly(metadata.Limit.PartyOnly,
                        session.ServerTableMetadata.ConstantsTable.DisableSoloPlayHighLevelDungeon, metadata.GroupType, metadata.Limit.MinLevel))) {
            case DungeonRoomRules.CreateVerdict.PartyOnly:
                logger.Debug("Solo room refused for {CharacterId}: dungeon {DungeonId} is party only", session.CharacterId, dungeonId);
                return;
            case DungeonRoomRules.CreateVerdict.UnderMinUserCount:
                session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_room_dungeon_UnderMinUserCount, metadata.Limit.MinUserCount));
                return;
            case DungeonRoomRules.CreateVerdict.OverMaxUserCount:
                session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_room_dungeon_OverMaxUserCount, metadata.Limit.MaxUserCount));
                return;
        }

        if (withParty && Party!.DungeonMatchKind != 0) {
            // The party searches (dungeon match): no room of the leader's own (rv44 MINOR 4); World refuses it too.
            session.Send(PartyPacket.Error(PartyError.s_party_err_dungeon_match_another));
            return;
        }

        if (ticketReward != null && !BuyExtraRewardCount(ticketReward.Value.Room, ticketReward.Value.Id)) {
            return;
        }

        try {
            FieldResponse response = session.World.Field(new FieldRequest {
                CreateDungeon = new FieldRequest.Types.CreateDungeon {
                    DungeonId = dungeonId,
                    Size = size,
                    PartyId = session.Party.Id,
                },
            });
            if ((MigrationError) response.Error != MigrationError.ok) {
                session.Send(MigrationPacket.GameToGameError((MigrationError) response.Error));
                return;
            }

            LobbyRoomId = response.RoomId;
        } catch (RpcException) {
            session.Send(MigrationPacket.GameToGameError(MigrationError.s_move_err_no_server));
            return;
        }

        if (withParty) {
            var request = new PartyRequest {
                RequestorId = session.CharacterId,
                SetDungeon = new PartyRequest.Types.SetDungeon {
                    PartyId = Party!.Id,
                    DungeonId = dungeonId,
                    DungeonRoomId = LobbyRoomId,
                    Set = true,
                    MaxUsers = metadata.Limit.MaxUserCount,
                },
            };

            PartyError error = PartyError.none;
            try {
                error = (PartyError) session.World.Party(request).Error;
            } catch (RpcException) { }
            if (error == PartyError.s_party_err_dungeon_match_another) {
                // World refused the room (the party searches or is matched): the room made for it goes.
                try {
                    session.World.Field(new FieldRequest {
                        DestroyDungeon = new FieldRequest.Types.DestroyDungeon { RoomId = LobbyRoomId },
                    });
                } catch (RpcException) { }
                LobbyRoomId = 0;
                session.Send(PartyPacket.Error(error));
                return;
            }
        }

        Metadata = metadata;
        MigrateToDungeon();
    }

    public void EnterLobby() {
        if (Party == null) {
            session.Send(MigrationPacket.GameToGameError(MigrationError.s_move_err_NotFoundParty));
            return;
        }

        // The room is closed some time after everyone left it, and the party panel keeps its Enter Dungeon button.
        // Ask before the move: once the client is told to move it leaves the field for the loading screen.
        MigrationError error;
        try {
            error = (MigrationError) session.World.Field(new FieldRequest {
                RequesterId = session.CharacterId,
                CheckDungeon = new FieldRequest.Types.CheckDungeon {
                    RoomId = LobbyRoomId,
                },
            }).Error;
        } catch (RpcException) {
            error = MigrationError.s_move_err_no_server;
        }
        if (error != MigrationError.ok) {
            if (error == MigrationError.s_move_err_dungeon_not_exist_2 && !FieldEntryRules.ClearsPartyDungeon(LobbyRoomId, Party.DungeonLobbyRoomId)) {
                // This session held an older room id; take over what the party has now.
                SetDungeon(Party.DungeonId, Party.DungeonLobbyRoomId, Party.DungeonSet);
            } else if (error == MigrationError.s_move_err_dungeon_not_exist_2) {
                try {
                    session.World.Party(new PartyRequest {
                        RequestorId = session.CharacterId,
                        SetDungeon = new PartyRequest.Types.SetDungeon {
                            PartyId = Party.Id,
                            DungeonId = 0,
                            DungeonRoomId = 0,
                            Set = false,
                        },
                    });
                } catch (RpcException) { }
                SetDungeon(0, 0, false);
            }
            session.Send(MigrationPacket.GameToGameError(error));
            return;
        }

        // A member enters the party's room by its own request (RoomDungeon 3, CPartyManager::SendRoomDungeon,
        // partymanager.cpp:800), checked only on the leader's side when the room was made; a member who joined the
        // party later, or whose limits changed since, is held to what creating the room asks of the creator: the
        // enter limits (CPartyManager::CanEnterDungeonRoom, partymanager.cpp:561), the open hours and a limitEnter
        // room's count left. Chosen here: a member whose count ran out on a clear is refused re-entering the room too.
        DungeonRoomMetadata? metadata = Metadata;
        if (metadata == null) {
            session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(Party.DungeonId, out metadata);
        }
        if (metadata != null && RefusesEnter(metadata)) {
            return;
        }
        // A guild raid: the party may have changed since the room was made; the member's own join date counts here.
        if (metadata != null && GuildRaidError(metadata, Party, [session.CharacterId]) is { } guildError) {
            session.Send(DungeonRoomPacket.Error(guildError));
            return;
        }

        MigrateToDungeon();
    }

    // The guild rules of a guild raid room for this player's party, with the join date of the members given. A GM is held
    // to neither, as to the user counts.
    private DungeonRoomError? GuildRaidError(DungeonRoomMetadata metadata, Party party, IEnumerable<long> joinDateOf) {
        if (metadata.GroupType != DungeonGroupType.guildRaid || GmCheck.IsGm(session.Player.AdminPermissions)) {
            return null;
        }
        return DungeonRoomRules.GuildPartyError(metadata.GroupType, party.Members.Keys, session.Guild.Guild)
            ?? DungeonRoomRules.GuildJoinDateError(metadata.GroupType, joinDateOf, session.Guild.Guild,
                WeeklyResetRules.LastStart(DateTime.Now).ToEpochSeconds());
    }

    // Sends the refusal and returns true when this player may not enter the room: the gates CreateDungeonRoom checks
    // before a ticket is spent.
    private bool RefusesEnter(DungeonRoomMetadata metadata) {
        if (EnterLimits.TryGetValue(metadata.Id, out DungeonEnterLimit limit) && limit != DungeonEnterLimit.Veteran && limit != DungeonEnterLimit.Rookie) {
            session.Send(FieldEntrancePacket.Error(metadata.Id, limit));
            return true;
        }
        DungeonRoomError? closedError = ClosedError(metadata);
        if (closedError != null) {
            session.Send(DungeonRoomPacket.Error(closedError.Value));
            return true;
        }
        if (metadata.LimitEnter) {
            (DungeonRoomMetadata rewardRoom, int rewardId) = RewardRoom(metadata);
            Records.TryGetValue(rewardId, out DungeonRecord? rewardRecord);
            if (!DungeonRoomRules.HasCountLeft(rewardRecord, rewardRoom.Reward.Count, rewardRoom.Reward.SubRewardCount, DateTime.Now.ToEpochSeconds(), ExtraRewardCount(rewardId))) {
                // As above: the room whose record holds the count.
                session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_room_party_err_cooldown, rewardId));
                return true;
            }
        }
        return false;
    }

    public void EnterInitField() {
        if (Lobby == null || Metadata == null || Lobby.RoomFields.IsEmpty) {
            logger.Error("Field is null, cannot enter dungeon");
            return;
        }

        // The client sends RoomDungeon 9 only from the lobby's dungeon enter portal (PortalAction::UsePortal,
        // actionkeyobject.cpp:1051, SendRoomDungeon :1091-1097): the character alive in the lobby, in reach of an
        // enabled portal of that type (one a lobby trigger enables once the party is in).
        if (session.Field != Lobby || Lobby.Disposed || session.Player.IsDead
            || !Lobby.GetPortals().Any(portal => portal.Enabled && portal.Value.Type == PortalType.DungeonEnter && portal.Reaches(session.Player))) {
            logger.Warning("Dungeon first field asked away from the lobby's enter portal by {CharacterId}", session.CharacterId);
            return;
        }

        if (!Lobby.RoomFields.TryGetValue(Metadata.FieldIds[0], out DungeonFieldManager? firstField)) {
            logger.Error("First field is null, cannot enter dungeon");
            return;
        }

        // The clock every FieldTick reads; Lobby.FieldTick stops while the lobby is empty.
        firstField.DungeonRoomRecord.Start(Environment.TickCount64, DateTime.Now.ToEpochSeconds());
        session.SendFieldEnter(session.PrepareField(firstField.MapId, roomId: firstField.RoomId));
    }

    public void SetDungeon(int dungeonId, int roomId, bool set) {
        // The party's room (a party load at login or a party update) leaves alone the room the player stands in:
        // a solo room entered while in a party of one, then a relog, cleared Metadata and the lobby portal failed.
        // Chosen here: the room the player is inside wins until the player leaves it.
        if (Lobby != null && session.Field is DungeonFieldManager field && (field.Lobby ?? field) == Lobby && !(set && roomId == Lobby.RoomId)) {
            return;
        }
        if (set) {
            if (!session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(dungeonId, out DungeonRoomMetadata? metadata)) {
                logger.Error("Dungeon metadata not found for dungeonId {dungeonId}", dungeonId);
                return;
            }

            Metadata = metadata;
            LobbyRoomId = roomId;
        } else {
            Metadata = null;
            LobbyRoomId = 0;
            Lobby = null;
            stageField = null;
        }
    }

    // The room whose record counts helper rewards: the helper window's count is room 1003's weekly reward count
    // (UIDungeonHelper::GetHelperRewardCountText, uidungeonhelper.cpp:441, GetWeeklyRewardCountText(0x3eb)).
    public const int HelperRewardRoomId = 1003;

    // Whether this player's record of the room is a veteran's (RoomDungeon 17 sets it; in global mode the clears and the
    // level do).
    public bool IsVeteran(int dungeonId) {
        Records.TryGetValue(dungeonId, out DungeonRecord? record);
        if (ClientVersion.IsGms2) {
            return session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(dungeonId, out DungeonRoomMetadata? room)
                && DungeonRoomRules.IsGlobalVeteran(room, record, session.Player.Value.Character.Level, EasyDungeonLevel);
        }
        return record != null && record.Flag.HasFlag(DungeonRecordFlag.Veteran);
    }

    // Whether the player gets the room's helper reward for a clear with a rookie, as the client tells it
    // (CanClaimHelperReward, dungeonrecordcli.cpp:509): a room the table lacks reads false.
    public bool CanClaimHelperReward(int dungeonId) {
        session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(dungeonId, out DungeonRoomMetadata? room);
        Records.TryGetValue(dungeonId, out DungeonRecord? record);
        return ClientVersion.IsGms2
            ? DungeonRoomRules.CanClaimGlobalHelperReward(room, record, session.Player.Value.Character.Level, EasyDungeonLevel)
            : DungeonRoomRules.CanClaimHelperReward(room, record);
    }

    private int EasyDungeonLevel => session.ServerTableMetadata.ConstantsTable.FindDungeonHelpEasyDungeonLevel;

    /// <summary>
    /// A Dark Stream run that cleared its last round, counted as one of its room's reward runs. The Dark Stream
    /// scripts have no dungeon clear (DarkStreamGame), so the room never reaches CompleteDungeon, and its
    /// rewardCount (3 for 25008001, a limitEnter room) was never used: the room could be entered and its
    /// reward taken without end. The run counts as a clear counts (the room's record or its unionRewardID room's,
    /// the RoomDungeon record updates), and only while a count is left, as for a clear.
    /// Only a run on a field of the player's own room counts: the room the player last entered stays set after
    /// leaving it, and a run elsewhere (field 02000498 has no room in KR, or 02000350 reached by a GM move) must not
    /// take that room's count.
    /// </summary>
    /// <returns>Whether the run's reward is given: a count was left, or the run is not in the player's room.</returns>
    public bool CountDarkStreamRun(FieldManager? field, long clearTimestamp) => CountDarkStreamRun(field, clearTimestamp, out _);

    /// <summary>
    /// CountDarkStreamRun, with a count taken stored in the database (the records, with the session's currency, as a
    /// purchase) in one transaction with the run's reward. A count not stored pays nothing and goes back as it was (UndoClear), so the run did not use it up. The
    /// store waits for a reset being stored, as a clear's does (CompleteDungeon). A run that took no count (outside
    /// the player's room) stores nothing.
    /// pay: the reward's exp, mesos, tokens and items, stored with the count, so a crash after it does not leave the count
    /// taken without them.
    /// </summary>
    /// <returns>Whether the run's reward is given.</returns>
    public bool TakeDarkStreamRun(FieldManager? field, long clearTimestamp, StoredPay? pay = null) {
        GameSession.ConditionMark firstClear = session.MarkCondition(ConditionType.dungeon_first_clear);
        Dictionary<int, DungeonRecord> before = CopyRecords();
        if (!CountDarkStreamRun(field, clearTimestamp, out bool taken)) {
            return false;
        }
        if (!taken) {
            pay?.AddUnstored();
            return true;
        }
        Dictionary<int, DungeonRecord> counted = CopyRecords();
        if ((pay ?? new StoredPay(session)).Store(Save, undo: () => {
                UndoClear(before, counted);
                session.PutBackCondition(firstClear);
            }, ClearResetWait)) {
            return true;
        }
        session.Send(DungeonRoomPacket.Load(Records));
        logger.Warning("Dark Stream run count of {CharacterId} not stored, no reward", session.CharacterId);
        return false;
    }

    /// <param name="counted">Whether the run took a count of the room (the records changed and need storing).</param>
    private bool CountDarkStreamRun(FieldManager? field, long clearTimestamp, out bool counted) {
        counted = false;
        if (Lobby == null || Metadata == null || UserRecord == null
            || field is not DungeonFieldManager dungeonField || (dungeonField.Lobby ?? dungeonField) != Lobby) {
            return true;
        }
        (DungeonRoomMetadata rewardRoom, int rewardId) = RewardRoom(Metadata);
        DungeonRecord rewardRecord = GetRecord(rewardId);
        if (!DungeonRoomRules.HasCountLeft(rewardRecord, rewardRoom.Reward.Count, rewardRoom.Reward.SubRewardCount, clearTimestamp,
                ExtraRewardCount(rewardId))) {
            return false;
        }
        UpdateUnionRecord(rewardRecord, rewardRoom, clearTimestamp);
        UpdateDungeonRecord(GetRecord(Metadata.Id), Metadata, clearTimestamp);
        counted = true;
        return true;
    }

    /// <param name="withRookie">Another player of the clear played the room as a rookie.</param>
    /// <param name="holdMs">How long the result's packet waits (DungeonRoomRules.ResultHoldMs); the rewards do not.</param>
    public void CompleteDungeon(long clearTimestamp, bool withRookie = false, long? endTick = null, int holdMs = 0) {
        if (Lobby == null || Metadata == null || UserRecord == null) {
            return;
        }
        DungeonRoomRewardMetadata metadata = Metadata.Reward;
        // The result's own state and end, not the room's: a room that takes several results can have a later one by the
        // time a player who was loading gets this one.
        UserRecord.IsDungeonSuccess = true;
        UserRecord.TotalSeconds = (int) ((endTick ?? Lobby.DungeonRoomRecord.EndTick) - Lobby.DungeonRoomRecord.StartTick) / 1000;

        // The order KMS2 sends a clear in: the room records, the reward notice, the result, and only then what the
        // result names (meso, exp with its prestige exp, items, a helper's items, then the weekly reward's meso, exp
        // and items). The client's reader (OnRewardPacket) only stores the result, so either order works; this one is KMS2's.
        // One result's rewards: a room whose script ends it more than once (the Colosseum's loop) starts each
        // result anew, so a later end with no count left shows no earlier lines and fires no reward condition.
        UserRecord.ClearResult();
        List<Action> grants = [];
        GameSession.ConditionMark firstClear = session.MarkCondition(ConditionType.dungeon_first_clear);
        Dictionary<int, DungeonRecord> before = CopyRecords();
        var pay = new StoredPay(session);
        CalculateRewards(clearTimestamp, withRookie, grants, pay);
        Dictionary<int, DungeonRecord> counted = CopyRecords();
        // The counts this clear took (the room's, its reward room's, the helper room's) and all it pays (the mesos, the
        // exp and the items of the room, the rounds, the helper and the weekly step) are one store: the items had a store
        // each after the counts', so a crash in between kept the counts taken without them. A refused store gives
        // nothing: the counts go back as they were, and the result names no reward. A first clear the counting reported
        // goes back with them (the next clear is the first again); a trophy grade or a quest it completed stays.
        // The grants tell the pay and put the stored items into the bag.
        // The store waits for a reset being stored (ClearResetWait) rather than refuse the clear: the dungeon field's
        // thread holds only the room's party, and a reset is stored in 1 to 5 s (30 s at most, its command timeout).
        if (!pay.Store(
                db => db.SaveDungeonRecords(session.AccountId, session.CharacterId, accountRooms, Records.Values.ToArray()),
                undo: () => {
                    UndoClear(before, counted);
                    session.PutBackCondition(firstClear);
                }, ClearResetWait)) {
            logger.Error("Dungeon {DungeonId}: the clear's records of {CharacterId} not stored, no reward given", Metadata.Id, session.CharacterId);
            grants.Clear();
            UserRecord.ClearResult();
            session.Send(DungeonRoomPacket.Load(Records));
        }
        // A clear can open a room that needs it (a cleared dungeon, enter state 16): the client keeps the table the
        // server sends (FieldEntrance result 0, CSceneStateGame::OnFieldEntrance, scenestategame.cpp:2366).
        UpdateDungeonEnterLimit();
        if (UserRecord.IsDungeonSuccess) {
            UpdateRankScore(clearTimestamp);
            KeepGlobalScore(clearTimestamp);
        }
        if (UserRecord.Flag.HasFlag(DungeonBonusFlag.Clear)) {
            session.Send(DungeonRoomPacket.Modify(DungeonRoomModify.GiveReward));
            // A guild raid room's clear counts for the member's guild raid record (Guild 37). Chosen here: only a
            // clear that gave the clear reward counts, so a limitReward room's clears past its reward count do not.
            // The result's guild lines show the fund and exp the clear adds to the guild (GuildManager.RaidClearGain).
            if (Metadata.GroupType == DungeonGroupType.guildRaid && session.Guild.RaidClear(Lobby.DungeonId) != null) {
                (int fund, int exp) = session.Guild.RaidClearGain(Lobby.DungeonId);
                UserRecord.Rewards[DungeonRewardType.GuildFund] = fund;
                UserRecord.Rewards[DungeonRewardType.GuildExp] = exp;
            }
        }

        UserRecord.WithParty = InParty();
        SendResult(UserRecord, holdMs);
        session.Quest.MarkDungeonResult();
        foreach (Action grant in grants) {
            grant();
        }
    }

    // A failed run's result: the reward window with the fail title, its time under the fail-time label and no
    // reward. A fail's closing photo opens that window when it closes (UIDungeonClosingPhotoDialog vfunc_67,
    // uidungeonclosingphotodialog.cpp:226, opens 20217 = UIDungeonRewardDialog); without this packet the window
    // keeps its defaults (the Clear Time text "time", 0 mesos and exp, the guild rows). OnRewardPacket
    // (uidungeonrewarddialog.cpp:557) reads the win flag first and shows s_dungeon_reward_title_fail and
    // s_dungeon_reward_fail_time when it is false.
    public void FailDungeon(long? endTick = null, int holdMs = 0) {
        if (Lobby == null || Metadata == null || UserRecord == null) {
            return;
        }
        UserRecord.IsDungeonSuccess = false;
        UserRecord.TotalSeconds = (int) ((endTick ?? Lobby.DungeonRoomRecord.EndTick) - Lobby.DungeonRoomRecord.StartTick) / 1000;
        UserRecord.WithParty = InParty();
        KeepGlobalScore(DateTime.Now.ToEpochSeconds());
        SendResult(UserRecord, holdMs);
        session.Quest.MarkDungeonResult();
    }

    // A result whose closing photo is still shown (DungeonRoomRules.ResultHoldMs). Only its packet waits: everything it
    // names is stored and given already. Written at the result, as a later one of the same room starts the record anew.
    private sealed record HeldResult(ByteWriter Packet, long DueTick);
    private HeldResult? heldResult;

    private void SendResult(DungeonUserRecord record, int holdMs) {
        SendHeldResult();
        ByteWriter packet = DungeonRewardPacket.Dungeon(record);
        if (holdMs <= 0) {
            session.Send(packet);
            return;
        }
        Volatile.Write(ref heldResult, new HeldResult(packet, Environment.TickCount64 + holdMs));
    }

    /// <summary>
    /// Sends the result that waits for its closing photo, once. With a tick only when it is due (the dungeon field's
    /// update); without one at once: before the player leaves the field by any way, and before the room's next result.
    /// </summary>
    public void SendHeldResult(long? tick = null) {
        HeldResult? held = Volatile.Read(ref heldResult);
        if (held == null || tick < held.DueTick || Interlocked.CompareExchange(ref heldResult, null, held) != held) {
            return;
        }
        session.Send(held.Packet);
    }

    // Global mode: every result, a fail's too, counts for the scores of the room's record. The room window shows the best
    // score of the week for any room with missions (UIDungeonRoomRankPanel::Refresh, uidungeonroomdialog.cpp), not only
    // for a season rank room. The recorded global sessions show the rule: before each result one update of the room's
    // record, with the best score of all, and the best score of a week that ends on the season's day (Friday 00:00); a
    // room without a score has -1 for both and gets the week's end all the same. The five recorded fails name the best
    // score before the run and the run's own (2500 and 1000), and their room is not one clear more. A fail counts for no
    // rank condition and mails no rank reward: nothing recorded shows either.
    private void KeepGlobalScore(long now) {
        if (!ClientVersion.IsGms2 || Metadata == null || UserRecord == null) {
            return;
        }
        DungeonRecord record = GetRecord(Metadata.Id);
        int rankTableId = DungeonScoreRules.RankTableId(Metadata.RankTableId, Metadata.GroupType);
        bool ranked = session.TableMetadata.DungeonConfigTable.MissionRanks.TryGetValue(rankTableId, out DungeonMissionRankMetadata? rankTable);
        if (!UserRecord.IsDungeonSuccess || !ranked) { // else UpdateRankScore did it
            UserRecord.HighestScore = record.LifetimeRecord;
            UserRecord.Score = rankTable == null || UserRecord.Missions.Count == 0
                ? -1 : DungeonScoreRules.RunScore(UserRecord.Missions.Values.Select(mission => mission.Score), rankTable.MaxScore);
            DungeonScoreRules.ApplyLifetime(record, (short) UserRecord.Score);
        }

        DateTime time = now.FromEpochSeconds();
        DungeonSeasonTable.Entry? season = session.TableMetadata.DungeonSeasonTable.Current(time);
        if (season != null) {
            DateTime expiry = DungeonScoreRules.SeasonExpiry(time, season.DayOfWeeks, season.StartTime.TimeOfDay, season.EndTime);
            lock (seasonMailLock) {
                MailSeasonRewardsLocked(); // an ended week of a season rank room first, as at a clear
                DungeonScoreRules.ApplySeason(record, (short) UserRecord.Score, now, expiry.ToEpochSeconds());
            }
        }
        session.Send(DungeonRoomPacket.Update(record));
    }

    // The result's party flag: the reward window shows its leave-party button only when it is set
    // (UIDungeonRewardDialog::OnRewardPacket reads it after the room, uidungeonrewarddialog.cpp:562, shown at :637);
    // the button sends Party 3 and DungeonReward 6 (OnPartyLeaveButton, :416). Set for a player in a party when the
    // result is sent. A party of one is none to the client (CPartyManager::IsInParty is more than one member) and it
    // shows none, so there is nothing to leave.
    private bool InParty() => session.Party?.Party is { Members.Count: > 1 };

    // The rank score of a clear (DungeonScoreRules), on every clear of a room with a rank table, whether or not
    // the clear still had a reward count left: LifetimeRecord keeps the best score, and in a season rank room
    // CurrentRecord keeps the best score of the season week, its expiry in CooldownTimestamp (the long the client
    // reads as the expiry of that timed value, DungeonRecord m_68).
    private void UpdateRankScore(long clearTimeStamp) {
        if (Metadata == null || UserRecord == null) {
            return;
        }
        int rankTableId = DungeonScoreRules.RankTableId(Metadata.RankTableId, Metadata.GroupType);
        if (rankTableId == 0 || !session.TableMetadata.DungeonConfigTable.MissionRanks.TryGetValue(rankTableId, out DungeonMissionRankMetadata? rankTable)) {
            return;
        }

        // A clear of a room with a rank table: the room id is the code (93000174 "Clear the "Duel on the Deck"
        // Fortress Rumble", 24091005). The client groups the type with dungeon_rank (conditionutil.cpp 0xc1, 0x2a).
        session.ConditionUpdate(ConditionType.dungeon_rank_clear, codeLong: Metadata.Id);

        DungeonRecord record = GetRecord(Metadata.Id);
        // A room without missions has no score: the result keeps Score -1, and the best score stays as it was. The
        // reward window shows its rank panel only for a run whose missions have a maximum score
        // (UIDungeonRewardDialog::OnLoadComplete, uidungeonrewarddialog.cpp:333), and retail evidence sends -1 for
        // every clear of such a room (normal rooms 20005001, 21002001, 25004001 and others). The rank conditions
        // name mission rooms only, so they are not counted for it. A season rank room, or a room with a season rank
        // reward, still takes its score: its season week is kept (and an ended week mailed) at the clear.
        bool seasonRankRoom = DungeonScoreRules.IsSeasonRankRoom(Metadata.GroupType, Metadata.Limit.MinLevel,
            session.ServerTableMetadata.ConstantsTable.DungeonSeasonRankMinLevel);
        if (UserRecord.Missions.Count == 0 && !seasonRankRoom && Metadata.Reward.SeasonRankRewardId == 0) {
            UserRecord.HighestScore = record.LifetimeRecord;
            return;
        }
        short score = DungeonScoreRules.RunScore(UserRecord.Missions.Values.Select(mission => mission.Score), rankTable.MaxScore);
        // The result dialog's score fields: the best before this clear and the run's (new record when it is higher).
        UserRecord.HighestScore = record.LifetimeRecord;
        UserRecord.Score = score;
        DungeonScoreRules.ApplyLifetime(record, score);
        // The clear's rank counts for dungeon_rank: the room is the code and the rank (0 F to 5 S+) must reach the
        // target (22210001 "Earn S+ Rank" 5, 22210045 "Earn A rank" 3, 93000173 "Spar with" the captain 0).
        DungeonMissionRank rank = DungeonScoreRules.Rank(rankTable.Scores, score);
        session.ConditionUpdate(ConditionType.dungeon_rank, targetLong: (long) rank, codeLong: Metadata.Id);

        DateTime clearTime = clearTimeStamp.FromEpochSeconds();
        DungeonSeasonTable.Entry? season = seasonRankRoom || Metadata.Reward.SeasonRankRewardId != 0
            ? session.TableMetadata.DungeonSeasonTable.Current(clearTime) : null;
        if (season != null) {
            DateTime expiry = DungeonScoreRules.SeasonExpiry(clearTime, season.DayOfWeeks, season.StartTime.TimeOfDay, season.EndTime);
            if (seasonRankRoom) {
                // An ended week still in the record is mailed before this clear's score replaces it, under the one
                // lock, so a weekly reset between the two cannot mail this score as the ended week's.
                lock (seasonMailLock) {
                    MailSeasonRewardsLocked();
                    DungeonScoreRules.ApplySeason(record, score, clearTimeStamp, expiry.ToEpochSeconds());
                }
            }
            GiveRankRewards(rank, clearTimeStamp, expiry.ToEpochSeconds());
        }
        if (!ClientVersion.IsGms2) { // KeepGlobalScore sends it with the week's score
            session.Send(DungeonRoomPacket.Update(record));
        }
    }

    // The room's season rank reward (seasonRankRewardID, any room with one; DungeonScoreRules.RankRewardRanks): each
    // rank the clear reaches above the ones given in this season week is mailed with its item and system mail
    // (table/dungeonrankreward.xml), and the reward's count and the week's end go to the client (RoomDungeon 20), whose
    // room panel then marks those ranks given. A rank whose item cannot be made stops there, so it is tried again at
    // the next clear. The count is kept with the player (Unlock), saved with the player's other rows.
    private void GiveRankRewards(DungeonMissionRank rank, long now, long expiry) {
        FieldManager? field = session.Field;
        if (Metadata == null || field == null || Metadata.Reward.SeasonRankRewardId == 0
            || !session.TableMetadata.DungeonRankRewardTable.Entries.TryGetValue(Metadata.Reward.SeasonRankRewardId, out DungeonRankRewardTable.Entry? entry)
            || entry.Items.Length == 0) {
            return;
        }
        RankRewards.TryGetValue(entry.Id, out DungeonRankReward? reward);
        int maxRank = entry.Items.Max(item => item.Rank);
        int given = -1;
        List<(Item Item, int SystemMailId)> mails = [];
        foreach (int next in DungeonScoreRules.RankRewardRanks(reward?.RankClaimed ?? 0, reward?.ExpiryTimestamp ?? 0, now, rank, maxRank)) {
            DungeonRankRewardTable.Entry.Item? item = entry.Items.FirstOrDefault(item => item.Rank == next);
            if (item != null && item.ItemId != 0) {
                Item? made = MakeRewardItem(field, item.ItemId, -1, 1, item.SystemMailId);
                if (made == null) {
                    break;
                }
                mails.Add((made, item.SystemMailId));
            }
            given = next;
        }
        if (given < 0) {
            return;
        }

        // The mails and the ranks given are stored together (the ranks with the player's unlock row): mails stored
        // before the count let a crash in between mail the same ranks again at the next clear. The count goes into
        // memory inside the store, under the account lock, so a session save in between does not write the old one;
        // a refused store puts the old one back and mails nothing (tried again at the next clear).
        var claimed = new DungeonRankReward(entry.Id) {
            RankClaimed = given,
            ExpiryTimestamp = expiry,
        };
        List<Mail> stored = [];
        if (!session.TrySavePurchase(db => {
            RankRewards[entry.Id] = claimed;
            if (!db.SaveDungeonRankRewards(session.Player)) {
                return false;
            }
            foreach ((Item item, int systemMailId) in mails) {
                Mail? mail = StoreRewardMail(db, item, systemMailId);
                if (mail == null) {
                    return false;
                }
                stored.Add(mail);
            }
            return true;
        }, undo: () => {
            if (reward != null) {
                RankRewards[entry.Id] = reward;
            } else {
                RankRewards.Remove(entry.Id);
            }
        })) {
            logger.Error("Rank reward {RewardId} rank {Rank} not stored for {CharacterId}", entry.Id, given, session.CharacterId);
            return;
        }
        foreach (Mail mail in stored) {
            NotifyMail(mail);
        }
        session.Send(DungeonRoomPacket.RankReward(claimed));
    }

    // grants: what gives the rewards the record names, run after the result is sent. pay: the mesos, exp and items among them,
    // stored with the records; their grants only tell them and put the items into the bag.
    private void CalculateRewards(long clearTimeStamp, bool withRookie, List<Action> grants, StoredPay pay) {
        if (Lobby == null || Metadata == null || UserRecord == null) {
            return;
        }
        DungeonRecord record = GetRecord(Metadata.Id);
        // Tested on the record the player entered with, before this clear counts.
        bool helper = withRookie && CanClaimHelperReward(Metadata.Id);
        List<int> rewardIds = [];
        List<int> roundRewardIds = [];

        if (Metadata.Reward.UnionRewardId > 0) {
            if (!session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(Metadata.Reward.UnionRewardId, out DungeonRoomMetadata? unionMetadata)) {
                return;
            }
            DungeonRecord unionRecord = GetRecord(Metadata.Reward.UnionRewardId);
            int weeklyBefore = GetWeeklyClearCount(unionRecord);
            // A clear counts while the record has a count left, as the client tells (HasCountLeft): a room without a
            // subRewardCount has no daily limit (the Colosseum and most rooms).
            if (DungeonRoomRules.HasCountLeft(unionRecord, unionMetadata.Reward.Count, unionMetadata.Reward.SubRewardCount, clearTimeStamp,
                    ExtraRewardCount(Metadata.Reward.UnionRewardId))) {
                UpdateUnionRecord(unionRecord, unionMetadata, clearTimeStamp);
                UserRecord.Flag |= DungeonBonusFlag.Clear;
            }

            // Only a clear that counted gives its step: one past the cap left the count, and gave the step again.
            if (DungeonRoomRules.UnitedWeeklyStep(session.TableMetadata.DungeonConfigTable.UnitedWeeklyRewards, weeklyBefore,
                    GetWeeklyClearCount(unionRecord)) is { } rewardId) {
                UserRecord.Flag |= DungeonBonusFlag.UnitedWeekly;
                rewardIds.Add(rewardId);
            }

            UpdateDungeonRecord(record, Metadata, clearTimeStamp);

        } else {
            // The rounds the period counted before this clear (the Colosseum keeps its rounds as the reward count).
            int roundsBefore = RewardCount(record, clearTimeStamp);
            // A Colosseum run that adds no round to the period's count is no counted clear: it pays no round, and no
            // clear flag (prestige, event boxes, dungeon_reward), as each round is paid once per period.
            bool addsRounds = Metadata.GroupType != DungeonGroupType.colosseum || UserRecord.Round > roundsBefore;
            if (addsRounds && DungeonRoomRules.HasCountLeft(record, Metadata.Reward.Count, Metadata.Reward.SubRewardCount, clearTimeStamp, ExtraRewardCount(Metadata.Id))) {
                UpdateUnionRecord(record, Metadata, clearTimeStamp);
                UpdateDungeonRecord(record, Metadata, clearTimeStamp);
                UserRecord.Flag |= DungeonBonusFlag.Clear;
                // A room with rounds (dungeonrounddata.xml; in KR only the Colosseum 24096001) gives the reward row of
                // every round the clear added to the period's count, at the room's level, as the room window
                // previews them (uidungeonroomdialog.cpp:1015). The room has no exp, meso or box of its own, so
                // these were its only rewards and none was given.
                if (Metadata.GroupType == DungeonGroupType.colosseum
                    && session.TableMetadata.DungeonRoundDataTable.Entries.TryGetValue(Metadata.RoundId, out DungeonRoundMetadata[]? rounds)) {
                    roundRewardIds = DungeonRoomRules.RoundRewardIds(rounds, roundsBefore, UserRecord.Round);
                }
            }
        }

        List<Action> helperGrants = [];
        if (helper) {
            GiveHelperReward(clearTimeStamp, helperGrants, pay);
        }

        if (UserRecord.Flag.HasFlag(DungeonBonusFlag.Clear)) {
            GetClearDungeonRewards();
            // "Collect a reward from any dungeon" (70700002): a clear that still had a reward count left. The dungeon room
            // goes along as the code; the rows that name a dungeon match it by room id / 1000 (ConditionUtil).
            // The same reward by the room's group type (dungeon_reward_group: 70700006 code 1 normal, 89000215 code 2
            // raid, 70700061 code 9 item, 70700003 code 10 vip). With the grants: only a clear whose counts are stored.
            int dungeonId = Lobby.DungeonId;
            DungeonGroupType groupType = Metadata.GroupType;
            grants.Add(() => {
                session.ConditionUpdate(ConditionType.dungeon_reward, codeLong: dungeonId);
                session.ConditionUpdate(ConditionType.dungeon_reward_group, codeLong: (long) groupType);
            });
        }

        // Chosen here: the helper boxes' items after the room's and before the weekly reward.
        grants.AddRange(helperGrants);

        foreach (int rewardId in rewardIds) {
            // The weekly step reward: its exp and meso carry the weekly message code (1146), as in KMS2.
            (RewardRecord rewardRecord, Action give) = session.PrepareRewardContent(rewardId, ExpMessageCode.dungeonUnitedWeekly, pay: pay);
            UserRecord.Add(rewardRecord);
            grants.Add(give);
        }

        return;

        void GetClearDungeonRewards() {
            DungeonRoomRewardMetadata rewardMetadata = Metadata!.Reward;
            int exp = (int) rewardMetadata.Exp;
            if (rewardMetadata.ExpRate > 0f) {
                exp = (int) (rewardMetadata.Exp * rewardMetadata.ExpRate);
            }
            int meso = (int) rewardMetadata.Meso;
            // The score bonus is part of the clear's meso (chosen here), so the events and the rate below raise it too.
            if (rewardMetadata.ScoreBonusId > 0
                && session.ServerTableMetadata.DungeonScoreBonusTable.Entries.TryGetValue(rewardMetadata.ScoreBonusId, out DungeonScoreBonusTable.Step[]? steps)) {
                meso = (int) Math.Min(meso + DungeonRoomRules.ScoreBonusMeso(steps, Lobby.DungeonRoomRecord.BoardScore), int.MaxValue);
            }
            // The running DungeonBonusReward events for the room or its group: more exp and meso, the boxes
            // rolled again, the events' own boxes, and the result dialog's event line (DungeonBonusFlag.Event).
            DungeonBonusReward? bonus = EventSaleRules.DungeonBonus(
                session.FindEvent(GameEventType.DungeonBonusReward).Select(gameEvent => gameEvent.Metadata.Data).OfType<DungeonBonusReward>(),
                Metadata.Id, Metadata.GroupType);
            if (bonus != null) {
                exp = (int) Math.Min((long) exp + EventSaleRules.DungeonBonusAmount(exp, bonus.ExpRate), int.MaxValue);
                meso = (int) Math.Min((long) meso + EventSaleRules.DungeonBonusAmount(meso, bonus.MesoRate), int.MaxValue);
                UserRecord.Flag |= DungeonBonusFlag.Event;
            }
            // The dungeon meso rate (SpecialAttribute.DungeonRewardMeso) raises the clear's meso, event bonus included;
            // the result dialog names the raised amount.
            meso = KillRate.Apply(meso, session.Player.Stats.Values[SpecialAttribute.DungeonRewardMeso].Multiplier());
            UserRecord.Rewards[DungeonRewardType.Exp] = exp;
            UserRecord.Rewards[DungeonRewardType.Meso] = meso;
            // The clear's prestige exp: the dialog names the table's amount, as KMS2 sends it whatever the character
            // gets (less past the daily amount, none below the prestige start level). It is given with the exp,
            // which carries the dungeon message code (1085) and so the dungeonClear prestige type. KMS2 sends the
            // meso first, with the same code.
            session.ServerTableMetadata.PrestigeExpTable.Entries.TryGetValue(ExpType.dungeonClear, out long prestige);
            UserRecord.Rewards[DungeonRewardType.Prestige] = (int) Math.Min(prestige, int.MaxValue);
            grants.Add(pay.Mesos(meso, ExpMessageCode.dungeonRelative));
            grants.Add(pay.Exp(exp, ExpMessageCode.dungeonRelative));

            ICollection<Item> items = [];
            // Each box is rolled for the player as an opened item box is (drop count, smart drop by job, gender, level):
            // a room box such as 21001001 holds every job's gear, and gave all 55 entries at once unrolled. A global
            // box (the room's box 10) gets the player too: ItemDropTable::Drop gives DropGlobal the same context, which
            // leaves out gear recommended only for other jobs.
            IEnumerable<int> boxIds = DungeonRoomRules.ClearDropBoxIds(rewardMetadata).ToArray();
            if (bonus != null) {
                // The room's boxes once more per roll of the bonus, then the bonus' own boxes once.
                boxIds = Enumerable.Repeat(boxIds, 1 + bonus.ItemRolls).SelectMany(ids => ids).Concat(bonus.DropBoxIds).ToArray();
            }
            foreach (int boxId in boxIds) {
                items = items.Concat(Lobby.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, boxId)).ToList();
                items = items.Concat(Lobby.ItemDrop.GetGlobalDropItems(boxId, Metadata.Level, session)).ToList();
            }

            foreach (Item item in items) {
                UserRecord.RewardItems.Add(item);
                grants.Add(pay.Item(item));
            }

            // The round rewards go into the clear's own reward lines, after the room's (chosen here: KMS2 has no
            // Colosseum clear on record).
            foreach (int roundRewardId in roundRewardIds) {
                (RewardRecord round, Action give) = session.PrepareRewardContent(roundRewardId, ExpMessageCode.dungeonRelative, Metadata.Level, pay);
                UserRecord.Rewards[DungeonRewardType.Exp] = (int) Math.Min(UserRecord.Rewards[DungeonRewardType.Exp] + round.Exp, int.MaxValue);
                UserRecord.Rewards[DungeonRewardType.Meso] = (int) Math.Min(UserRecord.Rewards[DungeonRewardType.Meso] + round.Meso, int.MaxValue);
                foreach (RewardItem item in round.Items) {
                    UserRecord.RewardItems.Add(item);
                }
                grants.Add(give);
            }
        }
    }

    /// <summary>
    /// A dungeon reward pouch (item function OpenDungeonItemBox, @0x140d24e70): the room it names, when the room
    /// exists and its reward room's record has a count left as the client asks it (PouchHasCountLeft); else null.
    /// The client asks the same before its confirm box (s_msg_dungeon_item_open_dungeon_count when none is left).
    /// </summary>
    public DungeonRoomMetadata? RewardPouchRoom(string parameters) {
        if (!session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(DungeonRoomRules.PouchRoomId(parameters), out DungeonRoomMetadata? metadata)) {
            return null;
        }
        (DungeonRoomMetadata rewardRoom, int rewardId) = RewardRoom(metadata);
        Records.TryGetValue(rewardId, out DungeonRecord? record);
        return DungeonRoomRules.PouchHasCountLeft(record, rewardRoom.Reward.Count, DateTime.Now.ToEpochSeconds()) ? metadata : null;
    }

    /// <summary>
    /// Opens the pouch of a room RewardPouchRoom gave: one reward count of its reward room is used (the confirm
    /// text s_msg_item_open_dungeon_item_box: one dungeon reward is used up, the items go to the mailbox when the
    /// bag is full) and the room's clear boxes are rolled for the player as a clear rolls them. Chosen here: the
    /// count is taken as a clear takes it (the period starts anew once over); the daily count (UnionSubClears, which
    /// decides a real clear's daily clear bonus) is left alone, as the client asks only the period count; and
    /// the pouch gives the boxes only, not the clear's exp and meso; the record goes out as after a clear.
    /// The boxes are rolled first, then the pouch used, the count and the items' rows are stored in one transaction. A
    /// refused store gives nothing, and the pouch and the count stay.
    /// </summary>
    public ICollection<Item> OpenRewardPouch(DungeonRoomMetadata metadata, FieldManager field, long pouchUid) {
        // Before the count is raised in memory: a roll that throws leaves it as it is.
        List<Item> items = [];
        foreach (int boxId in DungeonRoomRules.ClearDropBoxIds(metadata.Reward)) {
            items.AddRange(field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, boxId));
            items.AddRange(field.ItemDrop.GetGlobalDropItems(boxId, metadata.Level, session));
        }

        (DungeonRoomMetadata rewardRoom, int rewardId) = RewardRoom(metadata);
        Dictionary<int, DungeonRecord> before = CopyRecords();
        DungeonRecord record = GetRecord(rewardId);
        DateTime now = DateTime.Now;
        long nowSeconds = now.ToEpochSeconds();
        if (nowSeconds >= record.UnionCooldownTimestamp) {
            record.UnionCooldownTimestamp = GetCooldownTime(rewardRoom.CooldownType, rewardRoom.CooldownValue, now);
            record.UnionClears = 0;
            record.ExtraSubClears = 0;
        }
        record.UnionClears++;
        Dictionary<int, DungeonRecord> counted = CopyRecords();
        // One transaction for the pouch used, the count and the rewards' rows. Before, each had a store of its own, so a
        // crash or a failed write in between lost the rewards with the pouch used.
        StoredGift? gift = StoredGift.Store(session, items, out bool resetRunning, [(pouchUid, 1)],
            alsoSave: WriteRecords, undo: () => UndoClear(before, counted), writeBack: db => WriteBackRecords(db, record));
        if (gift == null) {
            // A reset being stored refuses it for a moment, which is no failure: the player can use the pouch again.
            logger.Write(resetRunning ? LogEventLevel.Information : LogEventLevel.Error,
                "Dungeon {DungeonId}: the reward pouch of {CharacterId} not stored as used, no reward given", metadata.Id, session.CharacterId);
            session.Send(DungeonRoomPacket.Load(Records));
            return [];
        }
        session.Send(DungeonRoomPacket.Update(record));
        gift.Hand();
        return items;
    }

    // The helper reward of a veteran who cleared with a rookie: one count of room 1003's record while it has one
    // left, the result dialog's helper line (DungeonBonusFlag.Helper, s_dungeon_reward_dungeon_helper), the items of
    // the room's helper boxes, and the reward notice (Modify GiveDungeonHelperReward, RewardNotice kind 2).
    private void GiveHelperReward(long clearTimeStamp, List<Action> grants, StoredPay pay) {
        if (Lobby == null || Metadata == null || UserRecord == null
            || !session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(HelperRewardRoomId, out DungeonRoomMetadata? helperRoom)) {
            return;
        }
        Records.TryGetValue(HelperRewardRoomId, out DungeonRecord? existing);
        if (!DungeonRoomRules.HasCountLeft(existing, helperRoom.Reward.Count, helperRoom.Reward.SubRewardCount, clearTimeStamp)) {
            return;
        }

        DungeonRecord record = GetRecord(HelperRewardRoomId);
        DateTime clearTime = clearTimeStamp.FromEpochSeconds();
        if (clearTimeStamp >= record.UnionCooldownTimestamp) {
            record.UnionCooldownTimestamp = GetCooldownTime(helperRoom.CooldownType, helperRoom.CooldownValue, clearTime);
            record.UnionClears = 0;
            record.ExtraSubClears = 0;
        }
        if (clearTimeStamp >= record.UnionSubCooldownTimestamp) {
            record.UnionSubCooldownTimestamp = new DateTime(clearTime.Year, clearTime.Month, clearTime.Day).AddDays(1).ToEpochSeconds();
            record.UnionSubClears = 0;
        }
        record.UnionClears++;
        record.UnionSubClears++;
        UserRecord.Flag |= DungeonBonusFlag.Helper;

        // The boxes once, and once more per bonus of the running FindDungeonHelperBonus events.
        int times = EventSaleRules.HelperRewardTimes(session.FindEvent(GameEventType.FindDungeonHelperBonus)
            .Select(gameEvent => gameEvent.Metadata.Data is FindDungeonHelperBonus bonus ? bonus.Bonus : 0));
        foreach (int boxId in Enumerable.Repeat(Metadata.HelperRewardDropBoxIds ?? [], times).SelectMany(ids => ids)) {
            foreach (Item item in Lobby.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, boxId).Concat(Lobby.ItemDrop.GetGlobalDropItems(boxId, Metadata.Level, session))) {
                UserRecord.RewardItems.Add(item);
                grants.Add(pay.Item(item));
            }
        }
        // Told after the clear is stored, with the other grants.
        int dungeonId = Lobby.DungeonId;
        grants.Add(() => {
            session.Send(DungeonRoomPacket.Update(record));
            session.Send(DungeonRoomPacket.Modify(DungeonRoomModify.GiveDungeonHelperReward, dungeonId));
        });
    }

    // Whether the player may enter the room: a limitEnter room only while its reward record has a count left.
    public bool HasEnterCountLeft(DungeonRoomMetadata metadata) {
        if (!metadata.LimitEnter) {
            return true;
        }
        (DungeonRoomMetadata rewardRoom, int rewardId) = RewardRoom(metadata);
        Records.TryGetValue(rewardId, out DungeonRecord? rewardRecord);
        return DungeonRoomRules.HasCountLeft(rewardRecord, rewardRoom.Reward.Count, rewardRoom.Reward.SubRewardCount, DateTime.Now.ToEpochSeconds(), ExtraRewardCount(rewardId));
    }

    // The room whose record and coupon count the rewards: the unionRewardID room if it is set (DungeonRoom::GetCoupon,
    // DungeonRoomInfo::GetRewardRoom), else the room itself.
    private (DungeonRoomMetadata Room, int Id) RewardRoom(DungeonRoomMetadata metadata) {
        int rewardId = metadata.Reward.UnionRewardId != 0 ? metadata.Reward.UnionRewardId : metadata.Id;
        return (session.TableMetadata.DungeonRoomTable.Entries.GetValueOrDefault(rewardId, metadata), rewardId);
    }

    /// <summary>
    /// RoomDungeon mode 8 (UIDungeonRoomInfo::OnUseExtraRewardItem, uidungeonroomdialog.cpp:1502): one more reward
    /// count of the dungeon's reward room, paid with its coupon's ticket items.
    /// </summary>
    public void AddExtraRewardCount(int dungeonId) {
        if (!session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(dungeonId, out DungeonRoomMetadata? metadata)) {
            session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_room_dungeon_reward_CantUseExtraReward, dungeonId));
            return;
        }
        (DungeonRoomMetadata rewardRoom, int rewardId) = RewardRoom(metadata);
        BuyExtraRewardCount(rewardRoom, rewardId);
    }

    // The purchase: the client's errors 5 (no ticket), 7 (at the maximum) and 6 (too few tickets; its nArg is the
    // room id, ShowLackExtraTicket) name the reward room. On success the record goes out (Update, mode 6) with the
    // reward notice for an added count (Modify AddExtraCount, RewardNotice mode 7 kind 3). A purchase in an expired
    // period starts the next one, as a clear would.
    private bool BuyExtraRewardCount(DungeonRoomMetadata rewardRoom, int rewardId) {
        DungeonExtraRewardTicket? ticket = rewardRoom.ExtraRewardTicket;
        Records.TryGetValue(rewardId, out DungeonRecord? existing);
        DateTime now = DateTime.Now;
        int bonus = DungeonRoomRules.BonusCountNow(existing, now.ToEpochSeconds());
        switch (DungeonRoomRules.CanAddExtraReward(ticket, bonus)) {
            case DungeonRoomRules.ExtraRewardVerdict.NoTicket:
                session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_room_dungeon_reward_CantUseExtraReward, rewardId));
                return false;
            case DungeonRoomRules.ExtraRewardVerdict.AtMax:
                session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_room_dungeon_max_reward_count, rewardId));
                return false;
        }

        int cost = DungeonRoomRules.ExtraTicketCost(ticket!, bonus);
        if (session.Item.Inventory.PlanConsume([new IngredientInfo(ticket!.TicketTag, cost)]) is not { } tickets) {
            session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_dungeonRoom_lack_extra_ticket, rewardId));
            return false;
        }

        // The tickets taken and the count they buy are stored together or not at all. Before, the count waited for the
        // session save, so a crash after the tickets' own store left them taken and the count not bought.
        Dictionary<int, DungeonRecord> before = CopyRecords();
        DungeonRecord record = GetRecord(rewardId);
        if (now.ToEpochSeconds() >= record.UnionCooldownTimestamp) {
            record.UnionCooldownTimestamp = GetCooldownTime(rewardRoom.CooldownType, rewardRoom.CooldownValue, now);
            record.UnionClears = 0;
            record.ExtraSubClears = 0;
        }
        record.ExtraSubClears++;
        Dictionary<int, DungeonRecord> bought = CopyRecords();
        if (StoredGift.Store(session, [], tickets, WriteRecords, undo: () => UndoClear(before, bought),
                writeBack: db => WriteBackRecords(db, record)) == null) {
            session.Send(DungeonRoomPacket.Error(DungeonRoomError.s_dungeonRoom_lack_extra_ticket, rewardId));
            return false;
        }
        session.Send(DungeonRoomPacket.Update(record));
        session.Send(DungeonRoomPacket.Modify(DungeonRoomModify.AddExtraCount, rewardId));
        return true;
    }

    private void UpdateUnionRecord(DungeonRecord record, DungeonRoomMetadata metadata, long clearTimeStamp) {
        if (UserRecord == null) {
            return;
        }
        DateTime clearTime = clearTimeStamp.FromEpochSeconds();
        if (record.ClearTimestamp == 0) {
            record.ClearTimestamp = clearTimeStamp;
        }
        DungeonRoomRules.HealCooldown(record, metadata.CooldownType, metadata.CooldownValue, clearTime);
        // The period ends at its end second (the client's DungeonRecord: tNow >= m_expire, dungeonrecord.cpp:128-178).
        if (clearTimeStamp >= record.UnionCooldownTimestamp) {
            record.UnionCooldownTimestamp = GetCooldownTime(metadata.CooldownType, metadata.CooldownValue, clearTime);
            record.UnionClears = 0;
            record.ExtraSubClears = 0;
        }

        if (clearTimeStamp >= record.UnionSubCooldownTimestamp) {
            record.UnionSubCooldownTimestamp = new DateTime(clearTime.Year, clearTime.Month, clearTime.Day).AddDays(1).ToEpochSeconds();
            record.UnionSubClears = 0;
        }

        if (metadata.GroupType == DungeonGroupType.colosseum) {
            // The period's highest round: a shorter new game in the period does not lower it, or a later run would
            // be paid the rounds between again.
            record.UnionClears = (byte) Math.Max(record.UnionClears, UserRecord.Round);
        } else if (record.UnionClears >= metadata.Reward.Count + DungeonRoomRules.BonusCountNow(record, clearTimeStamp)
                   && ExtraReward(record.DungeonId) is { } extra
                   && DungeonRoomRules.UseExtraCount(record, extra.Entry, clearTime, extra.End)) {
            // The room's reward count is used: the clear takes an event count, and the reward stays.
            record.UnionSubClears++;
        } else {
            record.UnionClears++;
            record.UnionSubClears++;
        }

        if (record.UnionSubClears <= metadata.Reward.SubRewardCount) {
            UserRecord.Flag |= DungeonBonusFlag.Clear;
        }
        session.Send(DungeonRoomPacket.Update(record));
    }

    private void UpdateDungeonRecord(DungeonRecord record, DungeonRoomMetadata metadata, long clearTimeStamp, bool updateUnion = false) {
        if (UserRecord == null) {
            return;
        }
        if (record.ClearTimestamp == 0) {
            record.ClearTimestamp = clearTimeStamp;
        }

        if (updateUnion) {
            UpdateUnionRecord(record, metadata, clearTimeStamp);
            return;
        }

        if (metadata.GroupType == DungeonGroupType.colosseum) {
            // The highest round reached: a shorter run does not lower it.
            record.TotalClears = Math.Max(record.TotalClears, UserRecord.Round);
        } else {
            record.TotalClears++;
        }
        // CooldownTimestamp is not the room cooldown: the client reads it as the expiry of CurrentRecord, and
        // nothing on the server read the cooldown written here. UpdateRankScore sets it.
        session.Send(DungeonRoomPacket.Update(record));
        // KMS2 sends the dungeon_first_clear update right after the record update that shows 1 clear.
        if (TrophyReportRules.IsFirstClear(metadata.GroupType, record.TotalClears)) {
            session.ConditionUpdate(ConditionType.dungeon_first_clear, codeLong: record.DungeonId);
        }
    }

    private int GetWeeklyClearCount(DungeonRecord record) {
        if (!session.TableMetadata.DungeonRoomTable.Entries.TryGetValue(record.DungeonId, out DungeonRoomMetadata? metadata)) {
            return 0;
        }

        if (metadata.Reward.UnionRewardId > 0) {
            DungeonRecord unionRecord = GetRecord(metadata.Reward.UnionRewardId);

            if (DateTime.Now.ToEpochSeconds() >= unionRecord.UnionCooldownTimestamp) {
                return 0;
            }
            return unionRecord.UnionClears;
        }

        return RewardCount(record, DateTime.Now.ToEpochSeconds());
    }

    /// <summary>
    /// The rewards a record has taken in its cooldown period (the client's DungeonRecord::GetBonusRewardCount):
    /// none once the period is over. A Colosseum record keeps its rounds cleared here.
    /// </summary>
    public static int RewardCount(DungeonRecord? record, long now) {
        if (record == null || now >= record.UnionCooldownTimestamp) {
            return 0;
        }
        return record.UnionClears;
    }

    /// <summary>The rewards taken from a dungeon room in its period, 0 without a record.</summary>
    public int RewardCount(int dungeonId) {
        Records.TryGetValue(dungeonId, out DungeonRecord? record);
        return RewardCount(record, DateTime.Now.ToEpochSeconds());
    }

    /// <summary>
    /// receivedRewardDungeonID: a reward of the room was taken in its period. completeRewardDungeonID: all were
    /// (no count left by the client's DungeonRecordCli::HasCountLeft, its count against the room's rewardCount).
    /// </summary>
    public static bool RewardCondition(int rewardCount, int roomRewardCount, bool complete) {
        return complete ? rewardCount >= roomRewardCount : rewardCount > 0;
    }

    // The running DungeonExtraReward event count of a reward room, with the event's end.
    private (DungeonExtraReward.Entry Entry, DateTime End)? ExtraReward(int dungeonId) {
        IList<GameEvent> events = session.FindEvent(GameEventType.DungeonExtraReward);
        var found = DungeonRoomRules.ExtraRewardEntry(events
            .Where(gameEvent => gameEvent.Metadata.Data is DungeonExtraReward)
            .Select(gameEvent => (gameEvent.Id, (DungeonExtraReward) gameEvent.Metadata.Data)), dungeonId);
        if (found == null) {
            return null;
        }
        return (found.Value.Entry, events.First(gameEvent => gameEvent.Id == found.Value.EventId).Metadata.EndTime);
    }

    private int ExtraRewardCount(int dungeonId) => ExtraReward(dungeonId)?.Entry.Count ?? 0;

    private static long GetCooldownTime(DungeonCooldownType type, int cooldownValue, DateTime clearTime) {
        return DungeonRoomRules.CooldownEnd(type, cooldownValue, clearTime).ToEpochSeconds();
    }

    public void Reset() {
        if (session.Party.Party == null || session.Party.Party.LeaderCharacterId != session.CharacterId) {
            return;
        }

        // The party's room is the one the leader's "the party has a dungeon" box (RoomDungeon 1) asks to reset. A room
        // already closed (an empty room goes after some minutes) is reset as well: before, its not-exist error kept the
        // party's dungeon set, so the box came back on every try and no other dungeon could be set.
        try {
            FieldResponse response = session.World.Field(new FieldRequest {
                DestroyDungeon = new FieldRequest.Types.DestroyDungeon {
                    RoomId = session.Party.Party.DungeonLobbyRoomId,
                },
            });
            if (!DungeonRoomRules.ResetGoesOn((MigrationError) response.Error)) {
                session.Send(MigrationPacket.GameToGameError((MigrationError) response.Error));
                return;
            }
        } catch (RpcException) {
            session.Send(MigrationPacket.GameToGameError(MigrationError.s_move_err_no_server));
            return;
        }

        var request = new PartyRequest {
            RequestorId = session.CharacterId,
            SetDungeon = new PartyRequest.Types.SetDungeon {
                PartyId = session.Party.Id,
                DungeonId = 0,
                DungeonRoomId = 0,
                Set = false,
            },
        };

        try {
            session.World.Party(request);
        } catch (RpcException) { }

    }

    private DungeonRecord GetRecord(int dungeonId) {
        if (!Records.TryGetValue(dungeonId, out DungeonRecord? record)) {
            Records[dungeonId] = record = new DungeonRecord(dungeonId);
        }
        return record;
    }

    private void MigrateToDungeon() {
        if (Metadata == null) {
            logger.Error("Dungeon metadata is null, cannot migrate to dungeon");
            return;
        }

        if (!session.MoveSettled()) {
            return;
        }

        // The room is on the instanced Game server when the server has one (World RoomChannel); the way back is
        // to this channel. Saved with the move.
        Character character = session.Player.Value.Character;
        short returnBefore = character.ReturnChannel;
        void Undo() => character.ReturnChannel = returnBefore;
        character.ReturnChannel = InstancedGameRules.ReturnChannelOnEntry(GameServer.InstancedContent, character.Channel, character.ReturnChannel);
        // A save that did not store refuses the move (GameSession.MigrationSave).
        (int lobbyFieldId, int lobbyRoomId) = (Metadata.LobbyFieldId, LobbyRoomId);
        session.SaveForMove(Undo, stored: () => MoveToLobby(lobbyFieldId, lobbyRoomId, Undo),
            refused: () => session.Send(MigrationPacket.GameToGameError(session.MoveSaveError)));
    }

    private void MoveToLobby(int lobbyFieldId, int lobbyRoomId, Action undo) {
        try {
            var request = new MigrateOutRequest {
                AccountId = session.AccountId,
                CharacterId = session.CharacterId,
                MachineId = session.MachineId.ToString(),
                Server = Server.World.Service.Server.Game,
                MapId = lobbyFieldId,
                RoomId = lobbyRoomId,
                // To the instanced Game server, where the World made the room; a World without one picks as before.
                InstancedContent = true,
                Type = MigrationType.Dungeon,
                PetUid = session.SummonedPetUid,
                PetAttackOff = session.PetAttackOff,
            };

            MigrateOutResponse response = session.World.MigrateOut(request);
            if (!PlayerWarpUtil.TryEndpoint(response.IpAddress, response.Port, out IPEndPoint? endpoint)) {
                logger.Error("{Where}: the World server answered with the address '{Address}' port {Port} for character {CharacterId}", "Dungeon lobby", response.IpAddress, response.Port, session.CharacterId);
                undo();
                session.MigrationRefused();
                session.Send(MigrationPacket.GameToGameError(MigrationError.s_move_err_default));
                return;
            }
            session.Send(MigrationPacket.GameToGame(endpoint, response.Token, lobbyFieldId));
            session.State = SessionState.ChangeMap;
            session.LeaveServer();
        } catch (RpcException ex) {
            // A refused move (the client shows its move error box, CNetworkService::OnGameToGame) leaves the player
            // where they stand, as GameSession.Migrate does; it used to end the connection.
            logger.Warning("Move of character {CharacterId} to the dungeon lobby {MapId} refused by the World server: {Status}", session.CharacterId, lobbyFieldId, ex.StatusCode);
            undo();
            session.MigrationRefused();
            session.Send(MigrationPacket.GameToGameError(GameSession.MoveRefusedError(ex.StatusCode)));
        }
    }

    private static void CopyAccountCounts(DungeonRecord account, DungeonRecord record) {
        record.UnionClears = account.UnionClears;
        record.UnionSubClears = account.UnionSubClears;
        record.ExtraSubClears = account.ExtraSubClears;
        record.ExtraClears = account.ExtraClears;
        record.UnionCooldownTimestamp = account.UnionCooldownTimestamp;
        record.UnionSubCooldownTimestamp = account.UnionSubCooldownTimestamp;
        record.ExtraCooldownTimestamp = account.ExtraCooldownTimestamp;
    }

    // The records as they are, to take back what a refused clear store changed (UndoClear).
    private Dictionary<int, DungeonRecord> CopyRecords() => Records.ToDictionary(pair => pair.Key, pair => {
        var copy = new DungeonRecord(pair.Key);
        CopyRecord(pair.Value, copy);
        return copy;
    });

    private bool WriteRecords(GameStorage.Request db) =>
        db.SaveDungeonRecords(session.AccountId, session.CharacterId, accountRooms, Records.Values.ToArray());

    // After UndoClear, for a store given up after its commit. A record the store made is gone from memory again; its
    // row is written with nothing counted, as no row reads.
    private bool WriteBackRecords(GameStorage.Request db, DungeonRecord changed) =>
        WriteRecords(db) && (Records.ContainsKey(changed.DungeonId)
            || db.SaveDungeonRecords(session.AccountId, session.CharacterId, accountRooms, new DungeonRecord(changed.DungeonId)));

    // A refused clear store takes back only what the clear changed: a field still as the clear left it (counted) goes
    // back to its value before the clear; one a reset taken inside the store changed since (a daily or weekly reset
    // zeroes the counts, BeginWithResets) keeps the reset's value, as the reset is stored and marked taken. A record
    // the clear made is dropped.
    private void UndoClear(Dictionary<int, DungeonRecord> before, Dictionary<int, DungeonRecord> counted) {
        foreach (int id in Records.Keys.ToList()) {
            if (!before.TryGetValue(id, out DungeonRecord? from)) {
                if (counted.ContainsKey(id)) {
                    Records.Remove(id);
                }
                continue;
            }
            if (!counted.TryGetValue(id, out DungeonRecord? left)) {
                continue;
            }
            DungeonRecord to = Records[id];
            to.UnionSubClears = to.UnionSubClears == left.UnionSubClears ? from.UnionSubClears : to.UnionSubClears;
            to.UnionClears = to.UnionClears == left.UnionClears ? from.UnionClears : to.UnionClears;
            to.UnionSubCooldownTimestamp = to.UnionSubCooldownTimestamp == left.UnionSubCooldownTimestamp ? from.UnionSubCooldownTimestamp : to.UnionSubCooldownTimestamp;
            to.UnionCooldownTimestamp = to.UnionCooldownTimestamp == left.UnionCooldownTimestamp ? from.UnionCooldownTimestamp : to.UnionCooldownTimestamp;
            to.CooldownTimestamp = to.CooldownTimestamp == left.CooldownTimestamp ? from.CooldownTimestamp : to.CooldownTimestamp;
            to.ClearTimestamp = to.ClearTimestamp == left.ClearTimestamp ? from.ClearTimestamp : to.ClearTimestamp;
            to.TotalClears = to.TotalClears == left.TotalClears ? from.TotalClears : to.TotalClears;
            to.LifetimeRecord = to.LifetimeRecord == left.LifetimeRecord ? from.LifetimeRecord : to.LifetimeRecord;
            to.CurrentRecord = to.CurrentRecord == left.CurrentRecord ? from.CurrentRecord : to.CurrentRecord;
            to.ExtraSubClears = to.ExtraSubClears == left.ExtraSubClears ? from.ExtraSubClears : to.ExtraSubClears;
            to.ExtraClears = to.ExtraClears == left.ExtraClears ? from.ExtraClears : to.ExtraClears;
            to.ExtraCooldownTimestamp = to.ExtraCooldownTimestamp == left.ExtraCooldownTimestamp ? from.ExtraCooldownTimestamp : to.ExtraCooldownTimestamp;
            to.Flag = to.Flag == left.Flag ? from.Flag : to.Flag;
        }
    }

    private static void CopyRecord(DungeonRecord from, DungeonRecord to) {
        to.UnionSubClears = from.UnionSubClears;
        to.UnionClears = from.UnionClears;
        to.UnionSubCooldownTimestamp = from.UnionSubCooldownTimestamp;
        to.UnionCooldownTimestamp = from.UnionCooldownTimestamp;
        to.CooldownTimestamp = from.CooldownTimestamp;
        to.ClearTimestamp = from.ClearTimestamp;
        to.TotalClears = from.TotalClears;
        to.LifetimeRecord = from.LifetimeRecord;
        to.CurrentRecord = from.CurrentRecord;
        to.ExtraSubClears = from.ExtraSubClears;
        to.ExtraClears = from.ExtraClears;
        to.ExtraCooldownTimestamp = from.ExtraCooldownTimestamp;
        to.Flag = from.Flag;
    }

    public bool Save(GameStorage.Request db) {
        return db.SaveDungeonRecords(session.AccountId, session.CharacterId, accountRooms, Records.Values.ToArray());
    }
}
