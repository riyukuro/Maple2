using System.Collections.Concurrent;
using System.Diagnostics;
using Autofac;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using Serilog;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Game.Manager.Field;

public partial class FieldManager {
    public sealed partial class Factory : IDisposable {
        #region Autofac Autowired
        // ReSharper disable MemberCanBePrivate.Global
        public GameStorage GameStorage { get; init; } = null!;
        public required WorldClient World { get; init; }
        public required MapMetadataStorage MapMetadata { private get; init; }
        public required MapEntityStorage MapEntities { private get; init; }
        public required MapDataStorage MapData { private get; init; }
        public required ServerTableMetadataStorage ServerTableMetadata { private get; init; }
        public TableMetadataStorage? TableMetadata { private get; init; }
        public required NpcMetadataStorage NpcMetadata { get; init; } = null!;
        // ReSharper restore All
        #endregion

        private readonly ILogger logger = Log.Logger.ForContext<Factory>();

        private readonly IComponentContext context;
        //private readonly Fields fields;

        private readonly CancellationTokenSource cancel;
        private readonly Thread thread;

        private readonly ConcurrentDictionary<int, SemaphoreSlim> mapLocks;

        private readonly ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>> fields = []; // Key MapId, RoomId
        private readonly ConcurrentDictionary<long, HomeFieldManager> homes = []; // Key: OwnerId
        private readonly ConcurrentQueue<FieldManager> retired = []; // Taken out of homes, disposed by DisposeLoop.
        private readonly ConcurrentDictionary<(int MapId, long OwnerId), int> ownerRooms = []; // Value: RoomId
        private readonly ConcurrentDictionary<int, DungeonFieldManager> dungeons = []; // Key: RoomId
        private readonly ConcurrentDictionary<int, DungeonFieldManager> subDungeonFields = []; // Key: RoomId. This is for rooms created by the dungeon lobby.
        // The timeEventData type 4 runs placed on the channel's maps (FieldManager.InteractEventRunsPlaced).
        private readonly ConcurrentDictionary<(int MapId, int RowId), DateTime> interactEventRunsPlaced = [];

        public Factory(IComponentContext context) {
            this.context = context;
            mapLocks = new ConcurrentDictionary<int, SemaphoreSlim>();

            cancel = new CancellationTokenSource();
            thread = new Thread(DisposeLoop);
            thread.Start();
        }

        /// <summary>
        /// Get player home map field or any player owned map. If not found, create a new field.
        /// </summary>
        public FieldManager? Get(int mapId = 0, long ownerId = 0, int roomId = 0) {
            SemaphoreSlim mapLock = GetMapLock(mapId);
            mapLock.Wait();
            FieldManager? field;
            try {
                field = GetInternal(mapId, ownerId, roomId);
            } finally {
                mapLock.Release();
            }
            return field;
        }

        // The character's design lab (DesignLabRules): its room while it is open (the owner left it less than
        // DesignLabRules.CloseTime ago), else a new room of the lab map, unless the channel already holds cap open labs
        // (full). null with full false: the room could not be made.
        public FieldManager? GetDesignLab(long characterId, int cap, out bool full) {
            return GetDesignLab(characterId, cap, () => Create(DesignLabRules.MapId), out full);
        }

        internal FieldManager? GetDesignLab(long characterId, int cap, Func<FieldManager?> create, out bool full) {
            const int mapId = DesignLabRules.MapId;
            SemaphoreSlim mapLock = GetMapLock(mapId);
            mapLock.Wait();
            try {
                FieldManager? own = FindDesignLab(characterId);
                full = DesignLabRules.Full(OpenDesignLabs(), cap, own != null);
                if (own != null) {
                    // The owner comes back: the empty time starts over, so the dispose loop (which does not take this
                    // lock) does not close the room between this return and the owner's entry. If it already does,
                    // the entry finds the room retired and is refused.
                    own.fieldEmptySince = null;
                    return own;
                }
                if (full) {
                    return own;
                }

                FieldManager? created = create();
                if (created == null) {
                    return null;
                }
                created.SetDesignLabOwner(characterId);
                fields.GetOrAdd(mapId, _ => new ConcurrentDictionary<int, FieldManager>())[created.RoomId] = created;
                ownerRooms[(mapId, characterId)] = created.RoomId;
                return created;
            } finally {
                mapLock.Release();
            }
        }

        // The character's open design lab; null when it has none (never made, or closed).
        public FieldManager? FindDesignLab(long characterId) {
            return ownerRooms.TryGetValue((DesignLabRules.MapId, characterId), out int roomId)
                   && fields.TryGetValue(DesignLabRules.MapId, out ConcurrentDictionary<int, FieldManager>? labs)
                   && labs.TryGetValue(roomId, out FieldManager? lab) && !lab.Retired && lab.DesignLabOwner == characterId
                ? lab : null;
        }

        // The open design lab room with this room id, whoever owns it; null when there is none.
        public FieldManager? FindDesignLabRoom(int roomId) {
            return roomId != 0 && fields.TryGetValue(DesignLabRules.MapId, out ConcurrentDictionary<int, FieldManager>? labs)
                   && labs.TryGetValue(roomId, out FieldManager? lab) && !lab.Retired && lab.DesignLabOwner != 0
                ? lab : null;
        }

        private int OpenDesignLabs() {
            return fields.TryGetValue(DesignLabRules.MapId, out ConcurrentDictionary<int, FieldManager>? labs)
                ? labs.Values.Count(lab => lab.DesignLabOwner != 0 && !lab.Retired) : 0;
        }

        /// <summary>
        /// The running home field of this owner on this channel, if there is one. Never creates a field.
        /// </summary>
        public HomeFieldManager? FindHome(long ownerId) {
            return homes.TryGetValue(ownerId, out HomeFieldManager? home) && !home.Retired ? home : null;
        }

        // The owners of the homes loaded on this channel.
        public List<long> HomeOwners() {
            return homes.Values.Where(home => !home.Retired).Select(home => home.OwnerId).ToList();
        }

