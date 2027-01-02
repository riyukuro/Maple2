using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Autofac;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.PacketLib.Tools;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.DebugGraphics;
using Serilog;
using Maple2.Tools;

namespace Maple2.Server.Game;

public partial class GameServer : Server<GameSession> {
    private readonly object mutex = new();
    private readonly FieldManager.Factory fieldFactory;
    private readonly HashSet<GameSession> connectingSessions;
    private readonly ConcurrentDictionary<long, GameSession> sessions;
    // The sessions that left `sessions` and whose Dispose still runs (its last save), by character: a kick from the
    // World (ChannelService.Disconnect) finds them here and waits for that save. Made on first use (a test's
    // server is uninitialized).
    private ConcurrentDictionary<long, GameSession>? closing;
    private ConcurrentDictionary<long, GameSession> Closing => LazyInitializer.EnsureInitialized(ref closing);
    private readonly List<GameEvent> endedOpenPeriods = [];
    private readonly ImmutableList<SystemBanner> bannerCache;
    private readonly ConcurrentDictionary<int, PremiumMarketItem> premiumMarketCache;
    private readonly GameStorage gameStorage;
    private readonly IGraphicsContext debugGraphicsContext;
    // The events and the sessions that loaded them; set in the constructor (a test's server makes it on first use).
    private ChannelGameEvents<GameSession>? gameEvents;
    private readonly Timer? eventEdgeTimer;
    private readonly Timer? keepAliveTimer;
    private static readonly TimeSpan KeepAliveEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan QuietAfter = TimeSpan.FromSeconds(3);

    private readonly ItemMetadataStorage itemMetadataStorage;

    private static short _channel = 0;
    // This Game server runs the instanced content (INSTANCED_CONTENT or --instanced): homes and dungeon rooms. A
    // server with one Game server, or with no instanced one, has none of these; InstancedGameRules reads it.
    private static bool _instancedContent;

    // The shutdown time a GM announced (Unix seconds, 0 for none), sent to the players who enter this channel later.
    public long ShutdownTime { get; set; }
    // The notice banner of the GM notice config (NoticeRules), sent at each session's first field entry while on.
    public bool NoticeBanner { get; set; }
    // The term tags a GM started or ended on this channel (made on first use: a test's server is uninitialized).
    private TermTagState? termTags;
    public TermTagState TermTags => LazyInitializer.EnsureInitialized(ref termTags);

    // A database ingested before DungeonScoreBonus.xml was read has no row of it: the server starts, without the bonus.
    internal static void WarnWithoutScoreBonus(DungeonScoreBonusTable table, ILogger logger) {
        if (ReferenceEquals(table, DungeonScoreBonusTable.Empty)) {
            logger.Warning("The database has no {Table}: dungeon rooms pay no score bonus. Rerun Ingest!", ServerTableNames.DUNGEON_SCORE_BONUS);
        }
    }

    // The same for a database ingested before the trap and npc cubes of homes were read: those cubes stay furniture.
    internal static void WarnWithoutCubeTraps(CubeTrapTable table, ILogger logger) {
        if (ReferenceEquals(table, CubeTrapTable.Empty)) {
            logger.Warning("The database has no {Table}: the traps, turrets and training dummies of homes do nothing. Rerun Ingest!", TableNames.CUBE_TRAP);
        }
    }

