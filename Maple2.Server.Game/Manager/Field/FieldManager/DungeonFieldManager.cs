using System.Collections.Concurrent;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Model;
using Grpc.Core;
using Maple2.Server.Game.Packets;
using Maple2.Server.World.Service;
using Maple2.Tools;
using Serilog;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Game.Manager.Field;

public class DungeonFieldManager : FieldManager {
    private readonly ILogger resultLogger = Log.Logger.ForContext<DungeonFieldManager>();
    public readonly DungeonRoomMetadata DungeonMetadata;
    public DungeonFieldManager? Lobby { get; init; }
    public readonly ConcurrentDictionary<int, DungeonFieldManager> RoomFields = [];
    // The give-up flag the field's script set (dungeon_enable_give_up), for players who enter after it.
    public bool GiveUpEnabled;
    public required DungeonRoomRecord DungeonRoomRecord { get; init; }
    public int PartyId { get; init; }

    public DungeonFieldManager(DungeonRoomMetadata dungeonMetadata, MapMetadata mapMetadata, UgcMapMetadata ugcMetadata, MapEntityMetadata entities, NpcMetadataStorage npcMetadata, long ownerId = 0, int size = 1, int partyId = 0)
        : base(mapMetadata, ugcMetadata, entities, npcMetadata, ownerId) {
        DungeonMetadata = dungeonMetadata;
        if (dungeonMetadata.LobbyFieldId == mapMetadata.Id) {
            Lobby = this;
        }
        DungeonId = dungeonMetadata.Id;
        Size = size;
        PartyId = partyId;
    }

    /// <summary>
    /// Whether everybody the lobby waits for stands in it (DungeonRoomRules.LobbyComplete), from the party of a player
    /// who stands in the field. While the only ones here have a party the World server has not answered for, or not whole
    /// (PartyManager.ReloadPending), it is not known who is missing: the lobby then waits for as many players as the room
    /// was made for.
    /// </summary>
    public bool LobbyComplete() {
        ICollection<FieldPlayer> players = Players.Values;
        HashSet<long> present = players.Select(player => player.Value.Character.Id).ToHashSet();
        if (PartyId == 0) {
            return DungeonRoomRules.LobbyComplete(null, present);
        }

        PartyManager[] parties = players.Select(player => player.Session.Party).OfType<PartyManager>().ToArray();
        Party? party = parties.FirstOrDefault(manager => manager.Id == PartyId && !manager.ReloadPending)?.Party;
        if (party == null && parties.Any(manager => manager.ReloadPending)) {
            return present.Count >= Math.Max(1, Size);
        }
        return DungeonRoomRules.LobbyComplete(party, present);
    }

    /// <summary>
    /// The room timer of a dungeon room (DungeonRoom timerType, durationTick): none for timerType none or no duration.
    /// </summary>
    public static RoomTimerType? RoomTimerTypeOf(DungeonTimerType timerType, int durationTick) {
        if (durationTick <= 0) {
            return null;
        }
        return timerType switch {
            DungeonTimerType.clock => RoomTimerType.Clock,
            DungeonTimerType.gauge => RoomTimerType.Gauge,
            _ => null,
        };
    }

    /// <summary>
    /// Whether this room fights a boss now, on any of its fields: a living boss with a target, or one that was hurt
    /// and has not left its battle. A boss that is in battle from its spawn on and that no one has reached yet does
    /// not count. Nor does one nobody fights any more: with no living player on its field (they left or died; a field
    /// with no player does not run, so its boss would keep its target for the rest of the run), or with no target taken
    /// and no damage between it and anyone for BossFightMs (a boss that cannot be reached, or one that by its tag stays
    /// in battle until it dies). The time is chosen here: above the pauses of a fight, and the party is not held longer
    /// than that by a boss that hangs.
    /// </summary>
    public bool FightsBoss() {
        DungeonFieldManager lobby = Lobby ?? this;
        return HasFoughtBoss(this) || HasFoughtBoss(lobby) || lobby.RoomFields.Values.Any(HasFoughtBoss);
    }

