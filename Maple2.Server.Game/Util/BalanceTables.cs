using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Serilog;

namespace Maple2.Server.Game.Util;

/// <summary>
/// The numbers this server uses that the client also shows from its own files (fees, limits, upgrade costs, experience,
/// guild and dungeon rows), as one set of bytes for the extension BalanceTables. The set is made once for the server's
/// tables and shared by every connection.
///
/// Every number is a varint. The set: byte version; count, then key and value text per constant (the client's
/// table/constants.xml key, its unit); count, then per section byte id, row count and the rows by key. A row is its key,
/// its field count and the fields; keys and fields are zigzag. A reader skips a section it does not know, and the fields
/// after the ones it knows. The same tables always give the same bytes.
/// </summary>
public sealed class BalanceTables {
    public const byte Version = 1;

    // The section ids, the same numbers as in the client. The fields of a row are listed at each section in Sections.
    public enum Section : byte {
        NextExp = 2,
        PetExp = 3,
        PetEvolution = 4,
        Gemstone = 5,
        Lapenshard = 6,
        Recipe = 7,
        VipGoods = 9,
        Dungeon = 10,
        GuildBuff = 11,
        GuildHouse = 12,
        GuildNpc = 13,
        GuildProperty = 14,
        Factor = 15,
    }

    // SHA-256 of the raw set, the raw set's size and the set deflated.
    public readonly byte[] Hash;
    public readonly int RawSize;
    public readonly byte[] Deflated;

