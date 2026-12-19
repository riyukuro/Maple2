using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.Database.Storage;

// The options of an item whose client data names a constantID or randomID, from the client's own option tables
// (ClientItemOptionTable, read at ingest from the client's data; empty without them, as on the GMS2 profile, where the
// server pack's tables are used). Shared by the item's creation (ItemStatsCalculator), the change of its attributes and
// the repair of an item stored before the server took these tables (GameStorage.ToItem).
public static class ClientItemStats {
    // Whether the item's options come from the client's tables.
    public static bool Applies(ClientItemOptionTable table, Item item) {
        return Applies(table, item.Metadata);
    }

    // The same for an item's metadata (a socketed gem keeps only its item id). Such an item's special options carry the
    // client's special ability ids, as the client reads them; ClientStatNames.TryClientSpecial gives their server stat.
    public static bool Applies(ClientItemOptionTable table, ItemMetadata metadata) {
        return metadata.ClientOption != null && table.Constants.Count != 0;
    }

    // The item's options as the client makes them: the constant options are the client's
    // CItemOptionTable::FindConstantOption rank of the item's constantID at its rarity, applied as ApplyConstantOptions
    // does: a stat takes its value (a createType 3 rank adds the item formula's value, ItemOptionFormula), kept above 0,
    // a special ability its value above 0, the last of a name winning. The random options roll the item's random code
    // (ItemOptionRandomTable.Code: randomID, or a pet's by rarity) as ItemOptionRandom::RollOptions does; an item without
    // one has none. Nothing else is added: the server pack's static and pick options are not the client's. Null when the
    // options do not come from the client's tables.
    public static ItemStats? Create(ClientItemOptionTable table, Item item, bool rollMax, Func<uint> next) {
        if (!Applies(table, item)) {
            return null;
        }

        var stats = new ItemStats();
        if (Constant(table, item) is { Count: > 0 } constant) {
            stats[ItemStats.Type.Constant] = constant;
        }
        if (RandomRow(table, item) is { } random) {
            stats[ItemStats.Type.Random] = Roll(table, item, random, rollMax, next);
        }
        return stats;
    }

    // An item stored before its options came from the client's tables holds the server pack's: its constant options
    // are set to the client's (they hang on nothing random), its static options removed (the client has none), and its
    // random options kept only when the client's roll of its code could have given them (each a name of the code with a
    // value its variation row rolls, no more than the code picks, none when the item has no code); otherwise they are
    // rolled again from the item's code. That roll is seeded by the item's uid and code, so an item loaded again before
    // it is saved rolls the same options, and an item the client's roll could have made is left as it is. True when the
    // item was changed (it is written at its next save).
    public static bool Repair(ClientItemOptionTable table, Item item) {
        if (!Applies(table, item)) {
            return false;
        }

        bool changed = false;
        if (item.Stats == null) {
            item.Stats = new ItemStats();
            changed = true;
        }

        ItemStats.Option constant = Constant(table, item) ?? new ItemStats.Option();
        if (!Same(item.Stats[ItemStats.Type.Constant], constant)) {
            item.Stats[ItemStats.Type.Constant] = constant;
            changed = true;
        }
        if (item.Stats[ItemStats.Type.Static].Count != 0) {
            item.Stats[ItemStats.Type.Static] = new ItemStats.Option();
            changed = true;
        }

        ItemStats.Option random = item.Stats[ItemStats.Type.Random];
        if (RandomRow(table, item) is not { } row) {
            if (random.Count != 0) {
                item.Stats[ItemStats.Type.Random] = new ItemStats.Option();
                changed = true;
            }
        } else if (!CouldRoll(table, item, row, random)) {
            // The seeded roll is final: one that CouldRoll would not keep (a code whose values all roll 0) is the same
            // roll at every load, so it changes the item once.
            var seeded = new Random(unchecked((int) item.Uid ^ (int) (item.Uid >> 32) ^ row.Code));
            ItemStats.Option rolled = Roll(table, item, row, false, () => (uint) seeded.NextInt64(0, 1L << 32));
            if (!Same(random, rolled)) {
                item.Stats[ItemStats.Type.Random] = rolled;
                changed = true;
            }
        }
        return changed;
    }

