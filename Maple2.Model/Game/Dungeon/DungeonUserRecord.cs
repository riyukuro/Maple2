using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Model.Game.Dungeon;

public class DungeonUserRecord : IUserContentRecord {
    public readonly int DungeonId;
    public long CharacterId { get; init; }
    public bool IsDungeonSuccess;
    public bool WithParty { get; set; }
    // Whether the player was a veteran of the room when it entered it.
    public bool Veteran;
    // The run's records the closing photo shows one of (DungeonAccumulationRecordType, the client's record types 0-9,
    // uidungeonclosingphotodialog.cpp:390-401), indexed by type: one array slot per type, no lookup. A slot is added
    // from two threads: the session's packet thread (the player's own skill hits, SkillHandler) and the field's
    // update thread (dots, pet damage, npc hits on the player, heal ticks), so each add is atomic (Interlocked).
    private readonly long[] accumulation = new long[AccumulationTypes];
    private static readonly int AccumulationTypes = System.Enum.GetValues<DungeonAccumulationRecordType>().Length;
    public Dictionary<int, DungeonMission> Missions = [];
    public Dictionary<DungeonRewardType, int> Rewards { get; init; } = [];
    public ICollection<RewardItem> RewardItems { get; init; } = [];
    public Dictionary<DungeonRewardType, int> BonusRewards { get; init; } = [];
    public ICollection<RewardItem> BonusRewardItems { get; init; } = [];
    public int TotalSeconds;
    // The run's rank score and the best score before it; the dialog plays its new record effect when the best is
    // below the run's (uidungeonrewarddialog.cpp:469). A room without a rank table sends -1 and 0, as KMS2 does.
    public int Score = -1;
    public int HighestScore = 0;
    public DungeonBonusFlag Flag = DungeonBonusFlag.None;
    public int Round;
    // Default (first button) revivals used in this run; the room's defaultRevivalLimitCount caps them.
    public int RevivalCount;

    public DungeonUserRecord(int dungeonId, long characterId) {
        DungeonId = dungeonId;
        CharacterId = characterId;
        var rewardTypeEnumList = new List<DungeonRewardType>((DungeonRewardType[]) System.Enum.GetValues(typeof(DungeonRewardType)));
        // The guild raid lines are added only by a guild raid clear: every other result keeps its three lines.
        foreach (DungeonRewardType type in rewardTypeEnumList.Where(type => type < DungeonRewardType.GuildFund)) {
            Rewards[type] = 0;
            BonusRewards[type] = 0;
        }
    }

    // A new result's flags and reward lines: each reward type at 0, no items.
    public void ClearResult() {
        Flag = DungeonBonusFlag.None;
        foreach (DungeonRewardType type in Rewards.Keys.ToList()) {
            Rewards[type] = 0;
        }
        foreach (DungeonRewardType type in BonusRewards.Keys.ToList()) {
            BonusRewards[type] = 0;
        }
        RewardItems.Clear();
        BonusRewardItems.Clear();
    }

    /// <summary>The run's value of one photo record type.</summary>
    public long Accumulation(DungeonAccumulationRecordType type) => Interlocked.Read(ref accumulation[(int) type]);

    /// <summary>
    /// Damage the player (or its pet) dealt to npcs of the room: a hit's or a dot tick's whole damage, past the health
    /// left too, as the damage missions count it (FieldNpc.CreditDamage).
    /// </summary>
    public void AddDamage(long amount) => Interlocked.Add(ref accumulation[(int) DungeonAccumulationRecordType.TotalDamage], amount);

    /// <summary>Health the player's heals restored.</summary>
    public void AddHealing(long restored) => Interlocked.Add(ref accumulation[(int) DungeonAccumulationRecordType.TotalHealing], restored);

    /// <summary>A boss (Npc.IsBoss) the player gave the killing blow.</summary>
    public void AddBossFinalBlow() => Interlocked.Increment(ref accumulation[(int) DungeonAccumulationRecordType.BossFinalBlows]);

