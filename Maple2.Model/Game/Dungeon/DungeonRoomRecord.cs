using System.Collections.Concurrent;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Model.Game.Dungeon;

/// <summary>A room's result one of its players has not got yet.</summary>
/// <param name="EndTick">The room's end tick of this result; a Colosseum room's next end sets a new one.</param>
/// <param name="Veterans">Each player's veteran state before any reward of the clear counted.</param>
/// <param name="Photo">The closing photo; null when the result shows none.</param>
public record DungeonOwedResult(DungeonState State, long EndTimestamp, long EndTick, IReadOnlyDictionary<long, bool> Veterans, Dictionary<long, DungeonUserResult>? Photo);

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

    // The players of the room: the field of the room each one stands in, or loads after a move. From the start of a move
    // to its end no field's Players holds the player, and a result taken in between looked for it in vain: the run was
    // cleared, and the player got no result, no reward and no clear condition.
    // Again: the player moves into the field it already stands in, so that field is left once more without the player
    // going out of the room.
    private readonly Dictionary<long, (object Field, bool Again)> members = [];
    // The results not handed over yet, in their order: whoever takes one hands it over, so it is given once. More than
    // one for a player only in a Colosseum room, which takes a result at every end of its run.
    private readonly Dictionary<long, Queue<DungeonOwedResult>> owedResults = [];

    /// <summary>The player moves into a field of the room; called before it leaves the field it stands in.</summary>
    public void Join(long characterId, object field) {
        lock (members) {
            members[characterId] = (field, members.TryGetValue(characterId, out (object Field, bool) joined) && ReferenceEquals(joined.Field, field));
        }
    }

    /// <summary>The player left the field: out of the room, unless it is on the way to a field of it (Join).</summary>
    public void Leave(long characterId, object field) {
        lock (members) {
            if (!members.TryGetValue(characterId, out (object Field, bool Again) joined) || !ReferenceEquals(joined.Field, field)) {
                return;
            }
            if (joined.Again) {
                members[characterId] = (field, false);
            } else {
                members.Remove(characterId);
            }
        }
    }

    /// <summary>Whether the player is in the room, a move from one of its fields to another included.</summary>
    public bool IsMember(long characterId) {
        lock (members) {
            return members.ContainsKey(characterId);
        }
    }

    public void Owe(long characterId, DungeonOwedResult result) {
        lock (members) {
            if (!owedResults.TryGetValue(characterId, out Queue<DungeonOwedResult>? owed)) {
                owedResults[characterId] = owed = [];
            }
            owed.Enqueue(result);
        }
    }

    /// <summary>The oldest result the player has not got yet, or null.</summary>
    public DungeonOwedResult? TakeOwed(long characterId) {
        lock (members) {
            return owedResults.TryGetValue(characterId, out Queue<DungeonOwedResult>? owed) && owed.TryDequeue(out DungeonOwedResult? result) ? result : null;
        }
    }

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
