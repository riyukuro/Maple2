using System.Collections.Concurrent;
using Grpc.Core;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Channel.Service;
using Maple2.Server.Core.Helpers;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Restart;
using Maple2.Server.World.Service;
using Maple2.Server.Core.Sync;
using Maple2.Tools.Extensions;
using Maple2.Tools.Scheduler;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using LoginClient = Maple2.Server.Login.Service.Login.LoginClient;


namespace Maple2.Server.World;

public partial class WorldServer : ILoginGate {
    #region Autofac Autowired
    private readonly GameStorage gameStorage;
    private readonly ChannelClientLookup channelClients;
    private readonly ServerTableMetadataStorage serverTableMetadata;
    private readonly ItemMetadataStorage itemMetadata;
    private readonly QuestMetadataStorage questMetadata;
    private readonly GlobalPortalLookup globalPortalLookup;
    private readonly WorldBossLookup worldBossLookup;
    private readonly FieldWarLookup fieldWarLookup;
    private readonly PlayerInfoLookup playerInfoLookup;
    private readonly GuildLookup guildLookup;
    private readonly GuildVsGameLookup guildVsGameLookup;
    private readonly ClubLookup clubLookup;
    private ConstantsTable Constants => serverTableMetadata.ConstantsTable;
    #endregion

    private readonly Thread thread;
    private readonly Thread heartbeatThread;
    private readonly EventQueue scheduler;
    private readonly CancellationTokenSource tokenSource = new();
    private readonly ConcurrentDictionary<int, string> memoryStringBoards;
    // The notice config (NoticeRules): set by the GM notice command, NOTICE_BANNER=1 / NOTICE_LOGIN=1 turn it on at
    // start. Not stored: a world restart goes back to the environment's.
    private readonly object noticeMutex = new();
    private bool noticeBanner;
    private bool noticeLogin;
    // The maintenance text (LoginGateRules): set by the GM maintenance command, MAINTENANCE_MESSAGE turns it on at
    // start. Not stored: a world restart goes back to the environment's.
    private string? maintenance;
    private readonly RestartPlans restarts;
    private static int _globalIdCounter;

    private readonly ILogger logger = Log.ForContext<WorldServer>();

    private readonly LoginClient login;

    public WorldServer(GameStorage gameStorage, ChannelClientLookup channelClients, ServerTableMetadataStorage serverTableMetadata, GlobalPortalLookup globalPortalLookup, WorldBossLookup worldBossLookup, FieldWarLookup fieldWarLookup, PlayerInfoLookup playerInfoLookup, GuildLookup guildLookup, GuildVsGameLookup guildVsGameLookup, ClubLookup clubLookup, LoginClient login, ItemMetadataStorage itemMetadata, QuestMetadataStorage questMetadata, RestartPlans restarts) {
        this.gameStorage = gameStorage;
        this.channelClients = channelClients;
        this.serverTableMetadata = serverTableMetadata;
        this.globalPortalLookup = globalPortalLookup;
        this.worldBossLookup = worldBossLookup;
        this.fieldWarLookup = fieldWarLookup;
        this.playerInfoLookup = playerInfoLookup;
        this.guildLookup = guildLookup;
        this.guildVsGameLookup = guildVsGameLookup;
        this.clubLookup = clubLookup;
        this.login = login;
        this.itemMetadata = itemMetadata;
        this.questMetadata = questMetadata;
        this.restarts = restarts;
        restarts.Due += RestartNow;
        restarts.Over += RestartOver;
        scheduler = new EventQueue(logger);
        scheduler.Start();
        memoryStringBoards = [];
        noticeBanner = Environment.GetEnvironmentVariable("NOTICE_BANNER") == "1";
        noticeLogin = Environment.GetEnvironmentVariable("NOTICE_LOGIN") == "1";
        string? maintenanceMessage = Environment.GetEnvironmentVariable("MAINTENANCE_MESSAGE");
        maintenance = string.IsNullOrWhiteSpace(maintenanceMessage) ? null : maintenanceMessage;

        // World initialization: set all characters offline and clean up. Game servers of before this start may still run
        // (they register again within seconds), so nothing they can hold is deleted here.
        using GameStorage.Request db = gameStorage.Context();
        db.SetAllCharacterToOffline();
        db.DeleteStagedClubs();
        // Mannequin items on cubes that no longer exist are logged; mailing the bound ones back is opt-in.
        db.ReturnOrphanedDollItems(mail: Environment.GetEnvironmentVariable("MAIL_ORPHANED_DOLL_ITEMS") == "1");

        StartDailyReset();
        StartWeeklyReset();
        StartMonthlyReset();
        StartWorldEvents();
        StartWorldBossEvents();
        ScheduleGameEvents();
        // Not at once: a Game server that ran before this start is told of a plot taken back only once it has registered.
        scheduler.Schedule(FieldPlotExpiryCheck, PlotRetryDelay);
        scheduler.ScheduleRepeated(SweepUnownedItems, TimeSpan.FromDays(1));
        scheduler.ScheduleRepeated(() => this.clubLookup.ExpireStaged(DateTime.Now), TimeSpan.FromMinutes(1));
        thread = new Thread(Loop);
        thread.Start();

        heartbeatThread = new Thread(Heartbeat);
        heartbeatThread.Start();
    }