    // The gems socketed in the item: socketing copies the bag gem's options (ItemSocketHandler), so a gem socketed
    // before its options came from the client's tables holds the server pack's. Each gem whose data names a client
    // option row is repaired as a bag gem of its item id is (Repair), at the rarity a gem taken out of its socket is
    // made at (Constant.GemstoneGrade, or the client's rank), so it holds what the same gem socketed now holds. The
    // other gems are left as they are. True when a gem was changed (it is written with the item at its next save).
    public static bool RepairSockets(ClientItemOptionTable table, Item item, Func<int, ItemMetadata?> gemMetadata) {
        if (item.Socket == null || table.Constants.Count == 0) {
            return false;
        }

        bool changed = false;
        foreach (ItemGemstone? gem in item.Socket.Sockets) {
            if (gem == null || gemMetadata(gem.ItemId) is not { } metadata || !Applies(table, metadata)) {
                continue;
            }
            var bagGem = new Item(metadata, Maple2.Model.Metadata.Constant.GemstoneGrade, initialize: false) { Stats = gem.Stats?.Clone() };
            if (Repair(table, bagGem)) {
                gem.Stats = bagGem.Stats;
                changed = true;
            }
        }
        return changed;
    }

    // The item's random options rolled again (change attributes): a locked option keeps its stat, and its value when
    // that is locked; the others are drawn from the rest of the item's code as the client's roll draws them (a locked
    // option of the armour group or the special group keeps the others of its group out). The same number of options
    // as the item holds. Null when the item has no code or its code cannot give a locked option.
    public static ItemStats.Option? Reroll(ClientItemOptionTable table, Item item, ItemStats.Option current, IReadOnlyList<LockOption> locks, Func<uint> next) {
        if (RandomRow(table, item) is not { } row) {
            return null;
        }

        var kept = new ItemStats.Option();
        var keptNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (LockOption lockOption in locks) {
            if (Find(row, lockOption) is not { } entry || !Holds(current, entry)) {
                return null;
            }
            bool keepValue = lockOption.TryGet(out BasicAttribute _, out bool basicLocked) ? basicLocked
                : lockOption.TryGet(out SpecialAttribute _, out bool specialLocked) && specialLocked;
            int value = keepValue ? Value(current, entry) : RollValue(table, entry, next);
            if (value == 0) {
                return null;
            }
            Set(kept, entry, value);
            keptNames.Add(entry.Name);
        }

        bool lockedExclusive = row.StatGroup == 2 && keptNames.Any(ClientTables.ItemOptionRandomTable.ExclusiveNames.Contains);
        bool lockedSpecial = keptNames.Any(ClientTables.ItemOptionRandomTable.SpecialGroupNames.Contains);
        ClientTables.ItemOptionRandomTable.Row rest = PickerRow(row);
        rest.PickCount = current.Count - kept.Count;
        rest.RarePickOne = false;
        if (rest.PickCount > 0) {
            Func<string, bool> open = name => !keptNames.Contains(name)
                && !(lockedExclusive && ClientTables.ItemOptionRandomTable.ExclusiveNames.Contains(name))
                && !(lockedSpecial && ClientTables.ItemOptionRandomTable.SpecialGroupNames.Contains(name));
            foreach ((string name, int value) in ClientTables.ItemOptionRandomTable.Roll(rest, item.Rarity, Variations(table, false), open, next)) {
                Set(kept, row.Values.First(v => v.Name == name), value);
            }
        }
        return kept;
    }