    internal const int BossFightMs = 60_000;

    private static bool HasFoughtBoss(FieldManager field) {
        if (field.Players.Values.All(player => player.IsDead)) {
            return false;
        }
        long now = Environment.TickCount64; // the field's own tick stands still with no player on it
        return field.Mobs.Values.Any(npc => {
            if (!npc.Value.IsBoss || npc.IsDead || now - npc.BattleState.EngagedTick >= BossFightMs) {
                return false;
            }
            Stat health = npc.Stats.Values[BasicAttribute.Health];
            return npc.BattleState.TargetId != 0 || (npc.BattleState.InBattle && health.Current < health.Total);
        });
    }

    // The room's one clock, kept by the lobby for every field of the room (RoomClock).
    private RoomTimerClock? roomClock;

    /// <summary>
    /// The clock of the room this field belongs to: the room's durationTick counts once for the whole run, so a
    /// stage entered later gets the time left, not a new limit.
    /// </summary>
    public RoomTimerClock RoomClock() {
        DungeonFieldManager keeper = Lobby ?? this;
        // The room's fields run on their own threads: the first to ask makes the clock.
        Interlocked.CompareExchange(ref keeper.roomClock, new RoomTimerClock(DungeonMetadata.DurationTick), null);
        return keeper.roomClock!;
    }

    // isExpireTimeOut: the room is closed when its time runs out. Without it the time running out
    // is only the dungeon_timeout condition, and the room's script decides what follows.
    // A lobby that is not one of the room's fields (fieldIDs) is the waiting map before the run: it has no timer,
    // the time starts in the first field the party enters.
    public void StartRoomTimer() {
        if (RoomTimerTypeOf(DungeonMetadata.TimerType, DungeonMetadata.DurationTick) is not RoomTimerType type) {
            return;
        }
        if (!DungeonMetadata.FieldIds.Contains(MapId)) {
            return;
        }
        SetRoomTimer(new RoomTimer(this, type, RoomClock(), DungeonMetadata.IsExpireTimeOut));
    }

    // The run's start (StartTick, read for the play time and the result's seconds): the first entry into one of the
    // room's fields, whichever way the player came (the lobby's enter button, DungeonManager.EnterInitField, or a warp
    // straight into a field of the room). A lobby that is not one of the fields does not start it.
    public void StartRun() {
        if (DungeonMetadata.FieldIds.Contains(MapId)) {
            DungeonRoomRecord.Start(Environment.TickCount64, DateTime.Now.ToEpochSeconds());
        }
    }

    // The lobby's room ran out of time (LobbyExpires): it sends its players back and closes.
    private bool lobbyExpiryHandled;
    // It waits for a player on the way in to close (CloseRoom).
    private bool lobbyClosing;

    protected override void UpdateRoomTimer(long tickCount) {
        SendDueResults(tickCount);
        base.UpdateRoomTimer(tickCount);
        if (RoomTimer is null && (lobbyClosing || LobbyExpires(tickCount))) {
            lobbyExpiryHandled = true;
            lobbyClosing = !CloseRoom(player => {
                int returnMapId = player.Session.ReturnMapId();
                player.Session.SendFieldEnter(player.Session.PrepareField(returnMapId, returnMapId));
            });
            if (!lobbyClosing) {
                resultLogger.Debug("Dungeon {DungeonId} room time ran out, disposing lobby {MapId}", DungeonId, MapId);
            }
        }
    }

    // The results whose closing photo has been shown (DungeonManager.SendHeldResult).
    internal void SendDueResults(long tickCount) {
        foreach (FieldPlayer player in Players.Values) {
            player.Session.Dungeon.SendHeldResult(tickCount);
        }
    }