    // A sweep that fails is logged; the next one takes its rows.
    private void SweepUnownedItems() {
        try {
            using GameStorage.Request db = gameStorage.Context();
            db.SweepUnownedItems(DateTime.Now);
        } catch (Exception ex) {
            logger.Error(ex, "Item rows without an owner not swept");
        }
    }

    private void Heartbeat() {
        while (!tokenSource.Token.IsCancellationRequested) {
            try {
                Task.Delay(TimeSpan.FromMilliseconds(HeartbeatRules.IntervalMs), tokenSource.Token).Wait(tokenSource.Token);

                // A Login server that is down has its own players only: the channels' players are still checked.
                try {
                    login.Heartbeat(new HeartbeatRequest(), cancellationToken: tokenSource.Token);
                } catch (RpcException ex) {
                    logger.Warning("Login server heartbeat failed: {Status}", ex.StatusCode);
                }

                foreach (PlayerInfo playerInfo in playerInfoLookup.GetOnlinePlayerInfos()) {
                    if (playerInfo.CharacterId == 0) {
                        logger.Information("Player {CharacterId} is online without a character id, setting to offline", playerInfo.CharacterId);
                        // No character id to tell the channels about: only the record changes, under its lock
                        // and only while it still names the channel it was read with.
                        playerInfo.ApplyIfOn(playerInfo.Channel, new PlayerUpdateRequest {
                            AccountId = playerInfo.AccountId,
                            CharacterId = playerInfo.CharacterId,
                            LastOnlineTime = DateTime.UtcNow.ToEpochSeconds(),
                            Channel = -1,
                        });
                        continue;
                    }
                    int askedChannel = playerInfo.Channel;
                    if (!channelClients.TryGetClient(askedChannel, out ChannelClient? channel)) {
                        // Player is online and without a channel, set them to offline.
                        logger.Information("Player {CharacterId} is online without a channel, setting to offline", playerInfo.CharacterId);
                        SetOfflineIfOn(playerInfo, askedChannel);
                        continue;
                    }

                    try {
                        HeartbeatResponse? response = channel.Heartbeat(new HeartbeatRequest {
                            CharacterId = playerInfo.CharacterId,
                        }, cancellationToken: tokenSource.Token);
                        if (response is { Success: false }) {
                            // A player between two channels has no session on the old one, so the answer does
                            // not count while the player is on the way out of that channel. Otherwise only
                            // the answer of the channel the player is still recorded on counts. The record
                            // is compared and changed in one step and at once: a queued change, or one made
                            // after a separate check, could land on top of the login on the new channel and
                            // leave the player recorded as offline there.
                            if (MarksOffline(playerInfo, askedChannel)) {
                                SetOfflineIfOn(playerInfo, askedChannel);
                            }
                            continue;
                        }
                        playerInfo.RetryHeartbeat = 3;
                    } catch (RpcException) {
                        if (playerInfo.RetryHeartbeat >= 0) {
                            playerInfo.RetryHeartbeat--;
                            continue;
                        }
                        if (MarksOffline(playerInfo, askedChannel)) {
                            SetOfflineIfOn(playerInfo, askedChannel);
                        }
                    }

                }
            } catch (OperationCanceledException) {
                break;
            } catch (Exception ex) {
                logger.Warning(ex, "Heartbeat loop error");
            }
        }
    }

    // The channel changes under way, noted when the World server hands out the migration token.
    public MigrationTracker Migrations { get; } = new(MigrationLifetime, ArrivalLifetime, LoadLifetime);

    // How long a move's token can be used.
    public static readonly TimeSpan MigrationLifetime = MigrationTracker.TokenLifetime;

    // How long a session that was let in may take until its channel lists it (MigrationTracker.IsArriving). It does
    // not wait for the client's tries, so it stays as short as it was.
    public static readonly TimeSpan ArrivalLifetime = TimeSpan.FromSeconds(30);

    // How long a session that was let in is known without a record: it loads only after the close of an earlier one on
    // its channel (ChannelService.CloseWait, 250 s). Before, a login that came after 30 s of that found nobody.
    public static readonly TimeSpan LoadLifetime = TimeSpan.FromMinutes(5);

    private bool MarksOffline(PlayerInfo playerInfo, int askedChannel) {
        return HeartbeatRules.MarksOffline(askedChannel, playerInfo.Channel,
            Migrations.IsLeaving(playerInfo.CharacterId, askedChannel, DateTime.UtcNow));
    }