        /// <summary>
        /// Create a new Field instance for the given mapId.
        /// If ownerId is provided, it will be a house field. (Player or Guild house)
        /// If no ownerId is provided, it belongs to the "server".
        /// roomId can be used to create a new instance of the map.
        /// </summary>
        public FieldManager? Create(int mapId, long ownerId = 0, int roomId = 0, InstanceFieldMetadata? instanceFieldMetadata = null) {
            if (FieldMaker is { } make) {
                FieldManager? made = make(mapId, ownerId, roomId);
                if (made != null) {
                    AddField(made);
                }
                return made;
            }

            var sw = new Stopwatch();
            sw.Start();
            if (!MapMetadata.TryGet(mapId, out MapMetadata? metadata)) {
                logger.Error("Loading invalid Map:{MapId}", mapId);
                return null;
            }

            // Without the navmesh file the field's constructor throws in the middle of a move. Refuse here so
            // the caller answers the move with its error and the player stays where they are.
            if (!Navigation.Exists(metadata.XBlock)) {
                logger.Error("Map:{MapId} has no navmesh file ({XBlock}), field not created", mapId, metadata.XBlock);
                return null;
            }

            if (!MapMetadata.TryGetUgc(mapId, out UgcMapMetadata? ugcMetadata)) {
                ugcMetadata = new UgcMapMetadata(mapId, new Dictionary<int, UgcMapGroup>());
            }

            MapEntityMetadata? entities = MapEntities.Get(metadata.XBlock);
            if (entities == null) {
                throw new InvalidOperationException($"Failed to load entities for map: {mapId}");
            }

            switch (instanceFieldMetadata?.Type) {
                case InstanceType.ugcMap:
                    HomeFieldManager homeField = CreateHome(ownerId, metadata, ugcMetadata, entities, NpcMetadata, roomId);
                    logger.Debug("Home Field:{MapId} OwnerId:{OwnerId} Room:{RoomId} initialized in {Time}ms", mapId, ownerId, roomId, sw.ElapsedMilliseconds);

                    if (roomId < 0) { // Decor Planner or Blueprint Designer
                        AddField(homeField);
                    } else {
                        homes.TryAdd(ownerId, homeField);
                    }
                    return homeField;
                    /*case InstanceType.DungeonLobby:
                        DungeonFieldManager? dungeonField = CreateDungeon(ServerTableMetadata.InstanceFieldTable.DungeonRooms[roomId], ownerId);
                        logger.Debug("Dungeon Field:{MapId} OwnerId:{OwnerId} Room:{RoomId} initialized in {Time}ms", mapId, ownerId, roomId, sw.ElapsedMilliseconds);
                        return dungeonField;*/
            }

            var field = new FieldManager(metadata, ugcMetadata, entities, NpcMetadata) {
                InteractEventRunsPlaced = interactEventRunsPlaced,
            };
            context.InjectProperties(field);
            field.Init();

            // Add to fields
            AddField(field);

            logger.Debug("Field:{MapId} OwnerId:{OwnerId} Room:{RoomId} initialized in {Time}ms", mapId, ownerId, field.RoomId, sw.ElapsedMilliseconds);
            return field;

            void AddField(FieldManager field) {
                fields.AddOrUpdate(
                    mapId,
                    _ => new ConcurrentDictionary<int, FieldManager>([new KeyValuePair<int, FieldManager>(field.RoomId, field)]),
                    (_, existingOwnerFields) => {
                        existingOwnerFields.AddOrUpdate(field.RoomId, field, (_, __) => field);
                        return existingOwnerFields;
                    });
            }
        }

        private HomeFieldManager CreateHome(long ownerId, MapMetadata mapMetadata, UgcMapMetadata ugcMetadata, MapEntityMetadata entities, NpcMetadataStorage npcMetadata, int roomId) {
            using GameStorage.Request db = GameStorage.Context();
            Home? home = db.GetHome(ownerId);
            if (home == null) {
                logger.Error("Loading invalid Home:{OwnerId}", ownerId);
                home = new Home();
            }

            var field = new HomeFieldManager(home, mapMetadata, ugcMetadata, entities, npcMetadata, roomId);
            context.InjectProperties(field);
            field.Init();

            return field;
        }