    /// <summary>
    /// A lobby outside fieldIDs runs no timer, but it is part of the room: when the room's time runs out with
    /// isExpireTimeOut, the players waiting there are sent back like those in the room's fields, once.
    /// </summary>
    public bool LobbyExpires(long tickCount) {
        if (lobbyExpiryHandled || Lobby != this || !DungeonMetadata.IsExpireTimeOut) {
            return false;
        }
        RoomTimerClock? clock = roomClock;
        return clock is { Started: true } && clock.Expired(tickCount);
    }

    /// <summary>
    /// The room gets its result. showResult false (dungeon_clear uiType None) leaves out the result banner; the
    /// clear still counts, so a Colosseum run that ends after some rounds keeps them.
    /// </summary>
    public void ChangeState(DungeonState state, bool showResult = true) {
        long endTimestamp = DateTime.Now.ToEpochSeconds();
        if (!TakeResult(state, endTimestamp)) {
            return;
        }
        DungeonRoomRecord.EndTick = FieldTick;
        // The room's players in any field of the room: those in this field, and those in its lobby or another of its
        // fields (a member who went back to the lobby, or waits in an earlier stage). The room takes one result, so a
        // member left out would have a room that ended with no result and no reward. Each one is handled on the thread
        // of the field it stands in (OnPlayerField). A player on the way from one field of the room to another stands in
        // none of them: its result waits for it (DungeonRoomRecord.Owe). A player who left the room is in no photo and
        // gets no result.
        Dictionary<long, DungeonFieldManager> fields = RoomFieldsOfPlayers();
        DungeonFieldManager[] otherFields = fields.Values.Where(field => field != this).Distinct().ToArray();
        DungeonState result = DungeonRoomRecord.State;
        // A room that takes several results: the one before goes out before this one's photo opens.
        foreach (long characterId in fields.Keys) {
            OnPlayerField(fields, characterId, player => player.Session.Dungeon.SendHeldResult());
        }

        // The run is over: the client stops offering the give-up vote. The original server sends Stage(1) first, then
        // mode 2 (OnSyncMissions) with every mission and PlayTime's real start/end epoch seconds.
        Broadcast(DungeonMissionPacket.Stage(1));
        foreach (DungeonFieldManager other in otherFields) {
            other.RunOnField(() => other.Broadcast(DungeonMissionPacket.Stage(1)));
        }
        foreach ((long characterId, DungeonUserRecord record) in DungeonRoomRecord.UserResults) {
            if (record.Missions.Count > 0) {
                OnPlayerField(fields, characterId, player => player.Session.Send(DungeonMissionPacket.Sync(record.Missions)));
            }
        }

        // The closing photo: the room's players, each with one of its run's records and its rank (DungeonPhotoRules).
        var compiledResults = new Dictionary<long, DungeonUserResult>();
        DungeonUserRecord[] present = DungeonRoomRecord.UserResults.Values
            .Where(record => fields.ContainsKey(record.CharacterId) || DungeonRoomRecord.IsMember(record.CharacterId)).ToArray();
        foreach (DungeonUserResult entry in DungeonPhotoRules.Entries(present, RankTable(), Random.Shared.Next)) {
            compiledResults[entry.CharacterId] = entry;
        }

        bool photo = showResult && DungeonRoomRules.SendsClosingPhoto(result, DungeonRoomRecord.UserResults.Count);
        if (photo) {
            Broadcast(DungeonRoomPacket.DungeonResult(result, compiledResults));
            foreach (DungeonFieldManager other in otherFields) {
                other.RunOnField(() => other.Broadcast(DungeonRoomPacket.DungeonResult(result, compiledResults)));
            }
        }

        // Each player's veteran state before any reward counts, for the helper reward. A loading player's is the one it
        // had when it entered the room.
        var veterans = new Dictionary<long, bool>();
        if (result == DungeonState.Clear) {
            foreach (DungeonUserRecord record in present) {
                veterans[record.CharacterId] = fields.TryGetValue(record.CharacterId, out DungeonFieldManager? field)
                                               && field.TryGetPlayerById(record.CharacterId, out FieldPlayer? player)
                    ? player.Session.Dungeon.IsVeteran(DungeonId)
                    : record.Veteran;
            }
        }
        // Every result is owed first and then taken by the one who hands it over: here, or, when the player is gone from
        // the field by then, at its arrival in the next field of the room or before it leaves the server (GiveOwedResult).
        var owed = new DungeonOwedResult(result, endTimestamp, DungeonRoomRecord.EndTick, veterans, photo ? compiledResults : null);
        foreach (DungeonUserRecord record in present) {
            DungeonRoomRecord.Owe(record.CharacterId, owed);
        }
        // Looked up again: a player who arrived in a field of the room after the look above and before its result was
        // owed found nothing at its arrival. It was not sent the result's packets above either, nor was one who has
        // moved to another field since.
        Dictionary<long, DungeonFieldManager> fieldsNow = RoomFieldsOfPlayers();
        foreach ((long characterId, DungeonFieldManager field) in fieldsNow) {
            bool told = fields.TryGetValue(characterId, out DungeonFieldManager? before) && before == field;
            OnPlayerField(fieldsNow, characterId, player => GiveOwedResult(player, told ? owed : null));
        }
        EndPartyRoom();
    }

