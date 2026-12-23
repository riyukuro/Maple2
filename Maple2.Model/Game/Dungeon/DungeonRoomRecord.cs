using System.Collections.Concurrent;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Model.Game.Dungeon;

public class DungeonRoomRecord {
    public ConcurrentDictionary<long, DungeonUserRecord> UserResults = [];
    public readonly DungeonRoomMetadata Metadata;
    // The run's clock (Environment.TickCount64, as FieldTick); 0 before the run started.
    private long startTick;
    public long StartTick {
        get => Interlocked.Read(ref startTick);
        set => Interlocked.Exchange(ref startTick, value);
    }
    // Unix epoch seconds when the run started (PlayTime mission start timestamp); 0 before the run started.
    private long startEpochSeconds;
    public long StartEpochSeconds {
        get => Interlocked.Read(ref startEpochSeconds);
        set => Interlocked.Exchange(ref startEpochSeconds, value);
    }
    public long EndTick { get; set; }
    // The room's missions and its result: the missions of every record are counted from the threads of the room's
    // fields and of the packets, and a count is made wholly before the result or not at all.
    public readonly object MissionLock = new();
    public DungeonState State { get; set; } = DungeonState.None;
    // The points on the score board of the field that cleared the room, for the room's score bonus.
    public int BoardScore { get; set; }
    // The trigger dungeon variables of this instance (set_dungeon_variable, dungeon_variable). One record is shared
    // by the lobby and every room field of the instance; an id never set reads 0.
    public readonly ConcurrentDictionary<int, int> Variables = new();
    // Whether the matchmaker (Party 32/33, the client's random match) made this room: each member counts
    // dungeon_random_bonus on the clear. False for a room the party leader made.
    public bool RandomMatch { get; init; }

    // The first player who entered the room (dungeon_first_user_mission_score); 0 before anyone did.
    private long firstCharacterId;
    public long FirstCharacterId => Interlocked.Read(ref firstCharacterId);

    public DungeonRoomRecord(DungeonRoomMetadata metadata) {
        Metadata = metadata;
    }

    public void SetFirstUser(long characterId) => Interlocked.CompareExchange(ref firstCharacterId, characterId, 0);

    // The run starts once, at the first entry into one of the room's fields; the room's fields run on their own threads.
    public void Start(long tick, long epochSeconds = 0) {
        if (Interlocked.CompareExchange(ref startTick, tick, 0) == 0 && epochSeconds > 0) {
            Interlocked.CompareExchange(ref startEpochSeconds, epochSeconds, 0);
        }
    }

    // One field at a time takes the room's result (DungeonFieldManager.ChangeState): the result reaches the players
    // of every field of the room, so two fields that both found the room without a result would both pay it.
    private int takingResult;
    public bool TryBeginResult() => Interlocked.CompareExchange(ref takingResult, 1, 0) == 0;
    public void EndResult() => Volatile.Write(ref takingResult, 0);

    // The room's clear is kept for its boss board once (a second clear of the instance keeps nothing).
    private int bossClearKept;
    public bool TryKeepBossClear() => Interlocked.Exchange(ref bossClearKept, 1) == 0;

    // The damage the room's players dealt to its bosses (npcs of class 3 and up) before the room had its result, per
    // character: the damage of the world boss board (0xb).
    public readonly ConcurrentDictionary<long, long> BossDamage = new();

    public void AddBossDamage(long characterId, long amount) {
        if (amount <= 0 || State != DungeonState.None) {
            return;
        }
        BossDamage.AddOrUpdate(characterId, amount, (_, total) => total + amount);
    }

    public long TotalBossDamage => BossDamage.Values.Sum();

    // dungeon_disable_ranking: the room's run is left off the Colosseum board (the Colosseum script runs it for a
    // continued game).
    private int rankingDisabled;
    public bool RankingDisabled => Volatile.Read(ref rankingDisabled) == 1;
    public void DisableRanking() => Interlocked.Exchange(ref rankingDisabled, 1);

    /// <summary>The sum of the first user's user mission scores (the client sums the scores the same way).</summary>
    public int FirstUserMissionScore() {
        if (!UserResults.TryGetValue(FirstCharacterId, out DungeonUserRecord? record)) {
            return 0;
        }
        return record.Missions.Values.Where(mission => mission.IsUserMission).Sum(mission => (int) mission.Score);
    }
}