        public DungeonFieldManager? CreateDungeon(DungeonRoomMetadata dungeonMetadata, long ownerId, int size = 1, int partyId = 0,
                                                  bool randomMatch = false) {
            var sw = new Stopwatch();
            sw.Start();

            if (!MapMetadata.TryGet(dungeonMetadata.LobbyFieldId, out MapMetadata? mapMetadata)) {
                logger.Error("Loading invalid Lobby Field Map:{MapId}", dungeonMetadata.LobbyFieldId);
                return null;
            }

            if (!MapMetadata.TryGetUgc(dungeonMetadata.LobbyFieldId, out UgcMapMetadata? ugcMetadata)) {
                ugcMetadata = new UgcMapMetadata(dungeonMetadata.LobbyFieldId, new Dictionary<int, UgcMapGroup>());
            }

            // Every field of the dungeon needs its map data, navmesh file and map entities. Check them all before any
            // field is made, so a missing one refuses the whole dungeon instead of throwing after the lobby exists
            // or making the lobby without that field.
            (int unmadeMapId, FieldEntryRules.DungeonFieldProblem problem) = FieldEntryRules.UnmadeDungeonField(
                dungeonMetadata.LobbyFieldId, dungeonMetadata.FieldIds,
                fieldId => MapMetadata.TryGet(fieldId, out MapMetadata? checkMetadata) ? checkMetadata.XBlock : null,
                Navigation.Exists, xblock => MapEntities.Get(xblock) != null);
            if (problem != FieldEntryRules.DungeonFieldProblem.None) {
                logger.Error("Dungeon:{DungeonId} Map:{MapId} cannot be made ({Problem}), dungeon not created", dungeonMetadata.Id, unmadeMapId, problem);
                return null;
            }

            MapEntityMetadata? entities = MapEntities.Get(mapMetadata.XBlock);
            if (entities == null) {
                throw new InvalidOperationException($"Failed to load entities for map: {dungeonMetadata.LobbyFieldId}");
            }

            var dungeonRoomRecord = new DungeonRoomRecord(dungeonMetadata) {
                RandomMatch = randomMatch,
            };
            var lobbyField = new DungeonFieldManager(dungeonMetadata, mapMetadata, ugcMetadata, entities, NpcMetadata, ownerId, size, partyId) {
                DungeonRoomRecord = dungeonRoomRecord,
                FieldType = FieldType.Default,
            };
            context.InjectProperties(lobbyField);
            lobbyField.Init();

            foreach (int fieldId in dungeonMetadata.FieldIds) {
                if (!MapMetadata.TryGet(fieldId, out mapMetadata)) {
                    logger.Error("Loading invalid Dungeon Field Map:{MapId}", fieldId);
                    continue;
                }

                if (!MapMetadata.TryGetUgc(fieldId, out ugcMetadata)) {
                    ugcMetadata = new UgcMapMetadata(fieldId, new Dictionary<int, UgcMapGroup>());
                }

                entities = MapEntities.Get(mapMetadata.XBlock);
                if (entities == null) {
                    throw new InvalidOperationException($"Failed to load entities for map: {fieldId}");
                }
                var field = new DungeonFieldManager(dungeonMetadata, mapMetadata, ugcMetadata, entities, NpcMetadata, ownerId, size, partyId) {
                    Lobby = lobbyField,
                    DungeonRoomRecord = dungeonRoomRecord,
                    FieldType = FieldType.Dungeon,
                };
                context.InjectProperties(field);
                field.Init();

                lobbyField.RoomFields.TryAdd(fieldId, field);
                subDungeonFields.TryAdd(field.RoomId, field);
            }

            dungeons.TryAdd(lobbyField.RoomId, lobbyField);
            logger.Debug("Dungeon Lobby Field:{MapId} OwnerId:{OwnerId} Room:{RoomId} initialized in {Time}ms", dungeonMetadata.LobbyFieldId, ownerId, lobbyField.RoomId, sw.ElapsedMilliseconds);

            return lobbyField;
        }

        /// <summary>
        /// Whether the dungeon room still runs. Never creates a field.
        /// </summary>
        /// <summary>
        /// A field for a rank duel match, on one of the rank duel maps (RankDuelField.Maps) the server can load. The
        /// map is picked at random. The field tells the world when the match ended.
        /// </summary>
        public FieldManager? CreateRankDuel(int matchId, long first, long second) {
            int[] maps = RankDuelField.Maps
                .Where(mapId => MapMetadata.TryGet(mapId, out MapMetadata? map) && !map.Property.NotInPlayedClient && Navigation.Exists(map.XBlock))
                .ToArray();
            if (maps.Length == 0) {
                logger.Error("No rank duel map can be loaded");
                return null;
            }

            int mapId = maps[Random.Shared.Next(maps.Length)];
            SemaphoreSlim mapLock = GetMapLock(mapId);
            mapLock.Wait();
            try {
                FieldManager? field = Create(mapId);
                field?.StartRankDuel(matchId, first, second, id => World.Pvp(new Maple2.Server.World.Service.PvpRequest {
                    End = new Maple2.Server.World.Service.PvpRequest.Types.End { MatchId = id },
                }, deadline: DateTime.UtcNow.AddSeconds(10)), id => World.Pvp(new Maple2.Server.World.Service.PvpRequest {
                    Observable = new Maple2.Server.World.Service.PvpRequest.Types.Observable { MatchId = id },
                }, deadline: DateTime.UtcNow.AddSeconds(10)));
                return field;
            } finally {
                mapLock.Release();
            }
        }

        // Whether the PvP match field of this room (a rank duel that still takes its duelists, an individual arena, or
        // a guild vs game match whose game has not ended) still runs on this channel. Never creates a field.
        public bool HasPvpMatch(int roomId) {
            return fields.Values.Any(mapFields => mapFields.TryGetValue(roomId, out FieldManager? field) && !field.Retired
                                                  && (field.RankDuel is { Runs: true } || field.Arena != null
                                                      || field.GuildVsGame is { MatchId: > 0, State.Ended: false }
                                                      || (field.GuildPvp != null && field.PvpZone is not { Ended: true })));
        }

        // A field for a guild championship match (World GuildPvpLookup): a new room of the guild arena (64000001, the
        // map of the guildpvp_* trophies), its guilds the two of the match. The zone tells the World when it ended.
        public const int GuildPvpMapId = 64000001;

        public FieldManager? CreateGuildPvp(int matchId, long guildA, long guildB) {
            SemaphoreSlim mapLock = GetMapLock(GuildPvpMapId);
            mapLock.Wait();
            try {
                FieldManager? field = Create(GuildPvpMapId);
                field?.SetGuildPvp(new GuildPvpFieldMatch(matchId, guildA, guildB, end => World.Guild(new Maple2.Server.World.Service.GuildRequest {
                    PvpEnd = end,
                }, deadline: DateTime.UtcNow.AddSeconds(10))));
                return field;
            } finally {
                mapLock.Release();
            }
        }

        // The home OX quiz events of this channel (Key: the host's account id, the same as its home's owner id).
        private readonly ConcurrentDictionary<long, UgcOxEvent> ugcOxEvents = [];

        // A new room of the OX quiz stadium for this event; the event is registered under its host. Null when the
        // stadium cannot be made.
        public FieldManager? CreateUgcOxStadium(UgcOxEvent ox) {
            SemaphoreSlim mapLock = GetMapLock(UgcOxRules.StadiumMapId);
            mapLock.Wait();
            try {
                FieldManager? field = Create(UgcOxRules.StadiumMapId);
                if (field == null) {
                    return null;
                }
                field.SetUgcOx(ox);
                ox.StadiumRoomId = field.RoomId;
                // One event per host: a live one is never replaced (CreateRefusal checks it first on the host's own
                // session; this holds it by itself). The unused room is swept as a disposed field.
                if (!ugcOxEvents.TryAdd(ox.HostAccountId, ox)) {
                    field.Dispose();
                    return null;
                }
                return field;
            } finally {
                mapLock.Release();
            }
        }