    // Sets the record offline at once, and only while it still names `channel`: a login on another channel in
    // the meantime is kept.
    public void SetOfflineIfOn(PlayerInfo playerInfo, int channel) {
        if (playerInfoLookup.UpdateIfOn(channel, new PlayerUpdateRequest {
            AccountId = playerInfo.AccountId,
            CharacterId = playerInfo.CharacterId,
            LastOnlineTime = DateTime.UtcNow.ToEpochSeconds(),
            Channel = -1,
        })) {
            Migrations.End(playerInfo.CharacterId);
        }
    }

    private void Loop() {
        while (!tokenSource.Token.IsCancellationRequested) {
            try {
                scheduler.InvokeAll();
            } catch (Exception e) {
                logger.Error(e, "Error in world server loop");
            }
            try {
                Task.Delay(TimeSpan.FromMinutes(1), tokenSource.Token).Wait();
            } catch { /* do nothing */
            }
        }
    }

    public void Stop() {
        restarts.Due -= RestartNow;
        restarts.Over -= RestartOver;
        tokenSource.Cancel();
        thread.Join();
        heartbeatThread.Join();
        scheduler.Stop();
    }

    // A reset whose database part fails (RunReset's three tries, a database down) is logged and tried again 5 min
    // later until it is stored; it does not stop the schedule (each run is guarded here, so the next day's, week's or
    // month's run comes as planned). A try again is dropped once a later run of the same reset has begun. The
    // channels are told only once the reset is stored, and a channel that cannot be told does not stop the others
    // (its sessions take the reset at their next save). A try again after a try whose commit was stored but whose
    // answer was lost does not run the reset again: the reset's time stored before the first try goes with it, and
    // the reset ends at once if the stored time has moved past it (GameStorage RunReset).
    private static readonly TimeSpan ResetRetryDelay = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, int> resetRuns = new();

    private void GuardedReset(string name, Action<GameStorage.Request, DateTime> reset, Action? stored) {
        int run;
        lock (resetRuns) {
            run = resetRuns[name] = resetRuns.GetValueOrDefault(name) + 1;
        }
        TryReset(name, run, null, reset, stored);
    }

    private void TryReset(string name, int run, DateTime? before, Action<GameStorage.Request, DateTime> reset, Action? stored) {
        lock (resetRuns) {
            if (resetRuns[name] != run) {
                return;
            }
        }
        try {
            using GameStorage.Request db = gameStorage.Context();
            before ??= db.GetResetStamp(name);
            reset(db, before.Value);
        } catch (Exception ex) {
            logger.Fatal(ex, "{Reset} not stored, tried again in {Delay}", name, ResetRetryDelay);
            DateTime? storedBefore = before;
            scheduler.Schedule(() => TryReset(name, run, storedBefore, reset, stored), ResetRetryDelay);
            return;
        }
        try {
            stored?.Invoke();
        } catch (Exception ex) {
            logger.Error(ex, "{Reset} stored, its notice failed", name);
        }
    }

    private void NotifyChannels(GameResetRequest request) {
        channelClients.TellAll($"the {request.ResetCase} reset", (_, channel) => channel.GameReset(request));
    }

    #region Daily Reset
    private void StartDailyReset() {
        // Daily reset
        using GameStorage.Request db = gameStorage.Context();
        DateTime lastReset = db.GetLastDailyReset();

        // Get last midnight.
        DateTime now = DateTime.Now;
        var lastMidnight = new DateTime(now.Year, now.Month, now.Day);
        if (lastReset < lastMidnight) {
            GuardedReset("DailyReset", (reset, before) => reset.DailyReset(before), null);
        }

        DateTime nextMidnight = lastMidnight.AddDays(1);
        TimeSpan timeUntilMidnight = nextMidnight - now;
        scheduler.Schedule(ScheduleDailyReset, timeUntilMidnight);
    }

    private void ScheduleDailyReset() {
        DailyReset();
        // Schedule it to repeat every once a day.
        scheduler.ScheduleRepeated(DailyReset, TimeSpan.FromDays(1), strict: true);
    }

    private void DailyReset() {
        GuardedReset("DailyReset", (db, before) => db.DailyReset(before), () => NotifyChannels(new GameResetRequest {
            Daily = new GameResetRequest.Types.Daily(),
        }));
    }
    #endregion

    #region Weekly Reset
    private void StartWeeklyReset() {
        using GameStorage.Request db = gameStorage.Context();
        DateTime lastReset = db.GetLastWeeklyReset();

        DateTime now = DateTime.Now;
        if (lastReset < WeeklyResetRules.LastStart(now)) {
            GuardedReset("WeeklyReset", (reset, before) => reset.WeeklyReset(before), null);
        }

        DateTime nextReset = WeeklyResetRules.NextStart(now);
        TimeSpan timeUntilReset = nextReset - now;
        scheduler.Schedule(ScheduleWeeklyReset, timeUntilReset);
    }