    private BalanceTables(byte[] raw) {
        Hash = SHA256.HashData(raw);
        RawSize = raw.Length;
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true)) {
            deflate.Write(raw);
        }
        Deflated = output.ToArray();
    }

    /// <summary>The tables the set is made from.</summary>
    public sealed record Sources(
        ConstantsTable Constants,
        ExpTable Exp,
        PetExpTable PetExp,
        PetEvolutionTable PetEvolution,
        GemstoneUpgradeTable Gemstone,
        LapenshardUpgradeTable Lapenshard,
        MasteryRecipeTable Recipes,
        AutoActionTable AutoActions,
        PremiumClubTable PremiumClub,
        DungeonRoomTable Dungeons,
        GuildTable Guild);

    private static readonly ConditionalWeakTable<TableMetadataStorage, Lazy<BalanceTables?>> Shared = [];

    /// <summary>The server's set, made on the first call. Null when it could not be made (logged once): the clients then
    /// go on with their own numbers.</summary>
    public static BalanceTables? Of(TableMetadataStorage tables, ServerTableMetadataStorage serverTables) {
        return Shared.GetValue(tables, key => new Lazy<BalanceTables?>(() => {
            try {
                return new BalanceTables(Raw(new Sources(serverTables.ConstantsTable, key.ExpTable, key.PetExpTable, key.PetEvolutionTable,
                    key.GemstoneUpgradeTable, key.LapenshardUpgradeTable, key.MasteryRecipeTable, key.AutoActionTable, key.PremiumClubTable,
                    key.DungeonRoomTable, key.GuildTable)));
            } catch (Exception ex) {
                Log.Logger.Error(ex, "The balance tables for the clients could not be made; clients show their own numbers");
                return null;
            }
        })).Value;
    }

    public static BalanceTables Of(Sources sources) => new(Raw(sources));

    // The constants both sides read, by the client's key. Keys that are no balance numbers (distances, effects, maps, skills)
    // are left out, and so are the two of the character delete, which the client reads before it has a game connection.
    internal static readonly string[] ConstantKeys = [
        "AdventureLevelLvUpExp", "AdventureLevelLvUpRewardItem", "AdventureLevelStartLevel", "BlackMarketSellEndDay",
        "BlackMarketSellMaxPrice", "BlackMarketSellMinPrice", "BothHandGearScorePenaltyDiv", "ClubNameLengthMax", "ClubNameLengthMin",
        "DisableSoloPlayHighLevelDungeon", "DungeonMatchRecommendPickCount", "DungeonSeasonRankMinLevel",
        "FameContentsMissionAttackCount", "GlobalPortalMinLevel", "GuildCreateMinLevel", "GuildCreatePrice", "GuildNameLengthMax",
        "GuildNameLengthMin", "HabiTokenMax", "HomeBankCallCooltime", "HomeDoctorCallCooltime", "HonorTokenMax",
        "IngredientFeeReduceLimit", "InventoryExpandPrice1Row", "ItemBoxMultiOpenMaxCount", "ItemUnLockTime", "KarmaTokenMax",
        "LuTokenMax", "MaidAffinityMax", "MaidDescLengthMax", "MaidNameLengthMax", "MailExpiryDays", "MaxChatLength", "MenteeTokenMax",
        "MentorTokenMax", "MeratAirTaxiPrice", "MeratConsumeChannelChat", "MeratConsumeWorldChat", "MesoMarketBasePrice",
        "MesoMarketProductUnit0", "MesoMarketProductUnit1", "MesoMarketProductUnit2", "MesoMarketProductUnit3",
        "MesoMarketProductUnit4", "MesoMarketProductUnit5", "MesoMarketProductUnit6", "MesoMarketProductUnit7",
        "MesoMarketProductUnit8", "MesoMarketProductUnit9", "NurturingEatMaxCount", "NurturingPlayMaxCount", "PartyRecallMerat",
        "PetMaxLevel", "QuestRewardSAIgnoreLevel", "RestExpAcquireRate", "ReverseCoinMax", "SellPriceArtifactMax", "SellPriceEliteMax",
        "SellPriceExcellentMax", "SellPriceLegendaryMax", "SellPriceNormalMax", "SellPriceRareMax", "SkillBookTreeAddTabFeeMerat", "SkillPointLimitLevel1",
        "SkillPointLimitLevel2", "StatPointLimit_cap", "StatPointLimit_dex", "StatPointLimit_hp", "StatPointLimit_int",
        "StatPointLimit_luk", "StatPointLimit_str", "StoreDepositMax", "StoreExpandMaxSlotCount", "StoreExpandPrice1Row",
        "StoreWithdrawMax", "TamingPetMaxPoint", "TradeFeePercent", "TradeMaxMeso", "TradeMinMeso", "TradeRequestDuration",
        "UGCShopAdFeeMerat", "UGCShopSaleDay", "UGCShopSellMaxPrice", "UGCShopSellMinPrice", "UgcHomeSaleWaitingTime",
        "UgcNameLengthMax", "UgcTagLengthMax", "VIPServicePeriodLimitDay", "WeddingHallModifyLimitHour", "WeddingInvitationMaxCount",
        "WeddingPromiseLimitDay", "WeddingProposeItemID", "fisherBoreDuration", "guildDonateMeso",
    ];

    // The amounts the meso market takes. The client offers its own up to the first key that is not there, so the set also says
    // how many of them this server has.
    private const string MESO_UNIT = "MesoMarketProductUnit";

    // The server takes a gear score divisor of 0 as not set, a chat line length of 0 as no limit, and a meso amount of 0 as
    // none: a 0 of these is no number to show.
    private static bool ZeroIsUnset(string key) =>
        key is "BothHandGearScorePenaltyDiv" or "MaxChatLength" || key.StartsWith(MESO_UNIT, StringComparison.Ordinal);

    /// <summary>The constants as the client's text: a time in its unit (seconds), a number as it is. A constant without a
    /// row is 0 here as it is in the server's rules.</summary>
    internal static IEnumerable<(string Key, string Value)> Constants(ConstantsTable constants) {
        var sent = new HashSet<string>();
        foreach (string key in ConstantKeys) {
            PropertyInfo property = typeof(ConstantsTable).GetProperty(key)
                                    ?? throw new InvalidOperationException($"ConstantsTable has no {key}");
            string text = property.GetValue(constants) switch {
                TimeSpan time => ((long) time.TotalSeconds).ToString(CultureInfo.InvariantCulture),
                // Without an exponent, which the client's reader would also take, but no table row has one.
                float number => ((decimal) number).ToString(CultureInfo.InvariantCulture),
                IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
                _ => throw new InvalidOperationException($"{key} is no number"),
            };
            if (text != "0" || !ZeroIsUnset(key)) {
                sent.Add(key);
                yield return (key, text);
            }
        }
        int units = 0;
        while (sent.Contains(MESO_UNIT + units)) {
            units++;
        }
        yield return ("count/" + MESO_UNIT, units.ToString(CultureInfo.InvariantCulture));
    }

    private static byte[] Raw(Sources sources) {
        var writer = new SetWriter();
        writer.Byte(Version);

        List<(string Key, string Value)> texts = Constants(sources.Constants).ToList();
        // The auto action prices have a text in their key: minutes, merets, mesos.
        foreach ((string content, IReadOnlyDictionary<int, AutoActionMetaData> packages) in sources.AutoActions.Entries.OrderBy(entry => entry.Key, StringComparer.Ordinal)) {
            foreach ((int id, AutoActionMetaData package) in packages.OrderBy(entry => entry.Key)) {
                texts.Add((string.Create(CultureInfo.InvariantCulture, $"autoaction/{content}/{id}"),
                    string.Create(CultureInfo.InvariantCulture, $"{package.Duration},{package.MeretCost},{package.MesoCost}")));
            }
        }
        writer.Count(texts.Count);
        foreach ((string key, string value) in texts) {
            writer.Text(key);
            writer.Text(value);
        }

        List<(Section Id, List<(long Key, long[] Fields)> Rows)> sections = Sections(sources).ToList();
        writer.Count(sections.Count);
        foreach ((Section id, List<(long Key, long[] Fields)> rows) in sections) {
            writer.Byte((byte) id);
            writer.Count(rows.Count);
            foreach ((long key, long[] fields) in rows.OrderBy(row => row.Key)) {
                writer.Number(key);
                writer.Count(fields.Length);
                foreach (long field in fields) {
                    writer.Number(field);
                }
            }
        }
        return writer.ToArray();
    }

    internal static IEnumerable<(Section Id, List<(long Key, long[] Fields)> Rows)> Sections(Sources sources) {
        // level: experience to the next level
        yield return (Section.NextExp, sources.Exp.NextExp.Select(entry => ((long) entry.Key, new[] { entry.Value })).ToList());
        // level: experience per rarity from 1
        yield return (Section.PetExp, sources.PetExp.Entries.Select(entry => ((long) entry.Key, entry.Value.ToArray())).ToList());
        // item level: points per rarity from 1
        yield return (Section.PetEvolution, sources.PetEvolution.Entries
            .Select(entry => ((long) entry.Key, entry.Value.Grades.Select(value => (long) value).ToArray())).ToList());
        // gem: next gem, then each ingredient's count
        yield return (Section.Gemstone, sources.Gemstone.Entries
            .Select(entry => ((long) entry.Key, entry.Value.Ingredients.Select(ingredient => (long) ingredient.Amount)
                .Prepend(entry.Value.NextItemId).ToArray())).ToList());
        // lapenshard: lapenshards needed, mesos, then each ingredient's tag (the client's number) and count
        yield return (Section.Lapenshard, sources.Lapenshard.Entries
            .Select(entry => ((long) entry.Key, entry.Value.Ingredients.SelectMany(ingredient => new[] { (long) ItemTagMap.ToClient(ingredient.ItemTag), ingredient.Amount })
                .Prepend(entry.Value.Meso).Prepend(entry.Value.RequireCount).ToArray())).ToList());
        // recipe: level, mastery, mesos, mastery reward, high and normal rate limits, then the ingredients and the rewards, each
        // as a count and the amounts
        yield return (Section.Recipe, sources.Recipes.Entries.Select(entry => {
            MasteryRecipeTable.Entry recipe = entry.Value;
            return ((long) entry.Key, new[] {
                    recipe.RequiredLevel, recipe.RequiredMastery, recipe.RequiredMeso, recipe.RewardMastery, recipe.HighRateLimitCount,
                    recipe.NormalRateLimitCount,
                }.Append(recipe.RequiredItems.Count).Concat(recipe.RequiredItems.Select(item => (long) item.Amount))
                .Append(recipe.RewardItems.Count).Concat(recipe.RewardItems.Select(item => (long) item.Amount)).ToArray());
        }).ToList());
        // goods: hours, price, sale price, red merets only, buy limit (-1: not in this database)
        yield return (Section.VipGoods, sources.PremiumClub.Packages.Where(entry => !entry.Value.Disabled)
            .Select(entry => ((long) entry.Key, new[] {
                entry.Value.Period, entry.Value.Price, entry.Value.SalePrice, entry.Value.RedMeret ? 1 : 0, entry.Value.BuyLimit ?? -1,
            })).ToList());
        // room: rewards, sub rewards, experience, experience rate (its float bits), mesos, seconds, users from and to, gear score,
        // level, revivals, cooldown value
        yield return (Section.Dungeon, sources.Dungeons.Entries.Select(entry => {
            DungeonRoomRewardMetadata reward = entry.Value.Reward;
            DungeonRoomLimitMetadata limit = entry.Value.Limit;
            return ((long) entry.Key, new[] {
                reward.Count, reward.SubRewardCount, reward.Exp, BitConverter.SingleToInt32Bits(reward.ExpRate), reward.Meso,
                entry.Value.DurationTick / 1000, limit.MinUserCount, limit.MaxUserCount, limit.GearScore, limit.MinLevel,
                limit.MaxRevivalCount, entry.Value.CooldownValue,
            });
        }).ToList());
        // skill and level: guild level, price, upgrade price, minutes, cooldown minutes
        yield return (Section.GuildBuff, sources.Guild.Buffs.SelectMany(levels => levels.Value.Select(entry => (Pair(levels.Key, entry.Key), new[] {
            entry.Value.RequireLevel, entry.Value.Cost, entry.Value.UpgradeCost, entry.Value.Duration, (long) entry.Value.Cooldown,
        }))).ToList());
        // rank and theme: guild level, upgrade price, theme price
        yield return (Section.GuildHouse, sources.Guild.Houses.SelectMany(themes => themes.Value.Select(entry => (Pair(themes.Key, entry.Key), new[] {
            entry.Value.RequireLevel, entry.Value.UpgradeCost, (long) entry.Value.ReThemeCost,
        }))).ToList());
        // npc type and level: guild level, house level, upgrade price
        yield return (Section.GuildNpc, sources.Guild.Npcs.SelectMany(levels => levels.Value.Select(entry => (Pair((int) levels.Key, entry.Key), new[] {
            entry.Value.RequireGuildLevel, entry.Value.RequireHouseLevel, (long) entry.Value.UpgradeCost,
        }))).ToList());
        // level: experience, funds at most, donations at most
        yield return (Section.GuildProperty, sources.Guild.Properties.Select(entry => ((long) entry.Key, new[] {
            entry.Value.Experience, entry.Value.FundMax, entry.Value.DonateMax,
        })).ToList());
        // multicontrol type (3: an equipment's sell price by rarity, 5: a quest's mesos by quest type) and key: the factor's
        // float bits. All of them, since a client row that this server does not have is factor 1 here.
        yield return (Section.Factor, Enumerable.Range(1, 6).Select(rarity => (Key: Pair(3, rarity), Factor: sources.Constants.EquipmentSellPriceFactor(rarity)))
            .Concat(Enum.GetValues<QuestType>().Select(type => (Key: Pair(5, (int) type), Factor: sources.Constants.QuestRewardMesoFactor(type))))
            .Select(entry => (entry.Key, new long[] { BitConverter.SingleToInt32Bits(entry.Factor) })).ToList());
    }

    // The key of a row that is found by two numbers.
    private static long Pair(int first, int second) => first * 1000L + second;

    private sealed class SetWriter {
        private readonly MemoryStream stream = new();

        public void Byte(byte value) => stream.WriteByte(value);

        public void Count(int value) => Varint((ulong) value);

        public void Number(long value) => Varint((ulong) ((value << 1) ^ (value >> 63)));

        public void Text(string value) {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            Count(bytes.Length);
            stream.Write(bytes);
        }

        public byte[] ToArray() => stream.ToArray();

        private void Varint(ulong value) {
            while (value >= 0x80) {
                stream.WriteByte((byte) (value | 0x80));
                value >>= 7;
            }
            stream.WriteByte((byte) value);
        }
    }
}