        // The open event this host runs. An event whose stadium is gone (disposed when it stayed empty) or which
        // ended is taken out here, with its portal in the host's home.
        public UgcOxEvent? FindUgcOx(long hostAccountId) {
            if (!ugcOxEvents.TryGetValue(hostAccountId, out UgcOxEvent? ox)) {
                return null;
            }
            if (ox.Open && FindUgcOxStadium(ox) != null) {
                return ox;
            }
            RemoveUgcOx(ox);
            return null;
        }

        // The stadium room of this event, while it runs.
        public FieldManager? FindUgcOxStadium(UgcOxEvent ox) {
            if (!fields.TryGetValue(UgcOxRules.StadiumMapId, out ConcurrentDictionary<int, FieldManager>? rooms)
                || !rooms.TryGetValue(ox.StadiumRoomId, out FieldManager? field)) {
                return null;
            }
            return !field.Retired && field.UgcOx == ox ? field : null;
        }

        // Takes the event out without a game end (a failed create, a stadium gone empty): it never reached the
        // script's EndGame, so every entrant gets its fee back, whether or not the host had started.
        public void RemoveUgcOx(UgcOxEvent ox) {
            CloseUgcOx(ox, [], refundAll: false, stadium: FindUgcOxStadium(ox), gameEnded: false);
        }

        /// <summary>
        /// Ends the event: its money is settled (UgcOxEvent.Settle, once) under the event's lock and paid after it, so
        /// it moves once and no db or World call runs under the lock, and its portal leaves the host's home. A payee in the stadium, or online on this channel when a
        /// stadium player can look it up, is paid at once with the client's notice; anyone else, and everyone when
        /// refundAll (the shutdown, when sessions may already be saved), by mail. Every payment is logged.
        /// </summary>
        public void CloseUgcOx(UgcOxEvent ox, IReadOnlyCollection<long> winners, bool refundAll, FieldManager? stadium, bool gameEnded = true) {
            IReadOnlyList<UgcOxPayment>? payments;
            long pot;
            lock (ox.Lock) {
                pot = ox.Pot;
                payments = ox.Settle(winners, refundAll, gameEnded);
            }
            if (payments != null) {
                logger.Information("OX quiz event of {HostCharacterId} settled: pot {Pot}, {Count} payments (refund all: {RefundAll}, game ended: {GameEnded})",
                    ox.HostCharacterId, pot, payments.Count, refundAll, gameEnded);
                GameSession?[] payees = payments.Select(payment => refundAll ? null : OnlinePayee(payment.CharacterId, stadium)).ToArray();
                UgcOxPaid[] paid = PayUgcOxNow(payments, payees);
                for (int i = 0; i < payments.Count; i++) {
                    TellUgcOx(ox, payments[i], payees[i], paid[i]);
                }
            }
            if (!ugcOxEvents.TryRemove(new KeyValuePair<long, UgcOxEvent>(ox.HostAccountId, ox))) {
                return;
            }
            HomeFieldManager? home = FindHome(ox.HostAccountId);
            if (home != null && ox.HomePortalObjectId != 0) {
                home.RemovePortal(ox.HomePortalObjectId);
            }
        }

        private static GameSession? OnlinePayee(long characterId, FieldManager? stadium) {
            if (stadium == null) {
                return null;
            }
            GameSession? payee = stadium.Players.Values.FirstOrDefault(player => player.Value.Character.Id == characterId)?.Session;
            if (payee == null && stadium.Players.Values.FirstOrDefault() is { } any
                && any.Session.FindSession(characterId, out GameSession? other)) {
                payee = other;
            }
            return payee;
        }

        // What became of a payment: tell is set when it is stored in its payee's wallet, unknown when the database did not
        // say whether it is. Neither: a mail brings it.
        private readonly record struct UgcOxPaid(Action? Tell, bool Unknown);

        // The notice of a payment that is stored, or its mail.
        private void TellUgcOx(UgcOxEvent ox, UgcOxPayment payment, GameSession? payee, UgcOxPaid paid) {
            if (payee != null && paid.Tell != null) {
                paid.Tell();
                // The result window of the stadium's end_mini_game lists the mesos the player earned: a prize or a commission
                // counts, a refunded fee is the player's own money.
                if (payment.Kind != UgcOxPaymentKind.Refund && payee.MiniGameRecord is { } record) {
                    record.Rewards[DungeonRewardType.Meso] = (int) Math.Min(record.Rewards[DungeonRewardType.Meso] + payment.Amount, int.MaxValue);
                }
                payee.Send(NoticePacket.Message(new InterfaceText(UgcOxRules.PaymentText(payment.Kind), $"{payment.Amount}")));
                logger.Information("OX quiz event of {HostCharacterId}: {Kind} of {Amount} mesos paid to {CharacterId}",
                    ox.HostCharacterId, payment.Kind, payment.Amount, payment.CharacterId);
                return;
            }
            if (paid.Unknown) {
                // The database did not say whether the mesos are in the payee's row: a mail could pay them twice.
                logger.Error("OX quiz event of {HostCharacterId}: {Kind} of {Amount} mesos for {CharacterId}: the store's outcome is not known, not mailed",
                    ox.HostCharacterId, payment.Kind, payment.Amount, payment.CharacterId);
                return;
            }
            try {
                using GameStorage.Request db = GameStorage.Context();
                Mail? mail = db.CreateMail(UgcOxRules.PaymentMail(payment));
                if (mail == null) {
                    logger.Error("OX quiz event of {HostCharacterId}: {Kind} of {Amount} mesos for {CharacterId} could not be mailed",
                        ox.HostCharacterId, payment.Kind, payment.Amount, payment.CharacterId);
                    return;
                }
                logger.Information("OX quiz event of {HostCharacterId}: {Kind} of {Amount} mesos mailed to {CharacterId} ({MailId})",
                    ox.HostCharacterId, payment.Kind, payment.Amount, payment.CharacterId, mail.Id);
                try {
                    World.NotifyMail(payment.CharacterId, mail.Id);
                } catch { /* ignored: the mail is there at the next login */ }
            } catch (Exception ex) {
                logger.Error(ex, "OX quiz event of {HostCharacterId}: {Kind} of {Amount} mesos for {CharacterId} could not be mailed",
                    ox.HostCharacterId, payment.Kind, payment.Amount, payment.CharacterId);
            }
        }