    private void ScheduleWeeklyReset() {
        WeeklyReset();
        scheduler.ScheduleRepeated(WeeklyReset, TimeSpan.FromDays(7), strict: true);
    }

    private void WeeklyReset() {
        // The guilds held in memory first: a save of one after the database reset would write the old weekly
        // contribution back.
        // A try again of the database part does not reset them again.
        try {
            guildLookup.WeeklyReset();
        } catch (Exception ex) {
            logger.Fatal(ex, "WeeklyReset: the guilds in memory were not reset");
        }
        GuardedReset("WeeklyReset", (db, before) => db.WeeklyReset(before), () => {
            NotifyChannels(new GameResetRequest {
                Weekly = new GameResetRequest.Types.Weekly(),
            });
            // Guild 61 cleared the client's vs game ticket (see GuildPacket.WeeklyContributionReset).
            guildVsGameLookup.ResendTickets();
        });
    }
    #endregion

    #region Monthly Reset
    private void StartMonthlyReset() {
        using GameStorage.Request db = gameStorage.Context();
        DateTime lastReset = db.GetLastMonthlyReset();

        DateTime now = DateTime.Now;
        DateTime firstOfMonth = new DateTime(now.Year, now.Month, 1);

        if (lastReset < firstOfMonth) {
            GuardedReset("MonthlyReset", (reset, before) => reset.MonthlyReset(before), null);
        }

        DateTime nextMonth = firstOfMonth.AddMonths(1);
        TimeSpan timeUntilReset = nextMonth - now;
        scheduler.Schedule(ScheduleMonthlyReset, timeUntilReset);
    }

    private void ScheduleMonthlyReset() {
        MonthlyReset();
        DateTime now = DateTime.Now;
        DateTime nextMonth = new DateTime(now.Year, now.Month, 1).AddMonths(1);
        scheduler.Schedule(ScheduleMonthlyReset, nextMonth - now);
    }

    private void MonthlyReset() {
        GuardedReset("MonthlyReset", (db, before) => db.MonthlyReset(before), () => NotifyChannels(new GameResetRequest {
            Monthly = new GameResetRequest.Types.Monthly(),
        }));
    }
    #endregion

    private void StartWorldEvents() {
        // Global Portal
        IReadOnlyDictionary<int, GlobalPortalMetadata> globalEvents = serverTableMetadata.TimeEventTable.GlobalPortal;
        foreach ((int eventId, GlobalPortalMetadata eventData) in globalEvents) {
            if (eventData.EndTime < DateTime.Now) {
                continue;
            }

            // There is no cycle time, so we skip it.
            if (eventData.CycleTime == TimeSpan.Zero) {
                continue;
            }
            // A row whose StartTime is still ahead waits for it (it was never scheduled).
            if (TimeEventRules.FirstRun(eventData.StartTime, eventData.CycleTime, eventData.EndTime, DateTime.Now) is not { } startTime) {
                continue;
            }
            scheduler.Schedule(() => GlobalPortal(eventData, startTime), startTime - DateTime.Now);
        }

        // Field War
        foreach ((int _, FieldWarEventMetadata eventData) in serverTableMetadata.TimeEventTable.FieldWarEvent ?? new Dictionary<int, FieldWarEventMetadata>()) {
            if (eventData.EndTime < DateTime.Now || eventData.CycleTime == TimeSpan.Zero) {
                continue;
            }
            if (TimeEventRules.FirstRun(eventData.StartTime, eventData.CycleTime, eventData.EndTime, DateTime.Now) is not { } startTime) {
                continue;
            }
            scheduler.Schedule(() => FieldWar(eventData, startTime), startTime - DateTime.Now);
        }
    }

    // One run of a scheduled event. A run that fails is logged: the event's next run is queued after it all the same.
    private void RunEvent(string what, Action run) {
        try {
            run();
        } catch (Exception ex) {
            logger.Error(ex, "{Event}: this run failed", what);
        }
    }

    private void FieldWar(FieldWarEventMetadata data, DateTime startTime) {
        RunEvent($"Field war group {data.GroupId}", () => OpenFieldWar(data, startTime));

        DateTime nextRunTime = startTime + data.CycleTime;
        if (data.RandomTime > TimeSpan.Zero) {
            nextRunTime += TimeSpan.FromMilliseconds(Random.Shared.Next((int) data.RandomTime.TotalMilliseconds));
        }
        if (data.EndTime < nextRunTime) {
            return;
        }
        scheduler.Schedule(() => FieldWar(data, nextRunTime), nextRunTime - DateTime.Now);
    }