    // The check that the room takes a result and the result's set are one step for the room's fields, which run on
    // their own threads: of two fields ending the room at once, one takes the result and the other is ignored, as a
    // later result is (TakesResult).
    private bool TakeResult(DungeonState state, long endTimestamp) {
        if (!DungeonRoomRecord.TryBeginResult()) {
            resultLogger.Debug("Dungeon {DungeonId} result taken by another field of the room; {NewState} ignored", DungeonId, state);
            return false;
        }
        try {
            if (!TakesResult(DungeonRoomRecord.State, DungeonMetadata.GroupType)) {
                resultLogger.Debug("Dungeon {DungeonId} already has its result {State}; {NewState} ignored", DungeonId, DungeonRoomRecord.State, state);
                return false;
            }
            if (state == DungeonState.Clear) {
                long seconds = Math.Max(0, (FieldTick - DungeonRoomRecord.StartTick) / 1000);
                if (DungeonRoomRecord.State == DungeonState.None) {
                    long startEpoch = DungeonRoomRecord.StartEpochSeconds > 0
                        ? DungeonRoomRecord.StartEpochSeconds
                        : Math.Max(0, endTimestamp - seconds);
                    ScorePlayTime(DungeonRoomRecord, seconds, startEpoch, endTimestamp);
                    KeepBossClear(seconds);
                }
                // Each end of a Colosseum run is offered to the board (a later run of the room can go further); the
                // season keeps the best.
                KeepColosseumRun(seconds);
                if (DungeonMetadata.Reward.ScoreBonusId > 0) {
                    DungeonRoomRecord.BoardScore = BoardScore;
                }
            }
            // Under the missions' lock: a count running on another thread ends before the result, and none starts after it.
            lock (DungeonRoomRecord.MissionLock) {
                DungeonRoomRecord.State = state;
            }
            return true;
        } finally {
            DungeonRoomRecord.EndResult();
        }
    }

    private void GiveResult(FieldPlayer player, DungeonOwedResult result) {
        // The client's photo shows only the players it has in its field.
        int shown = result.Photo?.Keys.Count(id => TryGetPlayerById(id, out _)) ?? 0;
        int holdMs = DungeonRoomRules.ResultHoldMs(ClientVersion.IsGms2, result.Photo != null, shown);
        if (result.State == DungeonState.Clear) {
            CompleteRun(player, result, holdMs);
        } else if (result.State == DungeonState.Fail) {
            player.Session.Dungeon.FailDungeon(result.EndTick, holdMs);
        }
    }