    // The item's random options with their values rolled again (fixed change attributes): each option keeps its stat
    // and rolls its variation row; a locked value is kept. Null when the item has no code or an option is not one of it.
    public static ItemStats.Option? RerollValues(ClientItemOptionTable table, Item item, ItemStats.Option current, IReadOnlyList<LockOption> locks, Func<uint> next) {
        if (RandomRow(table, item) is not { } row) {
            return null;
        }

        var result = new ItemStats.Option();
        foreach (BasicAttribute attribute in current.Basic.Keys) {
            if (row.Values.FirstOrDefault(v => v.Stat != -1 && BasicAttributeIds.ServerStat(v.Stat) == attribute) is not { } entry) {
                return null;
            }
            bool locked = locks.Any(l => l.TryGet(out BasicAttribute a, out bool v) && a == attribute && v);
            Set(result, entry, locked ? current.Basic[attribute].Value : RollValue(table, entry, next));
        }
        foreach (SpecialAttribute attribute in current.Special.Keys) {
            if (row.Values.FirstOrDefault(v => v.Stat == -1 && v.Special == (int) attribute) is not { } entry) {
                return null;
            }
            bool locked = locks.Any(l => l.TryGet(out SpecialAttribute a, out bool v) && a == attribute && v);
            Set(result, entry, locked ? current.Special[attribute].Value : RollValue(table, entry, next));
        }
        return result;
    }

    // Whether every option is an entry of the item's random code (the remake scroll's test reads the client's table,
    // CItemData::FUN_14053eff0); false when the item has no code.
    public static bool InCode(ClientItemOptionTable table, Item item, ItemStats.Option option) {
        return RandomRow(table, item) is { } row
            && option.Basic.Keys.All(attribute => row.Values.Any(v => v.Stat != -1 && BasicAttributeIds.ServerStat(v.Stat) == attribute))
            && option.Special.Keys.All(attribute => row.Values.Any(v => v.Stat == -1 && v.Special == (int) attribute));
    }

    // The job the item's option values are scaled for, as the client picks it (ItemOptionValueRef::GetRecommendedJob,
    // commonfiles/itemoptiondata_2.cpp): the lowest recommended job that is not 0 or 1 (the beginner), else 0. The
    // job limit is not read: a weapon with no job limit can still recommend one job (15400118 recommends 90).
    public static int RecommendedJob(ItemMetadataLimit limit) {
        int job = 0;
        foreach (JobCode code in limit.JobRecommends) {
            int value = (int) code;
            if (value is 0 or 1) {
                continue;
            }
            if (job == 0 || value < job) {
                job = value;
            }
        }
        return job;
    }

    // Whether the item recommends more than one job (the client's recommendJobs set has more than one entry), which
    // gives job 100 the intelligence of the mage jobs.
    public static bool RecommendsManyJobs(ItemMetadataLimit limit) => limit.JobRecommends.Distinct().Count() > 1;

    // CItemOptionTable::FindConstantOption: the last rank whose grade is not above the rarity.
    public static ClientItemOptionTable.ConstantRank? FindConstantRank(ClientItemOptionTable.ConstantRank[] ranks, int rarity) {
        ClientItemOptionTable.ConstantRank? found = null;
        foreach (ClientItemOptionTable.ConstantRank rank in ranks) {
            if (rank.Grade <= rarity) {
                found = rank;
            }
        }
        return found;
    }

    private static ItemStats.Option? Constant(ClientItemOptionTable table, Item item) {
        ItemMetadataClientOption client = item.Metadata.ClientOption!;
        int rarity = item.Rarity;
        if (!table.Constants.TryGetValue(client.ConstantId, out ClientItemOptionTable.ConstantRank[]? ranks)
            || FindConstantRank(ranks, rarity) is not { } rank) {
            return null;
        }

        var formulaItem = new ClientTables.ItemOptionFormula.Item(client.LevelFactor, client.EquipSubtype,
            RecommendedJob(item.Metadata.Limit), client.OptionLevel, RecommendsManyJobs(item.Metadata.Limit));
        var option = new ItemStats.Option();
        foreach (ClientItemOptionTable.ConstantValue value in rank.Values) {
            if (value.Stat != -1) {
                int amount = rank.Formula
                    ? ClientTables.ItemOptionFormula.ResolveValue(formulaItem, value.Stat, value.LuaIndex, value.Value, rarity)
                    : value.Value;
                if (amount > 0) {
                    option.Basic[BasicAttributeIds.ServerStat(value.Stat)] = new BasicOption(amount);
                }
            } else if (value.Special != 0 && value.Value > 0) {
                option.Special[(SpecialAttribute) value.Special] = new SpecialOption(value.Value);
            }
        }
        return option;
    }