    // A run of a field war event: one war of its group (by pickWeight) opens for the event's lifeTime.
    private void OpenFieldWar(FieldWarEventMetadata data, DateTime startTime) {
        IReadOnlyCollection<FieldWarMetadata> wars = (serverTableMetadata.TimeEventTable.FieldWar ?? new Dictionary<int, FieldWarMetadata>()).Values.ToList();
        int total = FieldWarRules.TotalWeight(wars, data.GroupId);
        if (total > 0 && TimeEventRules.Runs(data.Probability, Random.Shared.Next(100))
            && FieldWarRules.Pick(wars, data.GroupId, Random.Shared.Next(total)) is { } war) {
            long uid = fieldWarLookup.Open(war, new DateTimeOffset(startTime + data.LifeTime));
            logger.Information("Field war {FieldWarId} (map {MapId}) open for {LifeTime}", war.Id, war.MapId, data.LifeTime);
            scheduler.Schedule(() => fieldWarLookup.Close(uid), data.LifeTime);
        }
    }

    // The debug command's opening of a war now, out of its schedule: it runs for its group's event lifeTime and closes
    // as a scheduled run does. Answers a TimeEventRules.StartError (Alive: a war is open).
    public int StartFieldWarNow(int fieldWarId) {
        TimeEventTable table = serverTableMetadata.TimeEventTable;
        if (table.FieldWar == null || !table.FieldWar.TryGetValue(fieldWarId, out FieldWarMetadata? war)
            || FieldWarRules.LifeTime(war, (table.FieldWarEvent ?? new Dictionary<int, FieldWarEventMetadata>()).Values) is not { } lifeTime) {
            return TimeEventRules.StartError.Unknown;
        }
        if (fieldWarLookup.TryOpen(war, new DateTimeOffset(DateTime.Now + lifeTime)) is not { } uid) {
            return TimeEventRules.StartError.Alive;
        }
        logger.Information("Field war {FieldWarId} (map {MapId}) opened by command for {LifeTime}", war.Id, war.MapId, lifeTime);
        scheduler.Schedule(() => fieldWarLookup.Close(uid), lifeTime);
        return TimeEventRules.StartError.None;
    }

    private void GlobalPortal(GlobalPortalMetadata data, DateTime startTime) {
        // check probability
        if (TimeEventRules.Runs(data.Probability, Random.Shared.Next(100))) {
            RunEvent($"Global portal {data.Id}", () => OpenGlobalPortal(data));
        }

        DateTime nextRunTime = startTime + data.CycleTime;
        if (data.RandomTime > TimeSpan.Zero) {
            nextRunTime += TimeSpan.FromMilliseconds(Random.Shared.Next((int) data.RandomTime.TotalMilliseconds));
        }

        if (data.EndTime < nextRunTime) {
            return;
        }

        scheduler.Schedule(() => GlobalPortal(data, nextRunTime), nextRunTime - DateTime.Now);
    }

    private void OpenGlobalPortal(GlobalPortalMetadata data) {
        DateTime now = DateTime.Now;
        globalPortalLookup.Create(data, new DateTimeOffset(now).ToUnixTimeMilliseconds() + (long) data.LifeTime.TotalMilliseconds, out int eventId);
        if (!globalPortalLookup.TryGet(out GlobalPortalManager? manager)) {
            logger.Error("Failed to create global portal");
            return;
        }

        // Closed by the scheduler at the end of its life (a pool thread slept through it before). Queued before the
        // fields are made: a portal whose fields fail is closed as well.
        scheduler.Schedule(() => {
            if (globalPortalLookup.TryGet(out GlobalPortalManager? globalPortalManager) && globalPortalManager.Portal.Id == eventId) {
                globalPortalLookup.Dispose();
            }
        }, data.LifeTime);

        manager.CreateFields();
    }

    private void StartWorldBossEvents() {
        int scheduled = 0;
        foreach ((int _, WorldBossMetadata boss) in serverTableMetadata.TimeEventTable.WorldBoss) {
            if (boss.EndTime < DateTime.Now) {
                continue;
            }
            if (boss.CycleTime == TimeSpan.Zero) {
                continue;
            }

            if (TimeEventRules.FirstRun(boss.StartTime, boss.CycleTime, boss.EndTime, DateTime.Now) is not { } startTime) {
                continue;
            }

            TimeSpan delay = startTime - DateTime.Now;
            scheduler.Schedule(() => SpawnWorldBoss(boss, startTime), delay);
            scheduled++;
        }
        logger.Information("WorldBoss scheduler started — {Count} bosses scheduled", scheduled);
    }