    /// <summary>
    /// The room's result for a player who missed it on the way between two of its fields, with what the field's players
    /// were sent before it. Called at the arrival, and before the save of a move to another server or of the close, so
    /// the reward is stored for a player who never arrives.
    /// </summary>
    /// <param name="told">The result whose packets the player was sent already with its field.</param>
    public void GiveOwedResult(FieldPlayer player, DungeonOwedResult? told = null) {
        while (DungeonRoomRecord?.TakeOwed(player.Value.Character.Id) is { } owed) {
            if (!ReferenceEquals(owed, told)) {
                SendResult(player, owed);
            }
            GiveResult(player, owed);
        }
    }

    // What the field's players are sent before a result is given: the stage end, the missions and the photo.
    private void SendResult(FieldPlayer player, DungeonOwedResult owed) {
        long characterId = player.Value.Character.Id;
        player.Session.Send(DungeonMissionPacket.Stage(1));
        if (DungeonRoomRecord.UserResults.TryGetValue(characterId, out DungeonUserRecord? record) && record.Missions.Count > 0) {
            player.Session.Send(DungeonMissionPacket.Sync(record.Missions));
        }
        if (owed.Photo != null) {
            player.Session.Send(DungeonRoomPacket.DungeonResult(owed.State, owed.Photo));
        }
    }

    // The clear of one player of the room: its reward and the clear conditions.
    private void CompleteRun(FieldPlayer player, DungeonOwedResult result, int holdMs) {
        long characterId = player.Value.Character.Id;
        player.Session.Dungeon.CompleteDungeon(result.EndTimestamp, DungeonRoomRules.WithOtherRookie(characterId, result.Veterans), result.EndTick, holdMs);
        player.Session.ConditionUpdate(ConditionType.dungeon_clear,
            codeLong: DungeonId);
        // The room's group type (1 normal or adventure, 2 raid, 3 chaos raid) is the code of dungeon_clear_group.
        player.Session.ConditionUpdate(ConditionType.dungeon_clear_group,
            codeLong: (long) DungeonMetadata.GroupType);
        // A room the matchmaker made: every member counts the random match bonus.
        if (DungeonRoomRecord.RandomMatch) {
            player.Session.ConditionUpdate(ConditionType.dungeon_random_bonus, codeLong: DungeonId);
        }
        // A clear of a rookie with a veteran counts dungeon_help_beginner for both sides (89010083 "a newbie and a veteran
        // clear a dungeon together", 89010171 "ask for help or clear with a newbie"), then the rookie's own type
        // (helpee) or the veteran's (helper).
        bool helped = DungeonRoomRules.WithOtherVeteran(characterId, result.Veterans);
        bool helper = DungeonRoomRules.AsHelperOfRookie(characterId, result.Veterans);
        if (helped || helper) {
            player.Session.ConditionUpdate(ConditionType.dungeon_help_beginner);
        }
        if (helped) {
            player.Session.ConditionUpdate(ConditionType.dungeon_help_beginner_helpee);
        }
        if (helper) {
            player.Session.ConditionUpdate(ConditionType.dungeon_help_beginner_helper);
        }
    }

    // The field of the room each player of the room's records stands in: this field first, then the lobby and the
    // room's other fields.
    private Dictionary<long, DungeonFieldManager> RoomFieldsOfPlayers() {
        DungeonFieldManager keeper = Lobby ?? this;
        var roomFields = new List<DungeonFieldManager> { this };
        if (keeper != this) {
            roomFields.Add(keeper);
        }
        if (keeper.RoomFields != null) {
            roomFields.AddRange(keeper.RoomFields.Values.Where(field => field != this && field != keeper));
        }
        var fields = new Dictionary<long, DungeonFieldManager>();
        foreach (long characterId in DungeonRoomRecord.UserResults.Keys) {
            DungeonFieldManager? field = roomFields.FirstOrDefault(roomField => roomField.TryGetPlayerById(characterId, out _));
            if (field != null) {
                fields[characterId] = field;
            }
        }
        return fields;
    }