    // The random code row of the item, with its client entries; null when the item has none.
    private sealed record CodeRow(int Code, int PickCount, int StatGroup, ClientItemOptionTable.RandomValue[] Values, ClientTables.ItemOptionRandomTable.Row Picker);

    private static CodeRow? RandomRow(ClientItemOptionTable table, Item item) {
        ItemMetadataClientOption client = item.Metadata.ClientOption!;
        int code = ClientTables.ItemOptionRandomTable.Code(client.RandomId, client.Pet, client.ConstantId, item.Rarity);
        if (code == 0 || !table.Randoms.TryGetValue(code, out ClientItemOptionTable.RandomOption? random)) {
            return null;
        }
        ClientTables.ItemOptionRandomTable.Row picker = CacheOf(table).Rows.GetOrAdd(code, _ => {
            var row = new ClientTables.ItemOptionRandomTable.Row {
                Code = code, PickCount = random.PickCount, RarePickOne = random.RarePickOne, StatGroup = random.StatGroup,
            };
            foreach (ClientItemOptionTable.RandomValue value in random.Values) {
                row.Values.Add(new ClientTables.ItemOptionRandomTable.Value { Name = value.Name, StatId = value.VariationId, Weight = value.Weight });
            }
            return row;
        });
        return new CodeRow(code, ClientTables.ItemOptionRandomTable.PickCount(picker, item.Rarity), random.StatGroup, random.Values, picker);
    }

    private static ClientTables.ItemOptionRandomTable.Row PickerRow(CodeRow row) {
        var copy = new ClientTables.ItemOptionRandomTable.Row {
            Code = row.Code, PickCount = row.Picker.PickCount, RarePickOne = row.Picker.RarePickOne, StatGroup = row.Picker.StatGroup,
        };
        copy.Values.AddRange(row.Picker.Values);
        return copy;
    }

    private static ItemStats.Option Roll(ClientItemOptionTable table, Item item, CodeRow row, bool rollMax, Func<uint> next) {
        var option = new ItemStats.Option();
        foreach ((string name, int value) in ClientTables.ItemOptionRandomTable.Roll(row.Picker, item.Rarity, Variations(table, rollMax), null, next)) {
            Set(option, row.Values.First(v => v.Name == name), value);
        }
        return option;
    }

    // Whether the client's roll of the code could have given the options: no more than it picks, and none when it picks
    // none; each option a distinct entry of the code with a value its variation row rolls (weight 1 or more). An empty
    // option where the code picks some is rolled again (the client's roll gives none only when its values roll 0).
    private static bool CouldRoll(ClientItemOptionTable table, Item item, CodeRow row, ItemStats.Option option) {
        if (option.Count > row.PickCount || (option.Count == 0 && row.PickCount > 0)) {
            return false;
        }
        foreach ((BasicAttribute attribute, BasicOption value) in option.Basic) {
            if (row.Values.FirstOrDefault(v => v.Stat != -1 && BasicAttributeIds.ServerStat(v.Stat) == attribute) is not { } entry
                || !Rolls(table, entry, value.Value)) {
                return false;
            }
        }
        foreach ((SpecialAttribute attribute, SpecialOption value) in option.Special) {
            if (row.Values.FirstOrDefault(v => v.Stat == -1 && v.Special == (int) attribute) is not { } entry
                || !Rolls(table, entry, value.Value)) {
                return false;
            }
        }
        return true;
    }

    private static bool Rolls(ClientItemOptionTable table, ClientItemOptionTable.RandomValue entry, int value) {
        return entry.Weight >= 1 && value != 0 && table.Variations.TryGetValue(entry.VariationId, out ClientItemOptionTable.Variation? variation)
            && variation.Values.Any(v => v.Value == value && v.Weight >= 1);
    }