        // The payees' stores that run at the same time (chosen here): each is mostly a wait for the World's lock and the
        // database's commit.
        private const int UgcOxStores = 8;

        // The mesos into the online payees' wallets, stored at once: the entrants' fees are stored already and nothing else
        // keeps the event. One store for each payee. The field waits for them (the result window that follows shows what
        // was paid), so they run beside each other: one after the other, 50 winners held the field's thread for all 50.
        // No payment is told here.
        private UgcOxPaid[] PayUgcOxNow(IReadOnlyList<UgcOxPayment> payments, GameSession?[] payees) {
            var paid = new UgcOxPaid[payments.Count];
            IGrouping<GameSession, int>[] stores = Enumerable.Range(0, payments.Count).Where(i => payees[i] != null)
                .GroupBy(i => payees[i]!).ToArray();
            if (stores.Length == 1) {
                Pay(stores[0]);
            } else {
                Parallel.ForEach(stores, new ParallelOptions { MaxDegreeOfParallelism = UgcOxStores }, Pay);
            }
            return paid;

            void Pay(IGrouping<GameSession, int> store) {
                GameSession payee = store.Key;
                bool unknown = false;
                try {
                    var pay = new StoredPay(payee);
                    (int Index, Action Tell)[] tells = store.Select(i => (i, pay.Mesos(payments[i].Amount))).ToArray();
                    if (payee.TrySavePurchase(pay.Write, undo: () => {
                            unknown = payee.StoreUnknown;
                            pay.TakeBack();
                        }, out _)) {
                        foreach ((int index, Action tell) in tells) {
                            paid[index] = new UgcOxPaid(tell, false);
                        }
                        return;
                    }
                } catch (Exception ex) {
                    // The others are still paid. Whether this one is stored cannot be told from here.
                    unknown = true;
                    logger.Error(ex, "OX quiz: the store of {CharacterId}'s payments failed", payee.CharacterId);
                }
                foreach (int index in store) {
                    paid[index] = new UgcOxPaid(null, unknown);
                }
            }
        }

        // A field for a guild vs game match (World GuildVsGameLookup): a new room of the guild vs game map (the
        // instance field of type GuildVsGame, 66200001), its teams the two guilds. The field tells the World when the
        // game ended.
        public FieldManager? CreateGuildVsGame(int matchId, long blueGuildId, long redGuildId) {
            int mapId = ServerTableMetadata.InstanceFieldTable.Entries.Values
                .Where(entry => entry.Type == InstanceType.GuildVsGame).Select(entry => entry.MapId).Order().FirstOrDefault();
            if (mapId == 0) {
                logger.Error("No guild vs game map in the instance field table");
                return null;
            }
            SemaphoreSlim mapLock = GetMapLock(mapId);
            mapLock.Wait();
            try {
                FieldManager? field = Create(mapId);
                field?.StartGuildVsGame().SetMatch(matchId, blueGuildId, redGuildId, id => Task.Run(() => {
                    try {
                        World.Guild(new Maple2.Server.World.Service.GuildRequest {
                            VsGameEnd = new Maple2.Server.World.Service.GuildRequest.Types.VsGameEnd { MatchId = id },
                        }, deadline: DateTime.UtcNow.AddSeconds(10));
                    } catch (Exception ex) {
                        logger.Warning(ex, "Guild vs game match {MatchId}: the end was not sent", id);
                    }
                }));
                return field;
            } finally {
                mapLock.Release();
            }
        }

        /// <summary>
        /// A field for an individual arena match: a new room of the arena's fieldID (individualarena.xml). The map's
        /// own script runs the round; the field tells the world when its PvP zone ended.
        /// </summary>
        public FieldManager? CreateArena(int matchId, int arenaType, IReadOnlyList<long> characters, IReadOnlyDictionary<long, long>? units = null) {
            IndividualArenaTable.Entry? arena = arenaType == MapleSurvivalRules.Arena ? MapleSurvivalRules.Entry : null;
            if (arena == null && (TableMetadata == null || !TableMetadata.IndividualArenaTable.Entries.TryGetValue(arenaType, out arena))) {
                logger.Error("Arena {Arena} is not in the arena table", arenaType);
                return null;
            }
            SemaphoreSlim mapLock = GetMapLock(arena.FieldId);
            mapLock.Wait();
            try {
                FieldManager? field = Create(arena.FieldId);
                field?.StartArena(matchId, arena, characters, id => World.Pvp(new Maple2.Server.World.Service.PvpRequest {
                    End = new Maple2.Server.World.Service.PvpRequest.Types.End { MatchId = id, Arena = arenaType },
                }, deadline: DateTime.UtcNow.AddSeconds(10)));
                if (field?.Arena != null && units != null) {
                    field.Arena.Units = units;
                }
                return field;
            } finally {
                mapLock.Release();
            }
        }

        public bool HasDungeon(int roomId) {
            return dungeons.TryGetValue(roomId, out DungeonFieldManager? dungeon) && !dungeon.Retired;
        }

        /// <summary>
        /// The lobby or room field of mapId in a running room the character entered (FieldEntryRules.RejoinedField).
        /// Never creates a field.
        /// </summary>
        public DungeonFieldManager? FindDungeonField(long characterId, int mapId) {
            return FieldEntryRules.RejoinedField(dungeons.Values.Where(lobby => !lobby.Retired)
                .Select(lobby => new FieldEntryRules.RunningRoom<DungeonFieldManager>(lobby.RoomId,
                    lobby.DungeonRoomRecord.UserResults.ContainsKey(characterId), lobby.MapId, lobby, lobby.RoomFields)), mapId);
        }