    // Runs action for a player of the room on the thread of the field it stands in: at once in this field, queued
    // in another field of the room. The player's session (inventory, wallet, quests) is changed by its own field's
    // thread only. A player who left that field before the action runs is skipped (its result stays owed).
    private void OnPlayerField(IReadOnlyDictionary<long, DungeonFieldManager> fields, long characterId, Action<FieldPlayer> action) {
        if (!fields.TryGetValue(characterId, out DungeonFieldManager? field)) {
            return;
        }
        if (field == this) {
            if (TryGetPlayerById(characterId, out FieldPlayer? player)) {
                action(player);
            }
            return;
        }
        field.RunOnField(() => {
            if (field.TryGetPlayerById(characterId, out FieldPlayer? player)) {
                action(player);
            }
        });
    }

    /// <summary>
    /// The run of the party's room has its result: World clears the party's room flag when the party still has
    /// this room set (PartyManager.EndDungeonRoom), so the party can make a room or search again; the set flag
    /// refuses the search with error 43. Players inside keep the room they stand in. Also when the room is closed
    /// without a result (FieldManager.Factory.DisposeEmptyDungeon).
    /// </summary>
    internal void EndPartyRoom(WorldClient? factoryWorld = null) {
        int roomId = (Lobby ?? this).RoomId;
        if (PartyId == 0 || roomId == 0) {
            return;
        }
        // The factory's World; a field made without the factory asks through one of its players.
        WorldClient? world = factoryWorld ?? FieldFactory?.World ?? Players.Values.Select(player => player.Session.World).FirstOrDefault();
        if (world == null) {
            return;
        }
        try {
            world.Party(new PartyRequest {
                DungeonRoomEnded = new PartyRequest.Types.DungeonRoomEnded {
                    PartyId = PartyId,
                    DungeonRoomId = roomId,
                },
            });
        } catch (RpcException ex) {
            resultLogger.Error(ex, "Party {PartyId} room {RoomId} not cleared after its run", PartyId, roomId);
        }
    }

    // The room's rank table (DungeonScoreRules.RankTableId, DungeonConfig MissionRank), as UpdateRankScore takes it;
    // null for a room without one.
    private DungeonMissionRankMetadata? RankTable() {
        int rankTableId = DungeonScoreRules.RankTableId(DungeonMetadata.RankTableId, DungeonMetadata.GroupType);
        return rankTableId != 0 && TableMetadata.DungeonConfigTable.MissionRanks.TryGetValue(rankTableId, out DungeonMissionRankMetadata? table)
            ? table : null;
    }

    /// <summary>
    /// Counts a mission event of one player: in that player's user missions, and in the party missions of
    /// every player of the room. Returns the changed missions per character. Nothing counts once the room
    /// has a result.
    /// </summary>
    public static Dictionary<long, List<DungeonMission>> CountMissions(DungeonRoomRecord room, long characterId, Func<DungeonMission, bool> step) {
        var changed = new Dictionary<long, List<DungeonMission>>();
        lock (room.MissionLock) {
            if (room.State != DungeonState.None) {
                return changed;
            }
            foreach ((long recordId, DungeonUserRecord record) in room.UserResults) {
                foreach (DungeonMission mission in record.Missions.Values) {
                    if (mission.IsUserMission && recordId != characterId) {
                        continue;
                    }
                    if (step(mission)) {
                        if (!changed.TryGetValue(recordId, out List<DungeonMission>? list)) {
                            changed[recordId] = list = [];
                        }
                        list.Add(mission);
                    }
                }
            }
        }
        return changed;
    }