    private void SpawnWorldBoss(WorldBossMetadata metadata, DateTime spawnTime) {
        bool shouldSpawn = TimeEventRules.Runs(metadata.Probability, Random.Shared.Next(100));

        // Compute next spawn time before Create() so it can be broadcast with the announce
        DateTime nextSpawn = spawnTime + metadata.CycleTime;
        if (metadata.RandomTime > TimeSpan.Zero) {
            nextSpawn += TimeSpan.FromMilliseconds(Random.Shared.Next((int) metadata.RandomTime.TotalMilliseconds));
        }
        long nextSpawnTimestamp = nextSpawn <= metadata.EndTime ? new DateTimeOffset(nextSpawn).ToUnixTimeSeconds() : 0;

        RunEvent($"World boss {metadata.Id}", () => StartScheduledBoss(metadata, shouldSpawn, nextSpawn, nextSpawnTimestamp));

        if (nextSpawn > metadata.EndTime) {
            logger.Information("WorldBoss {Id} will not respawn — next spawn {NextSpawn} is past EndTime {EndTime}", metadata.Id, nextSpawn, metadata.EndTime);
            return;
        }

        scheduler.Schedule(() => SpawnWorldBoss(metadata, nextSpawn), nextSpawn - DateTime.Now);
    }

    private void StartScheduledBoss(WorldBossMetadata metadata, bool shouldSpawn, DateTime nextSpawn, long nextSpawnTimestamp) {
        if (!shouldSpawn) {
            logger.Debug("WorldBoss {Id} roll failed (probability {Probability}%) — skipping spawn, next at {NextSpawn:HH:mm:ss} UTC",
                metadata.Id, metadata.Probability, nextSpawn.ToUniversalTime());
        } else if (worldBossLookup.TryGet(metadata.Id, out WorldBossManager? running) && !running.Closed) {
            logger.Debug("WorldBoss {Id} still active from previous cycle — skipping spawn", metadata.Id);
        } else if (StartWorldBossRun(metadata, nextSpawnTimestamp, out int eventId)) {
            logger.Information("WorldBoss {Id} (NpcId: {NpcId}) spawned — eventId: {EventId}, alive for {LifeTime:mm\\:ss}, next spawn at {NextSpawn:HH:mm:ss} UTC",
                metadata.Id, metadata.NpcIds.Length > 0 ? metadata.NpcIds[0] : 0, eventId, metadata.LifeTime, nextSpawn.ToUniversalTime());
        }
    }