        public MigrationError DestroyDungeon(int roomId) {
            if (!dungeons.TryGetValue(roomId, out DungeonFieldManager? dungeon)) {
                return MigrationError.s_move_err_dungeon_not_exist;
            }

            return DisposeDungeon(dungeon);
        }

        /// <summary>
        /// Disposes the field managers that have no players and have been empty for more than 10 minutes.
        /// </summary>
        // An empty home field whose cubes are not the home's any more (HomeFieldManager.Outdated): a model house or
        // interior package was applied since (RequestHome 3 deletes the cubes the field still holds and places the
        // template's), so the field is not entered and the home is loaded again. Without this the owner came back to
        // the old cubes for the field's empty time, and leaving saved the old list over the new rows. Before, this
        // was told by the home's name (a field loaded unnamed, a home named now), which missed a field loaded while
        // the home was named. Chosen here: a field that has players, or a player loading its map (TryRetire), keeps
        // them and stays; it saves nothing for the owner (CommitPlot) and is loaded again once empty.
        private bool Outdated(HomeFieldManager field) {
            if (!field.Players.IsEmpty) {
                return false;
            }
            using GameStorage.Request db = GameStorage.Context();
            return field.Outdated(db);
        }

        // One field's failing dispose is logged; the loop keeps disposing the others (an exception here would end
        // the loop's thread and the channel with it). The caller takes the field out of its list in either case: a
        // field whose dispose failed is not disposed again (FieldManager.Dispose runs once) and must not be entered.
        private void DisposeLogged(FieldManager field) {
            try {
                field.Dispose();
            } catch (Exception e) {
                logger.Error(e, "Failed to dispose field {MapId} {RoomId}", field.MapId, field.RoomId);
            }
        }

        // Closes the field unless a player is in it or on the way in (FieldManager.TryRetire): it then stays, and its
        // empty time starts over.
        private void CloseField(int mapId, int roomId, FieldManager field) {
            if (!field.TryRetire()) {
                field.fieldEmptySince = null;
                return;
            }
            field.ForgetWorldBoss(); // a boss nobody fights any more goes with its field
            DisposeLogged(field);
            RemoveField(mapId, roomId, field);
        }

        private void RemoveField(int mapId, int roomId, FieldManager field) {
            bool success = fields.TryGetValue(mapId, out ConcurrentDictionary<int, FieldManager>? mapFields)
                           && mapFields.TryRemove(new KeyValuePair<int, FieldManager>(roomId, field));
            foreach (((int MapId, long OwnerId) key, int ownerRoomId) in ownerRooms) {
                if (key.MapId == mapId && ownerRoomId == roomId) {
                    // Only the pair seen: GetOwnerRoom may have stored a new room for the key since.
                    ownerRooms.TryRemove(new KeyValuePair<(int MapId, long OwnerId), int>(key, ownerRoomId));
                }
            }
            logger.Debug("Field {MapId}, RoomId {RoomId}, removed: {Success}", mapId, roomId, success);
        }