    /// <summary>
    /// A room takes one result: a later dungeon_clear or dungeon_fail changes nothing (no second result packet,
    /// clear count or condition). The Colosseum is left out: its script goes back to its start after each end,
    /// and a new run in the same room ends with its own clear or fail.
    /// </summary>
    public static bool TakesResult(DungeonState current, DungeonGroupType groupType) =>
        current == DungeonState.None || groupType == DungeonGroupType.colosseum;

    /// <summary>
    /// Whether a clear of the room goes on a boss board: the room has a BossRanking and its group is one whose
    /// board asks for the clears (the ranking dialog's boss boards 7, 8, 9, 0xf and 0x11 list the rooms of
    /// these groups that have a BossRanking, and ask for 0x47/0x48/0x51/0x5b with it; its fame challenge board
    /// 0xc lists the fameChallenge rooms that have one, and asks for 0x8d/0x8e/0x97/0xa1/0xa2 with it; its world
    /// boss board 0xb lists the worldBossDungeon rooms that have one, and asks for 0x6f/0x70/0x79/0x83/0x84 with it).
    /// </summary>
    public static bool KeepsBossClear(DungeonRoomMetadata metadata) =>
        metadata.BossRanking != 0 && metadata.GroupType is DungeonGroupType.raid or DungeonGroupType.chaosRaid
            or DungeonGroupType.reverseRaid or DungeonGroupType.lapenta or DungeonGroupType.turka
            or DungeonGroupType.fameChallenge or DungeonGroupType.worldBossDungeon;

    /// <summary>A player of the room at its clear: the character, its party id (0 without one) and that party's leader.</summary>
    public readonly record struct BossClearPlayer(long CharacterId, int PartyId, long PartyLeaderId);

    /// <summary>
    /// The party of a boss clear: with a room entered by a party, the players of that party in the field, led by
    /// its leader when the leader is one of them, else by the first of them. When none of them is in the field (the
    /// party broke up or was left during the run), or the room was entered without a party, the room's first user
    /// alone, when in the field. Null when nobody is left to keep.
    /// </summary>
    public static (long LeaderId, long[] Members)? BossClearParty(int roomPartyId, long firstCharacterId, IEnumerable<BossClearPlayer> players) {
        BossClearPlayer[] present = players.ToArray();
        if (roomPartyId != 0) {
            BossClearPlayer[] party = present.Where(player => player.PartyId == roomPartyId).ToArray();
            if (party.Length > 0) {
                long leaderId = party.Any(player => player.CharacterId == party[0].PartyLeaderId)
                    ? party[0].PartyLeaderId
                    : party[0].CharacterId;
                return (leaderId, party.Select(player => player.CharacterId).ToArray());
            }
        }
        foreach (BossClearPlayer player in present) {
            if (player.CharacterId == firstCharacterId) {
                return (player.CharacterId, [player.CharacterId]);
            }
        }
        return null;
    }

    // The first clear of a room with a boss board keeps one row of the party in the field.
    private void KeepBossClear(long seconds) {
        if (!KeepsBossClear(DungeonMetadata)) {
            return;
        }
        var players = new List<BossClearPlayer>();
        foreach (long characterId in DungeonRoomRecord.UserResults.Keys) {
            if (TryGetPlayerById(characterId, out FieldPlayer? player)) {
                Party? party = player.Session.Party.Party;
                players.Add(new BossClearPlayer(characterId, party?.Id ?? 0, party?.LeaderCharacterId ?? 0));
            }
        }
        if (BossClearParty(PartyId, DungeonRoomRecord.FirstCharacterId, players) is not { } clear) {
            resultLogger.Debug("Dungeon {DungeonId} boss clear not kept: no player of the room is in the field", DungeonId);
            return;
        }
        if (!DungeonRoomRecord.TryKeepBossClear()) {
            return;
        }

        using GameStorage.Request db = GameStorage.Context();
        long clearId = db.AddBossClear(DungeonMetadata.BossRanking, DungeonId, clear.LeaderId, (int) Math.Max(0, seconds),
            DateTime.Now.ToEpochSeconds(), clear.Members, DungeonRoomRecord.TotalBossDamage);
        resultLogger.Debug("Dungeon {DungeonId} boss clear {ClearId} kept for {Count} members", DungeonId, clearId, clear.Members.Length);
    }