    public GameServer(FieldManager.Factory fieldFactory, PacketRouter<GameSession> router, IComponentContext context, GameStorage gameStorage, ItemMetadataStorage itemMetadataStorage, TableMetadataStorage tableMetadataStorage, ServerTableMetadataStorage serverTableMetadataStorage, IGraphicsContext debugGraphicsContext, int port, int channel, bool instancedContent = false)
            : base((ushort) port, router, context, serverTableMetadataStorage) {
        _channel = (short) channel;
        _instancedContent = instancedContent;
        this.fieldFactory = fieldFactory;
        connectingSessions = [];
        sessions = new ConcurrentDictionary<long, GameSession>();
        this.gameStorage = gameStorage;
        this.debugGraphicsContext = debugGraphicsContext;
        this.itemMetadataStorage = itemMetadataStorage;

        using GameStorage.Request db = gameStorage.Context();
        bannerCache = db.GetBanners().ToImmutableList();

        itemMetadataStorage.Load(serverTableMetadataStorage.MeretMarketTable.Entries.Values.Select(entry => entry.ItemId));
        // An offer goes out with its item's name: when the metadata's language has none, with the one the client shows.
        premiumMarketCache = PremiumMarket(serverTableMetadataStorage.MeretMarketTable,
            itemId => itemMetadataStorage.TryGet(itemId, out ItemMetadata? itemMetadata) ? tableMetadataStorage.ItemNameTable.Named(itemMetadata) : null);

        WarnWithoutScoreBonus(serverTableMetadataStorage.DungeonScoreBonusTable, Logger);

        debugGraphicsContext.Initialize();
        gameEvents = new ChannelGameEvents<GameSession>(eventCache, DateTime.Now);
        eventEdgeTimer = new Timer(_ => {
            SendEventEdges(DateTime.Now);
            SendTermEdges(serverTableMetadataStorage.TermTagTable, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        if (Target.SessionHold > TimeSpan.Zero) {
            keepAliveTimer = new Timer(_ => KeepAlive(), null, KeepAliveEvery, KeepAliveEvery);
        }
    }

    // A client that agreed on SessionResume takes 10 s without a packet for a lost connection. While it loads it sends
    // nothing, and the second's time sync goes out on the session's thread, which only runs with the client's packets.
    internal void KeepAlive() {
        foreach ((long _, GameSession session) in sessions) {
            session.KeepAlive(QuietAfter, TimeSyncPacket.Request);
        }
    }

    private ChannelGameEvents<GameSession> GameEvents => gameEvents ??= new ChannelGameEvents<GameSession>(eventCache, DateTime.Now);

    public override void OnConnected(GameSession session) {
        GameSession[] earlier;
        lock (mutex) {
            connectingSessions.Remove(session);
            earlier = EarlierSessions(session);
            sessions[session.CharacterId] = session;
        }
        // Each ends the whole way, its last save included, before this one loads the account: one that played on next
        // to it would spend the same mesos and items a second time. Outside the lock, which the close takes too.
        foreach (GameSession other in earlier) {
            Logger.Warning("The account of {Session} entered again: ending its session of character {CharacterId}", session, other.CharacterId);
            other.Cut();
            if (!other.WaitDisposed(Service.ChannelService.CloseWait)) {
                Logger.Warning("The earlier session of character {CharacterId} did not end in {Wait}", other.CharacterId, Service.ChannelService.CloseWait);
            }
        }
    }

    // The account's sessions that play, load or close here. One that left by a move is not among them: it stored
    // everything before the move, and its close runs next to the session that arrives.
    private GameSession[] EarlierSessions(GameSession session) {
        return sessions.Values.Concat(Closing.Values).Distinct()
            .Where(other => other != session && other.AccountId == session.AccountId && !other.MigrationSaved && !other.WaitDisposed(TimeSpan.Zero))
            .ToArray();
    }

    // The connection carries another session from now on (a resume): it never gets a character of its own.
    public void OnCarries(GameSession connection) {
        lock (mutex) {
            connectingSessions.Remove(connection);
        }
    }

    public override void OnDisconnected(GameSession session) {
        lock (mutex) {
            connectingSessions.Remove(session);
        }
        // Only remove if this is still the registered session (reference equality).
        // During same-channel migration, Disconnect() drains the send queue (up to 2s)
        // before Dispose runs. In that window the client reconnects and the new session's
        // OnConnected replaces this dict entry. Without this check, the old session's
        // OnDisconnected would remove the new session, leaving the player unregistered
        // and causing all subsequent heartbeats to fail.
        // For cross-channel migration this is a non-issue since each server has its own dict.
        // Into Closing before it leaves `sessions`: a heartbeat or kick in between finds it in one of the two.
        if (session.CharacterId > 0 && sessions.TryGetValue(session.CharacterId, out GameSession? registered) && registered == session) {
            Closing[session.CharacterId] = session;
            if (!sessions.TryRemove(KeyValuePair.Create(session.CharacterId, session))) {
                Closing.TryRemove(KeyValuePair.Create(session.CharacterId, session));
            }
        }
        GameEvents.Drop(session);
    }

    // The end of a session's Dispose (GameSession.Dispose, after its last save).
    public void OnClosed(GameSession session) {
        Closing.TryRemove(KeyValuePair.Create(session.CharacterId, session));
    }

    // The character's session that plays here, or else the one whose Dispose still runs.
    public bool GetSessionOrClosing(long characterId, [NotNullWhen(true)] out GameSession? session) {
        return sessions.TryGetValue(characterId, out session) || Closing.TryGetValue(characterId, out session);
    }

    public bool GetSession(long characterId, [NotNullWhen(true)] out GameSession? session) {
        return sessions.TryGetValue(characterId, out session);
    }

    public GameSession? GetSessionByAccountId(long accountId) {
        return sessions.Values.FirstOrDefault(session => session.AccountId == accountId);
    }

    // Reports every session to a World server that was restarted: the player is online on this channel again
    // and gets heartbeats again. A party the World server no longer has is ended for its member here.
    // False when the World server stopped answering on the way.
    public bool AnnounceSessions(Maple2.Server.World.Service.World.WorldClient world) {
        foreach (GameSession session in sessions.Values) {
            try {
                if (!session.AnnounceToWorld(world)) {
                    continue;
                }
            } catch (Grpc.Core.RpcException ex) {
                Logger.Warning("Could not report {CharacterId} to the World server: {Status}", session.CharacterId, ex.StatusCode);
                // A World server that is gone ends the report, to be tried again. A report the World server
                // refuses for this one session is skipped, so it does not hold up the sessions after it.
                if (ChannelRegisterRules.WorldGone(ex.StatusCode)) {
                    return false;
                }
            }
        }
        return true;
    }

    public List<GameSession> GetSessions() {
        return sessions.Values.ToList();
    }

    protected override void AddSession(GameSession session) {
        lock (mutex) {
            connectingSessions.Add(session);
        }

        Logger.Information("Game client connecting: {Session}", session);
        session.Start();
    }

    public FieldManager? GetField(int mapId, int roomId = 0) {
        return fieldFactory.Get(mapId, roomId: roomId);
    }

    // The loaded home of an account on this channel, if any.
    public HomeFieldManager? FindHome(long ownerId) {
        return fieldFactory.FindHome(ownerId);
    }

    public DungeonFieldManager? CreateDungeon(DungeonRoomMetadata metadata, long requesterId, int size, int partyId,
                                              bool randomMatch = false) {
        return fieldFactory.CreateDungeon(metadata, requesterId, size, partyId, randomMatch);
    }

    public FieldManager? CreateRankDuel(int matchId, long first, long second) {
        return fieldFactory.CreateRankDuel(matchId, first, second);
    }

    public FieldManager? CreateGuildVsGame(int matchId, long blueGuildId, long redGuildId) {
        return fieldFactory.CreateGuildVsGame(matchId, blueGuildId, redGuildId);
    }

    public FieldManager? CreateGuildPvp(int matchId, long guildA, long guildB) {
        return fieldFactory.CreateGuildPvp(matchId, guildA, guildB);
    }

    // Whether the rank duel field of this room still runs on this channel. Never creates a field.
    public bool HasPvpMatch(int roomId) {
        return fieldFactory.HasPvpMatch(roomId);
    }

    public FieldManager? CreateArena(int matchId, int arenaType, IReadOnlyList<long> characters, IReadOnlyDictionary<long, long>? units = null) {
        return fieldFactory.CreateArena(matchId, arenaType, characters, units);
    }

    // Whether the dungeon room still runs on this channel. Never creates a field.
    public bool HasDungeon(int roomId) {
        return fieldFactory.HasDungeon(roomId);
    }

    public DungeonFieldManager? FindDungeonField(long characterId, int mapId) {
        return fieldFactory.FindDungeonField(characterId, mapId);
    }

    public MigrationError DestroyDungeon(int roomId) {
        return fieldFactory.DestroyDungeon(roomId);
    }

    public IList<GameEvent> FindEvent(GameEventType type) {
        List<GameEvent> events = GameEvents.Active(DateTime.Now).Where(gameEvent => gameEvent.Metadata.Type == type).ToList();
        // The global client shows the price or the gain of the last one only (EventSaleRules.KeepsLast).
        if (ClientVersion.IsGms2 && events.Count > 1 && EventSaleRules.KeepsLast(type, true)) {
            return [EventSaleRules.LastStarted(events)!];
        }
        return events;
    }

    // The events of a type that were on at a moment of the last minutes (ChannelGameEvents.ActiveAt).
    public IList<GameEvent> FindEventAt(GameEventType type, DateTime moment) {
        return GameEvents.ActiveAt(moment).Where(gameEvent => gameEvent.Metadata.Type == type).ToList();
    }

    public GameEvent? FindEvent(int eventId) {
        return GameEvents.Find(eventId, DateTime.Now);
    }

    public void AddEvent(GameEvent gameEvent, bool expire = false) {
        List<GameSession>? receivers = GameEvents.Add(gameEvent, DateTime.Now, expire);
        if (receivers == null) {
            return;
        }

        foreach (GameSession session in receivers) {
            if (!session.SendsEvent(gameEvent)) {
                continue;
            }
            session.Send(GameEventPacket.Add(gameEvent));
        }
        TellOneValue(gameEvent, receivers);
    }

    // The global client's one value of a type (EventSaleRules.KeepsLast) after an event of it started or ended:
    // when another event of the type is the one that counts, it is ended and started again in the clients, so that
    // they show the value the server goes by (an end alone would leave them at 0).
    private void TellOneValue(GameEvent changed, IReadOnlyCollection<GameSession> receivers) {
        if (!ClientVersion.IsGms2 || receivers.Count == 0 || !EventSaleRules.KeepsLast(changed.Metadata.Type, true)) {
            return;
        }
        GameEvent? counts = FindEvent(changed.Metadata.Type).FirstOrDefault();
        if (counts == null || counts.Id == changed.Id) {
            return;
        }
        foreach (GameSession session in receivers) {
            session.Send(GameEventPacket.Remove(counts.Id));
            session.Send(GameEventPacket.Add(counts));
        }
    }

    public void RemoveEvent(int eventId) {
        if (GameEvents.Remove(eventId) is not var (gameEvent, receivers)) {
            return;
        }
        if (gameEvent.Metadata.Data is DungeonOpenPeriod) {
            lock (endedOpenPeriods) {
                endedOpenPeriods.Add(gameEvent);
            }
        }

        foreach (GameSession session in receivers) {
            session.Send(GameEventPacket.Remove(gameEvent.Id));
        }
        TellOneValue(gameEvent, receivers);
    }

    // The session's events at its entry (GameEventPacket.Load), sent so that no edge comes between (see
    // ChannelGameEvents.Load). By start, then id: where the client keeps one value per key (a beauty shop's sale
    // rate), the last of the list stays, and EventSaleRules.BeautyShopRate picks the same one.
    public void LoadEvents(GameSession session) {
        GameEvents.Load(session, DateTime.Now, active => session.Send(GameEventPacket.Load(active.Where(session.SendsEvent)
            .OrderBy(gameEvent => gameEvent.StartTime).ThenBy(gameEvent => gameEvent.Id).ToArray())));
    }

    // The day-of-week and time-of-day edges of the events (ChannelGameEvents.Tick), to the sessions that loaded them.
    // A term starts or ends in the online clients when its start or end passes (TermTag mode 1 or 2, as the
    // "termtag" command sends): a table term, or a GM-started one at its end. The players who enter later get it in
    // their load. Ends go first, as the command's restart sends them.
    public void SendTermEdges(TermTagTable table, long now) {
        (List<TermTagTable.Entry> started, List<TermTagTable.Entry> ended) = TermTags.Edges(table, now);
        if (ended.Count > 0) {
            Broadcast(TermTagPacket.End(ended));
        }
        if (started.Count > 0) {
            Broadcast(TermTagPacket.Start(started));
        }
    }

    public void SendEventEdges(DateTime now) {
        ChannelGameEvents<GameSession>.Edges edges;
        try {
            edges = GameEvents.Tick(now);
        } catch (Exception ex) {
            Logger?.Error(ex, "Failed to find the game event edges");
            return;
        }
        if (!edges.Any) {
            return;
        }
        foreach (GameEvent gameEvent in edges.Started) {
            Logger?.Information("Game event {Id} ({Type}) comes on", gameEvent.Id, gameEvent.Metadata.Type);
        }
        foreach (GameEvent gameEvent in edges.Stopped) {
            Logger?.Information("Game event {Id} ({Type}) goes off", gameEvent.Id, gameEvent.Metadata.Type);
        }
        foreach (GameSession session in edges.Receivers) {
            GameEvent[] started = edges.Started.Where(session.SendsEvent).ToArray();
            int[] stopped = edges.Stopped.Where(session.SendsEvent).Select(gameEvent => gameEvent.Id).ToArray();
            if (stopped.Length > 0) {
                session.Send(GameEventPacket.Remove(stopped));
            }
            if (started.Length > 0) {
                session.Send(GameEventPacket.Add(started));
            }
        }
        // The last change of each type as the clients read it.
        foreach (GameEvent gameEvent in edges.Stopped.Concat(edges.Started).Reverse().DistinctBy(gameEvent => gameEvent.Metadata.Type)) {
            TellOneValue(gameEvent, edges.Receivers);
        }
    }

    // Every DungeonOpenPeriod event this server has held, the ended ones first: a client that was in the game while
    // one ran still goes by it (DungeonRoomRules.OpenPeriodTags).
    public List<DungeonRoomRules.OpenPeriod> GetOpenPeriods() {
        List<GameEvent> events;
        lock (endedOpenPeriods) {
            events = endedOpenPeriods.ToList();
        }
        events.AddRange(GameEvents.All());
        var periods = new List<DungeonRoomRules.OpenPeriod>();
        foreach (GameEvent gameEvent in events) {
            if (gameEvent.Metadata.Data is DungeonOpenPeriod period) {
                periods.Add(new DungeonRoomRules.OpenPeriod(gameEvent.Id, period.Tag, gameEvent.Metadata.StartTime, gameEvent.Metadata.EndTime));
            }
        }
        return periods;
    }

    public IEnumerable<GameEvent> GetEvents() => GameEvents.Active(DateTime.Now);

    public IList<SystemBanner> GetSystemBanners() => bannerCache;

    // The Meret Market custom shop (shop_merat_custom.xml): the parents first, then each additionalQuantity child (the
    // bigger packs) under its parent, so a child is kept whatever order the table's rows come back in. The children of a
    // limited set (type 3) are its contents, each its own item; a set that misses one is not offered, as a buy pays for all.
    public static ConcurrentDictionary<int, PremiumMarketItem> PremiumMarket(MeretMarketTable table, Func<int, ItemMetadata?> items) {
        var market = new ConcurrentDictionary<int, PremiumMarketItem>();
        foreach ((int id, MeretMarketItemMetadata metadata) in table.Entries) {
            if (metadata.ParentId == 0 && items(metadata.ItemId) is { } itemMetadata) {
                market.TryAdd(id, new PremiumMarketItem(metadata, itemMetadata));
            }
        }
        var incomplete = new HashSet<int>();
        foreach (MeretMarketItemMetadata metadata in table.Entries.Values) {
            if (metadata.ParentId != 0 && market.TryGetValue(metadata.ParentId, out PremiumMarketItem? parent)) {
                if (items(parent.IsSet ? metadata.ItemId : parent.Metadata.ItemId) is { } itemMetadata) {
                    parent.AdditionalQuantities.Add(new PremiumMarketItem(metadata, itemMetadata));
                } else if (parent.IsSet) {
                    incomplete.Add(parent.Id);
                }
            }
        }
        foreach (PremiumMarketItem item in market.Values) {
            if (item.IsSet && (item.AdditionalQuantities.Count == 0 || incomplete.Contains(item.Id))) {
                Log.Error("Meret market set {ProductId} has no contents or one of an unknown item, not offered", item.Id);
                market.TryRemove(item.Id, out _);
            }
        }
        return market;
    }

    public ICollection<PremiumMarketItem> GetPremiumMarketItems(params int[] tabIds) =>
        GetPremiumMarketItems(tabIds, itemId => itemMetadataStorage != null && itemMetadataStorage.TryGet(itemId, out ItemMetadata? item) ? item : null);

    public ICollection<PremiumMarketItem> GetPremiumMarketItems(int[] tabIds, Func<int, ItemMetadata?> items) {
        List<PremiumMarketItem> list = tabIds.Length == 0
            ? premiumMarketCache.Values.ToList()
            : premiumMarketCache.Values.Where(item => tabIds.Contains(item.TabId)).ToList();
        foreach (PremiumMarketItem testItem in CashTestCatalog.MeretMarketItems(items)) {
            if ((tabIds.Length == 0 || tabIds.Contains(testItem.TabId))
                && !premiumMarketCache.ContainsKey(testItem.Id)) {
                list.Add(testItem);
            }
        }
        return list;
    }

    public PremiumMarketItem? GetPremiumMarketItem(int id, int subId) =>
        GetPremiumMarketItem(id, subId, itemId => itemMetadataStorage != null && itemMetadataStorage.TryGet(itemId, out ItemMetadata? item) ? item : null);

    public PremiumMarketItem? GetPremiumMarketItem(int id, int subId, Func<int, ItemMetadata?> items) {
        if (subId == 0) {
            if (premiumMarketCache.TryGetValue(id, out PremiumMarketItem? found)) {
                return found;
            }
            return CashTestCatalog.FindMeretMarketItem(id, items);
        }

        return premiumMarketCache.TryGetValue(id, out PremiumMarketItem? item) ? item.AdditionalQuantities.FirstOrDefault(subItem => subItem.Id == subId) : null;
    }

    public void DailyReset() => TakeResets();

    public void WeeklyReset() => TakeResets();

    public void MonthlyReset() {
        TakeResets();
        ReloadArchitectScores();
    }

    // The World's message after a reset: each session takes the resets stored since its state was read, once (a
    // session's save may have taken them already), as a task of its field (the reset changes what the player's
    // field handlers change). One session that fails does not stop the others'.
    private void TakeResets() {
        GameStorage.ResetStamps stamps;
        using (GameStorage.Request db = gameStorage.Context()) {
            stamps = db.GetResetStamps();
        }
        foreach (GameSession session in sessions.Values) {
            try {
                session.RunAsPlayer(() => {
                    try {
                        session.TakeResets(stamps);
                    } catch (Exception ex) {
                        Logger.Error(ex, "Reset not taken by {CharacterId}", session.CharacterId);
                    }
                });
            } catch (Exception ex) {
                Logger.Error(ex, "Reset not taken by {CharacterId}", session.CharacterId);
            }
        }
    }

    // The month's architect score of a home counts this month's commendations only, so the loaded copies (the home
    // fields' and the online owners') are read again when a month begins.
    private void ReloadArchitectScores() {
        HashSet<long> owners = [.. fieldFactory.HomeOwners(), .. sessions.Values.Select(session => session.AccountId)];
        (long begin, long end) = HomeCommendRules.MonthAtReset(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), TimeZoneInfo.Local);
        using GameStorage.Request db = gameStorage.Context();
        foreach (long ownerId in owners) {
            (int current, int total) = db.GetHomeCommendScore(ownerId, begin, end);
            HomeArchitectScore.Apply(fieldFactory.FindHome(ownerId), GetSessionByAccountId(ownerId), current, total);
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken) {
        debugGraphicsContext.CleanUp();
        eventEdgeTimer?.Dispose();
        keepAliveTimer?.Dispose();

        StopListening();
        StopForRestart();
        CloseSessions();
        fieldFactory.Dispose();

        return base.StopAsync(cancellationToken);
    }

    // The sessions the stop closes at one time: a close mostly waits (for a handler, the account's lock, the database),
    // and each of its saves takes a connection of the database's pool.
    internal const int StopCloses = 32;

    // Every session's close has ended when this returns, also one that runs on a thread of its own (a move's, a quit's, a
    // dropped connection's): its last save would else be cut off with the process. The sessions are closed side by side
    // and CloseWait bounds them all together: closed one after the other, one that waited (a stuck handler, a lock a
    // server that went away left) held up the ones after it, and the stop took longer than what stops the process waits
    // for it (compose.yml, stop_grace_period).
    // The sessions not yet loading a character are closed outside the lock: the close of one whose character's load
    // has begun waits for that load (GameSession.Dispose), and the load takes this lock (OnConnected). Closed under
    // it, the close waited its whole CloseWait for a load that could not go on, then went on beside it.
    internal void CloseSessions() => CloseSessions("GameServer Maintenance");

    internal void CloseSessions(string text) {
        long end = Environment.TickCount64 + (long) GameSession.CloseWait.TotalMilliseconds;
        GameSession[] connecting;
        lock (mutex) {
            connecting = connectingSessions.ToArray();
        }
        GameSession[] open = connecting.Concat(sessions.Values).Distinct().ToArray();
        GameSession[] all = open.Concat(Closing.Values).Distinct().ToArray();

        foreach (GameSession session in open) {
            session.Send(NoticePacket.Disconnect(new InterfaceText(text)));
        }
        var left = new ConcurrentQueue<GameSession>(open);
        for (int i = Math.Min(StopCloses, open.Length); i > 0; i--) {
            new Thread(() => {
                while (left.TryDequeue(out GameSession? session)) {
                    try {
                        session.Dispose();
                    } catch (Exception ex) {
                        Logger.Error(ex, "Server stop: the close of {Session} failed", session);
                    }
                }
            }) { IsBackground = true, Name = "ServerStop" }.Start();
        }
        foreach (GameSession session in all) {
            if (!session.WaitDisposed(TimeSpan.FromMilliseconds(Math.Max(0, end - Environment.TickCount64)))) {
                Logger.Warning("Server stop: the close of {Session} still runs after {Wait}, stopping beside it", session, GameSession.CloseWait);
            }
        }
    }

    public void Broadcast(ByteWriter packet) {
        foreach (GameSession session in sessions.Values) {
            session.Send(packet);
        }
    }

    // A packet to the sessions here that came from one channel (ReturnChannel): on the instanced Game server, that
    // channel's players standing in a home or a dungeon room.
    public void BroadcastReturnChannel(short channel, ByteWriter packet) {
        foreach (GameSession session in sessions.Values) {
            if (session.Player?.Value.Character.ReturnChannel == channel) {
                session.Send(packet);
            }
        }
    }

    public static short GetChannel() {
        return _channel;
    }

    public static bool InstancedContent => _instancedContent;
}