        private void DisposeLoop() {
            while (!cancel.IsCancellationRequested) {
                while (retired.TryDequeue(out FieldManager? old)) {
                    DisposeLogged(old);
                }
                foreach ((int mapId, ConcurrentDictionary<int, FieldManager> fieldList) in fields) {
                    foreach ((int roomId, FieldManager field) in fieldList) {
                        if (!field.Players.IsEmpty) {
                            logger.Verbose("Field {MapId} {RoomId} has players", field.MapId, field.RoomId);
                            field.fieldEmptySince = null;
                            continue;
                        }

                        if (field.StaysOpen) {
                            logger.Verbose("Field {MapId} {RoomId} has ad balloons or a field boss", field.MapId, field.RoomId);
                            field.fieldEmptySince = null;
                            continue;
                        }

                        Model.RoomTimer? roomTimer = field.RoomTimer;
                        // A timer that does not close the room (a dungeon without isExpireTimeOut, or a stopped
                        // time) leaves the room to the empty-field rule.
                        if (roomTimer is null || !roomTimer.ExpiresRoom || roomTimer.Clock.Stopped) {
                            if (field.fieldEmptySince is null) {
                                logger.Verbose("Field {MapId} {RoomId} is empty, starting timer", field.MapId, field.RoomId);
                                field.fieldEmptySince = DateTime.UtcNow;
                            } else if (DesignLabRules.EmptyTimeOver(field.fieldEmptySince, DateTime.UtcNow, field.DesignLabOwner != 0)) {
                                // A design lab closes sooner than other fields (DesignLabRules.CloseTime).
                                logger.Debug("Field {MapId} {RoomId} has been empty for more than {Time}, disposing", field.MapId, field.RoomId, DesignLabRules.EmptyTime(field.DesignLabOwner != 0));
                                CloseField(mapId, roomId, field);
                            }
                            continue;
                        }

                        if (roomTimer.Expired(field.FieldTick)) {
                            logger.Debug("Field {MapId} {RoomId} room timer expired, disposing", field.MapId, field.RoomId);
                            CloseField(mapId, roomId, field);
                        } else {
                            logger.Verbose("Field {MapId} {RoomId} room timer has not expired", field.MapId, field.RoomId);
                        }
                    }
                }

                // remove fields disposed elsewhere (a room timer closes its own field)
                foreach ((int mapId, ConcurrentDictionary<int, FieldManager> fieldList) in fields) {
                    foreach ((int roomId, FieldManager field) in fieldList) {
                        if (field.Disposed) {
                            RemoveField(mapId, roomId, field);
                        }
                    }
                }

                // An OX quiz event whose stadium was disposed (it stayed empty) is closed and its money settled.
                foreach (UgcOxEvent ox in ugcOxEvents.Values) {
                    if (FindUgcOxStadium(ox) == null) {
                        RemoveUgcOx(ox);
                    }
                }

                foreach ((long ownerId, HomeFieldManager homeField) in homes) {
                    if (homeField.Disposed) {
                        homes.TryRemove(new KeyValuePair<long, HomeFieldManager>(ownerId, homeField));
                        continue;
                    }

                    if (!homeField.Players.IsEmpty) {
                        logger.Verbose("Home Field {MapId} Owner: {OwnerId} has players", homeField.MapId, homeField.OwnerId);
                        homeField.fieldEmptySince = null;
                        continue;
                    }

                    if (homeField.fieldEmptySince is null) {
                        logger.Verbose("Home Field {MapId} Owner: {OwnerId} is empty, starting timer", homeField.MapId, homeField.OwnerId);
                        homeField.fieldEmptySince = DateTime.UtcNow;
                    } else if (DateTime.UtcNow - homeField.fieldEmptySince > Constant.FieldDisposeEmptyTime) {
                        logger.Debug("Field {MapId} {OwnerId} has been empty for more than {Time}, disposing", homeField.MapId, homeField.OwnerId, Constant.FieldDisposeEmptyTime);
                        if (!homeField.TryRetire()) {
                            homeField.fieldEmptySince = null;
                            continue;
                        }
                        DisposeLogged(homeField);
                        bool success = homes.TryRemove(new KeyValuePair<long, HomeFieldManager>(ownerId, homeField));
                        logger.Debug("Home {OwnerId} removed: {Success}", ownerId, success);
                    }
                }

                foreach (DungeonFieldManager dungeonField in dungeons.Values) {
                    // Calculate total players across lobby + sub fields
                    int totalPlayers = dungeonField.Players.Count + dungeonField.RoomFields.Values.Sum(r => r.Players.Count);
                    if (totalPlayers > 0) {
                        // Active dungeon, reset empty timer
                        dungeonField.fieldEmptySince = null;
                        logger.Verbose("Dungeon Lobby {LobbyMapId} Room:{RoomId} has players (Total={Total})", dungeonField.MapId, dungeonField.RoomId, totalPlayers);
                        continue;
                    }

                    // Empty dungeon lobby (and its rooms)
                    if (dungeonField.fieldEmptySince is null) {
                        dungeonField.fieldEmptySince = DateTime.UtcNow;
                        logger.Verbose("Dungeon Lobby {LobbyMapId} Room:{RoomId} empty, starting grace timer {Grace}", dungeonField.MapId, dungeonField.RoomId, Constant.DungeonDisposeEmptyTime);
                        continue;
                    }

                    TimeSpan emptyFor = DateTime.UtcNow - dungeonField.fieldEmptySince.Value;
                    if (emptyFor < Constant.DungeonDisposeEmptyTime) {
                        logger.Verbose("Dungeon Lobby {LobbyMapId} Room:{RoomId} empty for {Elapsed}/{Grace}, waiting", dungeonField.MapId, dungeonField.RoomId, emptyFor, Constant.DungeonDisposeEmptyTime);
                        continue;
                    }

                    // Grace period passed -> dispose
                    MigrationError result = DisposeEmptyDungeon(dungeonField);
                    if (result != MigrationError.ok) {
                        // A player is on the way into one of its fields.
                        dungeonField.fieldEmptySince = null;
                    }
                    logger.Debug("Dungeon Grace Dispose attempt LobbyMap:{LobbyMapId} Room:{RoomId} Result:{Result}", dungeonField.MapId, dungeonField.RoomId, result);
                }

                logger.Verbose("Field dispose loop sleeping for {Interval}ms", Constant.FieldDisposeLoopInterval);
                try {
                    Task.Delay(Constant.FieldDisposeLoopInterval, cancel.Token).Wait(cancel.Token);
                } catch {
                    /* Do nothing */
                }
            }
        }

        /// <summary>
        /// A room empty for its grace time is closed, and the party's room flag goes with it, as at the run's result
        /// (DungeonFieldManager.EndPartyRoom): a room left without a result (everyone went out, or its time ran out
        /// and sent the players back) kept the party's room set, so the party's search was refused with error 43
        /// until the leader reset a room that no longer existed. World clears it only when the party still has this
        /// room set. Not on the leader's reset (DestroyDungeon), which sets the party's room itself.
        /// </summary>
        internal MigrationError DisposeEmptyDungeon(DungeonFieldManager dungeon) {
            MigrationError result = DisposeDungeon(dungeon);
            if (result == MigrationError.ok) {
                dungeon.EndPartyRoom(World);
            }
            return result;
        }

        private MigrationError DisposeDungeon(DungeonFieldManager dungeon) {
            // A player whose client still loads one of the room's fields counts as inside.
            if (!TryRetireAll(dungeon.RoomFields.Values.Prepend(dungeon))) {
                return MigrationError.s_move_err_InsideDungeonUser;
            }

            // The leader's reset (DestroyDungeon) runs this too: a field that fails to close must not leave the room listed.
            DisposeLogged(dungeon);

            List<int> roomIds = dungeon.RoomFields.Values.Select(x => x.RoomId).ToList();
            foreach (DungeonFieldManager roomField in dungeon.RoomFields.Values) {
                DisposeLogged(roomField);
                subDungeonFields.TryRemove(roomField.RoomId, out _);
            }
            dungeons.TryRemove(dungeon.RoomId, out _);
            logger.Debug("Dungeon disposed room Ids: {lobbyRoomId}, {roomIds}", dungeon.RoomId, string.Join(",", roomIds));
            return MigrationError.ok;
        }