    // One run of a boss, the scheduled one and the debug command's alike: the event, the announce to every channel and
    // the lifetime watch (warning, then close).
    private bool StartWorldBossRun(WorldBossMetadata metadata, long nextSpawnTimestamp, out int eventId) {
        long spawnTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long endTick = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long) metadata.LifeTime.TotalMilliseconds;
        if (!worldBossLookup.Start(metadata, spawnTimestamp, endTick, nextSpawnTimestamp, out eventId)) {
            return false;
        }
        _ = MonitorWorldBossLifetimeAsync(metadata.Id, metadata.LifeTime, tokenSource.Token);
        return true;
    }

    // The debug command's start of a boss now, out of its schedule; the scheduled runs go on as they were. The next spawn
    // the players are told is the schedule's next run. Answers a TimeEventRules.StartError.
    public int StartWorldBossNow(int metadataId) {
        if (!serverTableMetadata.TimeEventTable.WorldBoss.TryGetValue(metadataId, out WorldBossMetadata? metadata)) {
            return TimeEventRules.StartError.Unknown;
        }
        DateTime now = DateTime.Now;
        long nextSpawnTimestamp = TimeEventRules.NextRunTimestamp(metadata.StartTime, metadata.CycleTime, metadata.EndTime, now);
        if (!StartWorldBossRun(metadata, nextSpawnTimestamp, out int eventId)) {
            return TimeEventRules.StartError.Alive;
        }
        logger.Information("WorldBoss {Id} started by command — eventId: {EventId}, alive for {LifeTime:mm\\:ss}", metadataId, eventId, metadata.LifeTime);
        return TimeEventRules.StartError.None;
    }

    // The warning when the LifeTime has passed, the boss leaves TimeEventRules.BossLeaveDelay later.
    private async Task MonitorWorldBossLifetimeAsync(int metadataId, TimeSpan lifeTime, CancellationToken token) {
        try {
            await Task.Delay(lifeTime, token);
            if (worldBossLookup.TryGet(metadataId, out WorldBossManager? warnManager)) {
                warnManager.WarnChannels();
            }
            await Task.Delay(TimeEventRules.BossLeaveDelay, token);
            worldBossLookup.Close(metadataId);
            logger.Information("WorldBoss {Id} lifetime expired — closing", metadataId);
        } catch (OperationCanceledException) {
            // Server shutting down — do not despawn or log as error
        } catch (Exception ex) {
            logger.Error(ex, "Error monitoring field boss lifetime for metadata {MetadataId}", metadataId);
        }
    }

    // The events whose user values last until their end (GameEventManager.FollowEventEnd): one that is live again
    // after the end kept for it starts a new run without the old values and stamp quests.
    private void BeginEventRuns(IEnumerable<GameEvent> events) {
        long now = DateTimeOffset.Now.ToUnixTimeSeconds();
        events = events.ToList();
        using GameStorage.Request db = gameStorage.Context();
        foreach (GameEvent gameEvent in events) {
            if (gameEvent.Metadata.Type is not (GameEventType.StampEvent or GameEventType.LongTermAttendGift or GameEventType.CollectItemGroup
                or GameEventType.BurningLevelup)) {
                continue;
            }
            int[] quests = [];
            if (gameEvent.Metadata.Data is StampEvent stampEvent) {
                IEnumerable<StampEvent> otherCards = events.Where(other => other.Id != gameEvent.Id).Select(other => other.Metadata.Data).OfType<StampEvent>();
                quests = StampEventRules.RunQuests(stampEvent, otherCards,
                    questId => questMetadata.TryGet(questId, out QuestMetadata? quest) && quest.EventMissionType == QuestEventMissionType.stamp);
            }
            try {
                if (db.BeginEventRun(gameEvent.Id, gameEvent.EndTime, now, quests)) {
                    logger.Information("Game event {Id} runs again: its user values and stamp quests were dropped", gameEvent.Id);
                }
            } catch (Exception ex) {
                logger.Error(ex, "Failed to begin the run of game event {Id}", gameEvent.Id);
            }
        }
    }

    private void ScheduleGameEvents() {
        IEnumerable<GameEvent> events = serverTableMetadata.GetGameEvents().ToList();
        BeginEventRuns(events);
        // Add Events
        // Get only events that havent been started. Started events already get loaded on game/login servers on start up
        foreach (GameEvent data in events.Where(gameEvent => gameEvent.StartTime > DateTimeOffset.Now.ToUnixTimeSeconds())) {
            scheduler.Schedule(() => AddGameEvent(data.Id), TimeSpan.FromSeconds(data.StartTime - DateTimeOffset.Now.ToUnixTimeSeconds()));
        }

        // Remove Events
        foreach (GameEvent data in events.Where(gameEvent => gameEvent.EndTime > DateTimeOffset.Now.ToUnixTimeSeconds())) {
            scheduler.Schedule(() => RemoveGameEvent(data.Id), TimeSpan.FromSeconds(data.EndTime - DateTimeOffset.Now.ToUnixTimeSeconds()));
        }
    }

    private static readonly TimeSpan PlotRetryDelay = TimeSpan.FromMinutes(1);
    // The longest time between two checks: a plot that is given up after a check is due earlier than the plot that
    // check found, and nothing queues a check for it.
    private static readonly TimeSpan PlotCheckInterval = TimeSpan.FromDays(1);

    // The scheduled check: it queues the next one whatever this one ran into (a task run once that throws is dropped by
    // the scheduler, and no plot would expire until the World server restarts).
    public void FieldPlotExpiryCheck() {
        TimeSpan delay = PlotRetryDelay;
        try {
            delay = CheckPlots();
        } catch (Exception ex) {
            logger.Error(ex, "Plot expiry check failed, next one in {Delay}", delay);
        } finally {
            scheduler.Schedule(FieldPlotExpiryCheck, delay);
        }
    }

    // Takes back the plots that have run out and opens the ones given up long enough ago; returns the time until the
    // next plot is due. The debug command runs this alone: the scheduled check stays queued as it is.
    public TimeSpan CheckPlots() {
        using GameStorage.Request db = gameStorage.Context();
        // Get all plots that have expired but are not yet pending
        List<PlotInfo> expiredPlots = db.GetPlotsToExpire();
        if (expiredPlots.Count > 0) {
            foreach (PlotInfo plot in expiredPlots) {
                bool forfeit = false;
                try {
                    if (plot.OwnerId > 0 && plot.ExpiryTime < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) {
                        if (!SetPlotAsPending(db, plot)) {
                            continue; // Nothing was written: the channels keep the plot as it is
                        }
                        forfeit = true;
                        // mark as open when 3 days has passed since the expiry time
                    } else if (plot.OwnerId == 0 && plot.ExpiryTime + Constants.UgcHomeSaleWaitingTime.TotalSeconds < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) {
                        logger.Information("Marking plot {PlotId} as open (no owner)", plot.Id);
                        db.SetPlotOpen(plot.Id); // Mark as open
                    } else {
                        continue; // Still valid, skip
                    }
                } catch (Exception e) {
                    logger.Error(e, "Error processing plot {PlotId} for expiry check", plot.Id);
                    continue; // Skip this plot if there's an error
                }

                // Notify channels about the expired plots
                logger.Information("Notifying the channels about expired plot {PlotId}", plot.Id);
                channelClients.TellAll($"expired plot {plot.Id}", (_, channel) => channel.UpdateFieldPlot(new FieldPlotRequest {
                    MapId = plot.MapId,
                    PlotNumber = plot.Number,
                    UpdatePlot = new FieldPlotRequest.Types.UpdatePlot() {
                        AccountId = plot.OwnerId,
                        Forfeit = forfeit,
                    },
                }));
            }
        }

        // The next check is at the next soonest expiry
        PlotInfo? nextPlot = db.GetSoonestPlotFromExpire(Constants.UgcHomeSaleWaitingTime);
        TimeSpan delay;
        if (nextPlot is not null) {
            DateTimeOffset nextExpiry = DateTimeOffset.FromUnixTimeSeconds(nextPlot.ExpiryTime);
            delay = nextExpiry - DateTimeOffset.UtcNow;
            if (delay <= TimeSpan.Zero) {
                // A plot this check left as it is (it was not taken back, its write failed) is still the soonest one:
                // do not check again at once.
                delay = PlotRetryDelay;
            }
        } else {
            delay = PlotCheckInterval; // No plot is due
        }
        if (delay > PlotCheckInterval) {
            delay = PlotCheckInterval;
        }
        return delay;
    }

    // Marks a plot as pending, removes its cubes, and adds them to the owner's furnishing storage, all in one write
    // (GameStorage.Request.ExpirePlot). False when nothing was written: the plot was extended or given up since it was
    // listed, a cube went meanwhile, or the write failed; a later check takes it then.
    private bool SetPlotAsPending(GameStorage.Request db, PlotInfo plot) {
        logger.Information("Marking plot {PlotId} as pending (owner: {OwnerId})", plot.Id, plot.OwnerId);
        if (db.ExpirePlot(plot, itemId => CreateItem(itemId))) {
            return true;
        }
        logger.Warning("Plot {PlotId} of owner {OwnerId} was not taken back", plot.Id, plot.OwnerId);
        return false;

        Item? CreateItem(int itemId, int rarity = -1, int amount = 1) {
            if (!itemMetadata.TryGet(itemId, out ItemMetadata? metadata) || !PlayedClientItems.CanCreate(metadata)) {
                return null;
            }

            if (rarity <= 0) {
                rarity = Item.DefaultRarity(metadata);
            }

            return new Item(metadata, rarity, amount);
        }
    }

    private void AddGameEvent(int eventId) {
        channelClients.TellAll($"the start of game event {eventId}", (_, channel) => channel.GameEvent(new GameEventRequest {
            Add = new GameEventRequest.Types.Add {
                EventId = eventId,
            },
        }));
    }

    private void RemoveGameEvent(int eventId) {
        channelClients.TellAll($"the end of game event {eventId}", (_, channel) => channel.GameEvent(new GameEventRequest {
            Remove = new GameEventRequest.Types.Remove {
                EventId = eventId,
            },
        }));
    }

    private static int NextGlobalId() => Interlocked.Increment(ref _globalIdCounter);

    public int AddCustomStringBoard(string message) {
        if (string.IsNullOrEmpty(message)) {
            return -1;
        }

        int id = NextGlobalId();
        memoryStringBoards.TryAdd(id, message);
        return id;
    }

    public bool RemoveCustomStringBoard(int id) {
        return memoryStringBoards.TryRemove(id, out _);
    }

    public IReadOnlyDictionary<int, string> GetCustomStringBoards() {
        return memoryStringBoards;
    }

    public (bool banner, bool login) NoticeConfig() {
        lock (noticeMutex) {
            return (noticeBanner, noticeLogin);
        }
    }

    public string? Maintenance => Volatile.Read(ref maintenance);

    // The logins' gate is also shut while the server is down for a planned restart.
    string? ILoginGate.Maintenance => Maintenance ?? restarts.ClosedText;

    // null ends the maintenance.
    public void SetMaintenance(string? message) {
        Volatile.Write(ref maintenance, string.IsNullOrWhiteSpace(message) ? null : message);
    }

    public (int Online, int Channels) Load() {
        HashSet<int> channels = channelClients.Keys.ToHashSet();
        return (WorldService.OnlineOn(playerInfoLookup.GetOnlinePlayerInfos().Select(player => player.Channel), channels), channels.Count);
    }

    public bool AccountOnline(long accountId) {
        return playerInfoLookup.TryGetByAccountId(accountId, out _);
    }

    // The config after a notice request (NoticeRules.Apply).
    public (bool banner, bool login) ApplyNotice(int kind, int action) {
        lock (noticeMutex) {
            (noticeBanner, noticeLogin) = NoticeRules.Apply(noticeBanner, noticeLogin, kind, action);
            return (noticeBanner, noticeLogin);
        }
    }
}