    /// <summary>
    /// The hits of one attack of the player on an npc: each landed hit (normal or critical) counts, and a critical
    /// hit adds its damage to the critical total and raises the largest critical hit.
    /// </summary>
    public void AddHits(IReadOnlyList<(DamageType Type, long Amount)> hits) {
        for (int i = 0; i < hits.Count; i++) {
            (DamageType type, long amount) = hits[i];
            if (type == DamageType.Critical) {
                Interlocked.Add(ref accumulation[(int) DungeonAccumulationRecordType.TotalCriticalDamage], amount);
                ref long max = ref accumulation[(int) DungeonAccumulationRecordType.MaximumCriticalDamage];
                long seen = Interlocked.Read(ref max);
                while (amount > seen) {
                    long was = Interlocked.CompareExchange(ref max, amount, seen);
                    if (was == seen) {
                        break;
                    }
                    seen = was;
                }
            } else if (type != DamageType.Normal) {
                continue;
            }
            Interlocked.Increment(ref accumulation[(int) DungeonAccumulationRecordType.TotalHitCount]);
        }
    }

    /// <summary>The hits of one attack on the player: each landed hit (normal or critical) counts.</summary>
    public void AddHitsTaken(IReadOnlyList<(DamageType Type, long Amount)> hits) {
        for (int i = 0; i < hits.Count; i++) {
            if (hits[i].Type is DamageType.Normal or DamageType.Critical) {
                Interlocked.Increment(ref accumulation[(int) DungeonAccumulationRecordType.HitsTaken]);
            }
        }
    }

    public void Add(RewardRecord record) {
        BonusRewards[DungeonRewardType.Exp] += (int) record.Exp;
        BonusRewards[DungeonRewardType.Meso] += (int) record.Meso;
        BonusRewards[DungeonRewardType.Prestige] += (int) record.PrestigeExp;

        foreach (RewardItem item in record.Items) {
            BonusRewardItems.Add(item);
        }
    }

    public void WriteTo(IByteWriter writer) {
        writer.WriteBool(IsDungeonSuccess);
        writer.WriteInt(DungeonId);
        writer.WriteBool(WithParty);
        writer.WriteInt(TotalSeconds);
        writer.WriteInt(HighestScore);
        writer.WriteInt(Score);
        // The bonus lines of the dialog's tooltip, one per bit 1 to 9 (OnRewardPacket, uidungeonrewarddialog.cpp:557).
        // Bit 0 has an empty text and KMS2 never sets it.
        writer.WriteInt((int) (Flag & ~DungeonBonusFlag.None));
        // The three lines of every result; the global servers left the empty ones of a fail out (recorded).
        List<KeyValuePair<DungeonRewardType, int>> rewards = (ClientVersion.IsGms2 && !IsDungeonSuccess
            ? Rewards.Where(entry => entry.Value != 0) : Rewards).ToList();
        writer.WriteInt(rewards.Count);
        foreach ((DungeonRewardType type, int value) in rewards) {
            writer.WriteByte((byte) type);
            writer.WriteInt(value);
        }

        writer.WriteInt(RewardItems.Count);
        foreach (RewardItem item in RewardItems) {
            writer.WriteInt(item.ItemId);
            writer.WriteInt(item.Amount);
            writer.WriteInt(item.Rarity);
            writer.WriteBool(item.Unknown1);
            writer.WriteBool(item.Unknown2);
            writer.WriteBool(item.Unknown3);
        }

        // Only the amounts that were given, as KMS2 sends them: the dialog plays its bonus stage whenever this
        // list or the bonus items are not empty (DungeonRewardInfo::HasRewards).
        List<KeyValuePair<DungeonRewardType, int>> bonus = BonusRewards.Where(entry => entry.Value != 0).ToList();
        writer.WriteInt(bonus.Count);
        foreach ((DungeonRewardType type, int value) in bonus) {
            writer.WriteByte((byte) type);
            writer.WriteInt(value);
        }

        writer.WriteInt(BonusRewardItems.Count);
        foreach (RewardItem item in BonusRewardItems) {
            writer.WriteInt(item.ItemId);
            writer.WriteInt(item.Amount);
            writer.WriteInt(item.Rarity);
            writer.WriteBool(item.Unknown1);
            writer.WriteBool(item.Unknown2);
            writer.WriteBool(item.Unknown3);
        }
    }
}