        public void Dispose() {
            StopBuilding();

            // The shutdown gives every entrant of an OX quiz event its fee back, by mail (CloseUgcOx). A crash
            // cannot: the event lives in memory only (FORK.md).
            foreach (UgcOxEvent ox in ugcOxEvents.Values) {
                CloseUgcOx(ox, [], refundAll: true, stadium: null);
            }

            foreach (ConcurrentDictionary<int, FieldManager> fields in fields.Values) {
                foreach (FieldManager field in fields.Values) {
                    DisposeLogged(field);
                }
            }

            foreach (DungeonFieldManager dungeon in dungeons.Values) {
                DisposeLogged(dungeon);
            }

            foreach (DungeonFieldManager subDungeon in subDungeonFields.Values) {
                DisposeLogged(subDungeon);
            }

            foreach (HomeFieldManager home in homes.Values) {
                DisposeLogged(home);
            }

            foreach (KeyValuePair<int, SemaphoreSlim> locks in mapLocks) {
                locks.Value.Dispose();
            }

            fields.Clear();
            homes.Clear();
            dungeons.Clear();
            subDungeonFields.Clear();
            cancel.Cancel();
            thread.Join();
            // A home retired since the loop's last pass is disposed too. Before, it was left undisposed at shutdown.
            while (retired.TryDequeue(out FieldManager? old)) {
                DisposeLogged(old);
            }
        }

        private SemaphoreSlim GetMapLock(int mapId) {
            return mapLocks.GetOrAdd(mapId, _ => new SemaphoreSlim(1, 1));
        }

        private FieldManager? GetInternal(int mapId, long ownerId = 0, int roomId = 0) {
            if (roomId != 0) { // Specified room
                FieldManager? foundField = FindRoom();
                if (foundField is { Retired: false }) {
                    return foundField;
                }
                // A dungeon room that closes is not made again as a plain field of its map.
                if (foundField is DungeonFieldManager) {
                    return null;
                }
                // A rank duel room that is gone (disposed since the arrival checked it) is not made again as a
                // plain field: the arrival fails and takes its fallback field.
                if (!FieldEntryRules.MakesMissingRoom(mapId, PvpMatchMaps.All(TableMetadata))) {
                    return null;
                }
            }

            if (ServerTableMetadata.InstanceFieldTable.Entries.TryGetValue(mapId, out InstanceFieldMetadata? metadata)) {
                switch (metadata.Type) {
                    case InstanceType.ugcMap: // this is both homes and UGD. Currently just doing homes.
                        // A planner is asked for with a negative room, and each has a room of its own. A room above 0
                        // is the one a player to go to stands in (PlayerWarpUtil.GoToPlayer): a planner's is found
                        // above, and the home's is the home that runs, not a second one of it.
                        if (roomId < 0) {
                            return Create(mapId, ownerId: ownerId, roomId: roomId, instanceFieldMetadata: metadata);
                        }
                        if (!homes.TryGetValue(ownerId, out HomeFieldManager? homeField)) {
                            return Create(mapId, ownerId: ownerId, instanceFieldMetadata: metadata);
                        }
                        if (homeField.Retired || (Outdated(homeField) && homeField.TryRetire())) {
                            // It closes, or its cubes are not the home's: a model house replaced them in the database
                            // (InitNewHome).
                            homes.TryRemove(new KeyValuePair<long, HomeFieldManager>(ownerId, homeField));
                            retired.Enqueue(homeField);
                            return Create(mapId, ownerId: ownerId, instanceFieldMetadata: metadata);
                        }
                        return homeField;
                    case InstanceType.DungeonLobby:
                        return Create(mapId, ownerId: ownerId, roomId: roomId); // TODO: this should never happen.
                    case InstanceType.channelScale:
                        if (fields.TryGetValue(mapId, out ConcurrentDictionary<int, FieldManager>? scalingFields)
                            && scalingFields.Values.FirstOrDefault(f => !f.Retired) is { } scalingField) {
                            return scalingField;
                        }
                        break;
                    default:
                        if (FieldEntryRules.HasOwnerRoom(metadata.Type, ownerId, roomId)) {
                            return GetOwnerRoom();
                        }
                        if (FieldEntryRules.NewFieldPerEntry(metadata.Type, ownerId, roomId)) {
                            return Create(mapId);
                        }
                        break;
                }
            }

            if (!fields.TryGetValue(mapId, out ConcurrentDictionary<int, FieldManager>? mapFields)) {
                return Create(mapId, ownerId: ownerId, roomId: roomId);
            }

            if (roomId == 0 && !mapFields.IsEmpty) {
                // A rank duel's field is entered only by its match (with its room id), an OX quiz stadium only by its
                // event's portal, a design lab only by its owner's command.
                FieldManager? firstField = mapFields.Values.FirstOrDefault(mapField => !mapField.Retired && mapField.RankDuel is null && mapField.Arena is null && mapField.UgcOx is null
                    && mapField.DesignLabOwner == 0);
                if (firstField != null) {
                    return firstField;
                }
            }

            return mapFields.TryGetValue(roomId, out FieldManager? field) && !field.Retired ? field :
                Create(mapId, ownerId: ownerId, roomId: roomId);

            // One room of the map per owner (a guild): the owner's room while it runs, else a new one.
            // Called under the map's lock.
            FieldManager? GetOwnerRoom() {
                if (ownerRooms.TryGetValue((mapId, ownerId), out int ownerRoomId)
                    && fields.TryGetValue(mapId, out ConcurrentDictionary<int, FieldManager>? ownerFields)
                    && ownerFields.TryGetValue(ownerRoomId, out FieldManager? ownerField) && !ownerField.Retired) {
                    return ownerField;
                }

                FieldManager? created = Create(mapId);
                if (created != null) {
                    ownerRooms[(mapId, ownerId)] = created.RoomId;
                }
                return created;
            }

            FieldManager? FindRoom() {
                if (fields.TryGetValue(mapId, out ConcurrentDictionary<int, FieldManager>? roomFields) && roomFields.TryGetValue(roomId, out FieldManager? field)) {
                    return field;
                }

                if (subDungeonFields.TryGetValue(roomId, out DungeonFieldManager? subDungeonField)) {
                    return subDungeonField;
                }

                return dungeons.TryGetValue(roomId, out DungeonFieldManager? dungeonField) ? dungeonField : null;
            }
        }
    }
}