    private static int RollValue(ClientItemOptionTable table, ClientItemOptionTable.RandomValue entry, Func<uint> next) {
        return Variations(table, false).TryGetValue(entry.VariationId, out ClientTables.ItemOptionVariationTable.Row? row)
            ? ClientTables.ItemOptionVariationTable.Roll(row, next) : 0;
    }

    private static ClientItemOptionTable.RandomValue? Find(CodeRow row, LockOption lockOption) {
        if (lockOption.TryGet(out BasicAttribute basic, out bool _)) {
            return row.Values.FirstOrDefault(v => v.Stat != -1 && BasicAttributeIds.ServerStat(v.Stat) == basic);
        }
        return lockOption.TryGet(out SpecialAttribute special, out bool _)
            ? row.Values.FirstOrDefault(v => v.Stat == -1 && v.Special == (int) special) : null;
    }

    private static bool Holds(ItemStats.Option option, ClientItemOptionTable.RandomValue entry) {
        return entry.Stat != -1 ? option.Basic.ContainsKey(BasicAttributeIds.ServerStat(entry.Stat)) : option.Special.ContainsKey((SpecialAttribute) entry.Special);
    }

    private static int Value(ItemStats.Option option, ClientItemOptionTable.RandomValue entry) {
        return entry.Stat != -1 ? option.Basic[BasicAttributeIds.ServerStat(entry.Stat)].Value : option.Special[(SpecialAttribute) entry.Special].Value;
    }

    private static void Set(ItemStats.Option option, ClientItemOptionTable.RandomValue entry, int value) {
        if (entry.Stat != -1) {
            option.Basic[BasicAttributeIds.ServerStat(entry.Stat)] = new BasicOption(value);
        } else {
            option.Special[(SpecialAttribute) entry.Special] = new SpecialOption(value);
        }
    }

    private static bool Same(ItemStats.Option a, ItemStats.Option b) {
        return a.Basic.Count == b.Basic.Count && a.Special.Count == b.Special.Count
            && a.Basic.All(entry => b.Basic.TryGetValue(entry.Key, out BasicOption other) && other == entry.Value)
            && a.Special.All(entry => b.Special.TryGetValue(entry.Key, out SpecialOption other) && other == entry.Value);
    }

    // The client rows each table rolls with, built once per table.
    private sealed class Cache {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<int, ClientTables.ItemOptionRandomTable.Row> Rows = new();
        public Dictionary<int, ClientTables.ItemOptionVariationTable.Row>? Variations;
        public Dictionary<int, ClientTables.ItemOptionVariationTable.Row>? VariationsMax;
    }

    private static readonly ConditionalWeakTable<ClientItemOptionTable, Cache> caches = new();

    private static Cache CacheOf(ClientItemOptionTable table) => caches.GetValue(table, _ => new Cache());

    // The variation rows the random options roll; with rollMax (the item command's --roll-max) each row holds only its
    // highest value that can be rolled.
    private static Dictionary<int, ClientTables.ItemOptionVariationTable.Row> Variations(ClientItemOptionTable table, bool rollMax) {
        Cache cache = CacheOf(table);
        if (rollMax) {
            return cache.VariationsMax ??= table.Variations.ToDictionary(entry => entry.Key, entry => {
                var row = new ClientTables.ItemOptionVariationTable.Row { Id = entry.Key, HighStat = entry.Value.HighStat };
                ClientItemOptionTable.VariationValue[] rolled = entry.Value.Values.Where(value => value.Weight >= 1).ToArray();
                if (rolled.Length > 0) {
                    row.Values.Add((rolled.Max(value => value.Value), 1));
                    row.TotalWeight = 1;
                }
                return row;
            });
        }
        return cache.Variations ??= table.Variations.ToDictionary(entry => entry.Key, entry => {
            var row = new ClientTables.ItemOptionVariationTable.Row { Id = entry.Key, HighStat = entry.Value.HighStat };
            foreach (ClientItemOptionTable.VariationValue value in entry.Value.Values) {
                row.Values.Add((value.Value, value.Weight));
                if (value.Weight >= 1) {
                    row.TotalWeight += value.Weight;
                }
            }
            return row;
        });
    }
}