    /// <summary>
    /// The run of a Colosseum room that goes on the Colosseum board (the ranking dialog's board 0x10 lists the
    /// colosseum rooms that have a BossRanking): the room's first user and the rounds it cleared (dungeon_clear_round),
    /// when it cleared any and the script did not disable the ranking (dungeon_disable_ranking, a continued game).
    /// </summary>
    public static (long CharacterId, int Rounds)? ColosseumRun(DungeonRoomMetadata metadata, DungeonRoomRecord room) {
        if (metadata.GroupType != DungeonGroupType.colosseum || metadata.BossRanking == 0 || room.RankingDisabled) {
            return null;
        }
        if (!room.UserResults.TryGetValue(room.FirstCharacterId, out DungeonUserRecord? record) || record.Round <= 0) {
            return null;
        }
        return (room.FirstCharacterId, record.Round);
    }

    // A Colosseum run's end keeps the run as the character's best of the season, when it is in the field and goes
    // further than the best. The time counts from the room's entry. A run outside every Colosseum season keeps nothing.
    private void KeepColosseumRun(long seconds) {
        if (ColosseumRun(DungeonMetadata, DungeonRoomRecord) is not { } run || !TryGetPlayerById(run.CharacterId, out FieldPlayer? _)) {
            return;
        }
        DateTime now = DateTime.Now;
        int seasonId = ColosseumBest.SeasonAt(TableMetadata.SeasonDataTable.Boss, now);
        if (seasonId == 0) {
            resultLogger.Debug("Dungeon {DungeonId} colosseum run not kept: no season at {Time}", DungeonId, now);
            return;
        }

        using GameStorage.Request db = GameStorage.Context();
        bool saved = db.SaveColosseumRun(run.CharacterId, seasonId, run.Rounds, (int) Math.Max(0, seconds), now.ToEpochSeconds());
        resultLogger.Debug("Dungeon {DungeonId} colosseum run {Rounds} rounds in {Seconds}s, season {SeasonId}: best {Saved}",
            DungeonId, run.Rounds, seconds, seasonId, saved);
    }

    /// <summary>PlayTime missions of every player of the room, scored at the clear. Returns the changed missions.</summary>
    public static Dictionary<long, List<DungeonMission>> ScorePlayTime(DungeonRoomRecord room, long seconds, long startEpochSeconds = 0, long endEpochSeconds = 0) {
        var changed = new Dictionary<long, List<DungeonMission>>();
        lock (room.MissionLock) {
            foreach ((long characterId, DungeonUserRecord record) in room.UserResults) {
                foreach (DungeonMission mission in record.Missions.Values) {
                    if (mission.ScorePlayTime(seconds, startEpochSeconds, endEpochSeconds)) {
                        if (!changed.TryGetValue(characterId, out List<DungeonMission>? list)) {
                            changed[characterId] = list = [];
                        }
                        list.Add(mission);
                    }
                }
            }
        }
        return changed;
    }

    public void CountMissions(FieldPlayer player, Func<DungeonMission, bool> step) {
        // The client shows the missions only from the room's first field on (RoomStageDungeon mode 0, never sent in
        // the lobby): a buff, death or hit in the lobby counts none.
        if (FieldInstance.Type == InstanceType.DungeonLobby) {
            return;
        }
        foreach ((long characterId, List<DungeonMission> missions) in CountMissions(DungeonRoomRecord, player.Value.Character.Id, step)) {
            foreach (FieldPlayer roomPlayer in Players.Values) {
                if (roomPlayer.Value.Character.Id == characterId) {
                    roomPlayer.Session.Send(DungeonMissionPacket.Update(missions.ToArray()));
                }
            }
        }
    }
}
